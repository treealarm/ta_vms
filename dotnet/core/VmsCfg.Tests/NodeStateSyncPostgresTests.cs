using System.Text;
using Dapr.Client;
using Google.Protobuf;
using Google.Protobuf.WellKnownTypes;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Vms.Cfg;
using VmsDb;
using VmsJournal;
using ProtoState = Vms.State;

namespace VmsCfg.Tests;

/// <summary>
/// Replaceable state channel (plan 47g §2) on real PostgreSQL: source revisions survive restart,
/// deltas merge by seq, paginated snapshots verify completeness before removing absent keys and
/// never overwrite fresher deltas, and Site readers consume the local projection instead of remote
/// Dapr state keys.
/// </summary>
[Collection("VmsCfgPostgres")]
public sealed class NodeStateSyncPostgresTests
{
  private const string DsnVariable = "VMS_CFG_TEST_DSN";
  private static readonly string? Dsn = Environment.GetEnvironmentVariable(DsnVariable);
  private const string SourceId = "vms-east";
  private const string MembershipId = "membership-east-1";
  private const string CameraId = "11111111-1111-1111-1111-111111111111";
  private const string StreamName = "main";
  private const string ServerId = "vms-east";

  private sealed class TempDatabase : IAsyncDisposable
  {
    public string Name { get; }
    public string ConnectionString { get; }
    public NpgsqlDataSource Source { get; }

    private TempDatabase(string name, string connectionString, NpgsqlDataSource source)
    {
      Name = name;
      ConnectionString = connectionString;
      Source = source;
    }

    public static async Task<TempDatabase> CreateAsync()
    {
      var baseBuilder = new NpgsqlConnectionStringBuilder(Dsn!);
      var name = "ta_state_test_" + Guid.NewGuid().ToString("N")[..12];
      await using (var admin = new NpgsqlConnection(WithDatabase(baseBuilder, "postgres")))
      {
        await admin.OpenAsync();
        await using var create = new NpgsqlCommand($"CREATE DATABASE {name};", admin);
        await create.ExecuteNonQueryAsync();
      }
      var connectionString = WithDatabase(baseBuilder, name);
      await using (var migrationSource = new NpgsqlDataSourceBuilder(connectionString).Build())
      {
        await new VmsDbMigrator(
          migrationSource, "VmsCfgTest", AppContext.BaseDirectory,
          "hashtext('ta_vms_schema_migrations')").MigrateAsync();
      }
      return new TempDatabase(
        name, connectionString, new NpgsqlDataSourceBuilder(connectionString).Build());
    }

    private static string WithDatabase(NpgsqlConnectionStringBuilder builder, string database) =>
      new NpgsqlConnectionStringBuilder(builder.ConnectionString)
      {
        Database = database,
        Pooling = false,
      }.ConnectionString;

    public async ValueTask DisposeAsync()
    {
      await Source.DisposeAsync();
      var builder = new NpgsqlConnectionStringBuilder(ConnectionString);
      await using var admin = new NpgsqlConnection(WithDatabase(builder, "postgres"));
      await admin.OpenAsync();
      await using var drop = new NpgsqlCommand($"DROP DATABASE IF EXISTS {Name};", admin);
      await drop.ExecuteNonQueryAsync();
    }
  }

  private static NodeStateStorage Storage(TempDatabase db) =>
    new(db.Source, TimeProvider.System);

  private static ProtoState.PublishStateRequest Publish(
    string kind, string stateKey, string payload, ulong assignmentRevision = 1)
  {
    var bytes = Encoding.UTF8.GetBytes(payload);
    return new ProtoState.PublishStateRequest
    {
      MembershipId = MembershipId,
      Producer = "vmsfs",
      SourceId = SourceId,
      Kind = kind,
      StateKey = stateKey,
      SourceTime = Timestamp.FromDateTime(DateTime.UtcNow),
      AssignmentRevision = assignmentRevision,
      PairServerId = ServerId,
      Payload = ByteString.CopyFrom(bytes),
      PayloadSha256 = JournalSha256.Hex(bytes),
    };
  }

  private static ProtoState.DeleteStateRequest Delete(string kind, string stateKey) => new()
  {
    MembershipId = MembershipId,
    Producer = "vmsfs",
    SourceId = SourceId,
    Kind = kind,
    StateKey = stateKey,
    SourceTime = Timestamp.FromDateTime(DateTime.UtcNow),
  };

  private static async Task DeliverAllAsync(
    NodeStateStorage storage, string sourceId, string membershipId, CancellationToken ct = default)
  {
    ulong cursor = 0;
    while (true)
    {
      var batch = await storage.PullChangesAsync(new ProtoState.PullStateChangesRequest
      {
        MembershipId = membershipId,
        SourceId = sourceId,
        AfterSeq = cursor,
      }, ct);
      if (batch.Records.Count == 0)
        return;
      var result = await storage.DeliverChangesAsync(batch, ct);
      Assert.True(result.Success, result.Detail);
      cursor = batch.NextSeq;
      if (!batch.HasMore)
        return;
    }
  }

  [PostgresFact]
  public async Task Source_revisions_survive_restart_and_deltas_merge_by_key()
  {
    PostgresFactAttribute.RequireDsn();
    await using var db = await TempDatabase.CreateAsync();
    var firstSource = Storage(db);
    var key = StateKeys.StreamStats(CameraId, StreamName);
    var first = await firstSource.PublishAsync(
      Publish(StateKinds.StreamStats, key, """{"fps":10}"""), default);
    Assert.True(first.Success);
    Assert.Equal(1UL, first.Seq);

    // A new process instance over the same database keeps allocating higher revisions instead of
    // resetting the counter.
    var restartedSource = Storage(db);
    var second = await restartedSource.PublishAsync(
      Publish(StateKinds.StreamStats, key, """{"fps":25}"""), default);
    Assert.Equal(2UL, second.Seq);
    var otherKey = StateKeys.StorageSpace("s1");
    var third = await restartedSource.PublishAsync(
      Publish(StateKinds.StorageSpace, otherKey, """{"available_bytes":100}"""), default);
    Assert.Equal(3UL, third.Seq);

    var receiver = Storage(db);
    await DeliverAllAsync(receiver, SourceId, MembershipId);
    var latest = await receiver.ReadLatestProjectionAsync(
      StateKinds.StreamStats, key, default);
    Assert.NotNull(latest);
    Assert.Equal(2UL, latest!.Revision);
    Assert.Equal("""{"fps":25}""", Encoding.UTF8.GetString(latest.Payload));
    Assert.Equal(ServerId, latest.PairServerId);

    // Redelivering an older delta is a duplicate and never overwrites the newer revision.
    var batch = await restartedSource.PullChangesAsync(new ProtoState.PullStateChangesRequest
    {
      MembershipId = MembershipId,
      SourceId = SourceId,
      AfterSeq = 0,
      MaxRecords = 1,
    }, default);
    Assert.Single(batch.Records);
    var duplicate = await receiver.DeliverChangesAsync(batch, default);
    Assert.True(duplicate.Success);
    Assert.True(duplicate.Duplicate);
    var after = await receiver.ReadLatestProjectionAsync(StateKinds.StreamStats, key, default);
    Assert.Equal(2UL, after!.Revision);

    // Freshness is measured by the Site receive time, not by the source device clock: a record
    // whose source_time is ancient but just arrived is still fresh, and an old receive time is
    // stale regardless of source_time.
    var staleSourceTime = Publish(StateKinds.MediaServerHeartbeat,
      StateKeys.MediaServerHeartbeat(ServerId), "\"online\"");
    staleSourceTime.SourceTime = Timestamp.FromDateTime(DateTime.UtcNow.AddYears(-5));
    Assert.True((await restartedSource.PublishAsync(staleSourceTime, default)).Success);
    await DeliverAllAsync(receiver, SourceId, MembershipId);
    var heartbeat = await receiver.ReadLatestProjectionAsync(
      StateKinds.MediaServerHeartbeat, StateKeys.MediaServerHeartbeat(ServerId), default);
    Assert.NotNull(heartbeat);
    Assert.True(heartbeat!.IsFreshAt(DateTime.UtcNow, TimeSpan.FromSeconds(45)));
    var backdated = heartbeat with { ReceivedAt = DateTime.UtcNow.AddMinutes(-5) };
    Assert.False(backdated.IsFreshAt(DateTime.UtcNow, TimeSpan.FromSeconds(45)));
  }

  [PostgresFact]
  public async Task Snapshot_removes_absent_keys_only_after_completeness_and_keeps_fresher_deltas()
  {
    PostgresFactAttribute.RequireDsn();
    await using var db = await TempDatabase.CreateAsync();
    var source = Storage(db);
    var receiver = Storage(db);
    var aKey = StateKeys.StreamStats(CameraId, StreamName);
    var bKey = StateKeys.StorageSpace("s1");

    Assert.True((await source.PublishAsync(
      Publish(StateKinds.StreamStats, aKey, """{"fps":1}"""), default)).Success);
    Assert.True((await source.PublishAsync(
      Publish(StateKinds.StorageSpace, bKey, """{"available_bytes":10}"""), default)).Success);
    Assert.True((await source.DeleteAsync(
      Delete(StateKinds.StorageSpace, bKey), default)).Success);
    await DeliverAllAsync(receiver, SourceId, MembershipId);

    // The snapshot at boundary 3 contains only the live A key; B was deleted.
    var descriptor = await source.BeginSnapshotAsync(new ProtoState.BeginStateSnapshotRequest
    {
      MembershipId = MembershipId,
      SourceId = SourceId,
    }, default);
    Assert.Equal(3UL, descriptor.BoundarySeq);
    Assert.Equal(1UL, descriptor.TotalEntries);

    // A newer delta published after the snapshot boundary reaches the receiver first and must not
    // be overwritten by the older snapshot copy of the same key.
    Assert.True((await source.PublishAsync(
      Publish(StateKinds.StreamStats, aKey, """{"fps":9}"""), default)).Success);
    await DeliverAllAsync(receiver, SourceId, MembershipId);

    for (uint i = 0; i < descriptor.TotalPages; i++)
    {
      var page = await source.PullSnapshotPageAsync(descriptor.SnapshotId, i, default);
      Assert.NotNull(page);
      var result = await receiver.DeliverSnapshotPageAsync(page!, default);
      Assert.True(result.Success, result.Detail);
    }

    var a = await receiver.ReadLatestProjectionAsync(StateKinds.StreamStats, aKey, default);
    Assert.Equal(4UL, a!.Revision);
    Assert.Equal("""{"fps":9}""", Encoding.UTF8.GetString(a.Payload));
    Assert.Null(await receiver.ReadLatestProjectionAsync(StateKinds.StorageSpace, bKey, default));
    var status = await receiver.GetIngressStatusAsync(SourceId, default);
    Assert.Equal(1UL, status.ProjectedKeys);
    Assert.Equal(1UL, status.Tombstones);
    Assert.Equal(4UL, status.MaxSeq);
    Assert.Equal(descriptor.SnapshotId, status.LastSnapshotId);
  }

  [PostgresFact]
  public async Task Snapshot_requires_every_page_and_matching_digest_before_removing_anything()
  {
    PostgresFactAttribute.RequireDsn();
    await using var db = await TempDatabase.CreateAsync();
    var source = Storage(db);
    var receiver = Storage(db);
    const int extraKeys = 260;
    var existingKey = StateKeys.StorageSpace("kept");
    Assert.True((await source.PublishAsync(
      Publish(StateKinds.StorageSpace, existingKey, """{"available_bytes":7}"""), default)).Success);
    await DeliverAllAsync(receiver, SourceId, MembershipId);
    for (var i = 0; i < extraKeys; i++)
    {
      Assert.True((await source.PublishAsync(
        Publish(StateKinds.RecorderState, StateKeys.RecorderState($"camera-{i}"), "{}"), default)).Success);
    }

    var descriptor = await source.BeginSnapshotAsync(new ProtoState.BeginStateSnapshotRequest
    {
      MembershipId = MembershipId,
      SourceId = SourceId,
    }, default);
    Assert.True(descriptor.TotalPages >= 2);
    Assert.Equal(extraKeys + 1UL, descriptor.TotalEntries);

    // Delivering the final page while earlier pages are missing must fail the completeness check
    // and leave the projection untouched (the existing key stays live).
    var finalPage = await source.PullSnapshotPageAsync(
      descriptor.SnapshotId, descriptor.TotalPages - 1, default);
    var incomplete = await receiver.DeliverSnapshotPageAsync(finalPage!, default);
    Assert.False(incomplete.Success);
    Assert.Contains("incomplete", incomplete.Detail);
    Assert.NotNull(await receiver.ReadLatestProjectionAsync(
      StateKinds.StorageSpace, existingKey, default));

    // A tampered digest on a single-page snapshot is refused before any removal.
    var badPage = new ProtoState.StateSnapshotPage
    {
      SnapshotId = "bad-snapshot",
      MembershipId = MembershipId,
      SourceId = SourceId,
      BoundarySeq = descriptor.BoundarySeq,
      PageIndex = 0,
      TotalPages = 1,
      TotalEntries = 0,
      DigestSha256 = new string('a', 64),
      FinalPage = true,
    };
    var bad = await receiver.DeliverSnapshotPageAsync(badPage, default);
    Assert.False(bad.Success);
    Assert.Contains("digest", bad.Detail);
    Assert.NotNull(await receiver.ReadLatestProjectionAsync(
      StateKinds.StorageSpace, existingKey, default));

    for (uint i = 0; i < descriptor.TotalPages; i++)
    {
      var page = await source.PullSnapshotPageAsync(descriptor.SnapshotId, i, default);
      var result = await receiver.DeliverSnapshotPageAsync(page!, default);
      Assert.True(result.Success, result.Detail);
    }
    var ingress = await receiver.GetIngressStatusAsync(SourceId, default);
    Assert.Equal((ulong)(extraKeys + 1), ingress.ProjectedKeys);
    Assert.Equal(descriptor.SnapshotId, ingress.LastSnapshotId);
  }

  [PostgresFact]
  public async Task Stream_stats_and_heartbeat_reads_use_the_site_projection()
  {
    PostgresFactAttribute.RequireDsn();
    await using var db = await TempDatabase.CreateAsync();
    var source = Storage(db);
    var receiver = Storage(db);
    var statsKey = StateKeys.StreamStats(CameraId, StreamName);
    var statsJson = """{"width":1920,"height":1080,"codec":"h264","fps":25,"bitrateBps":4000000,"observedAtMs":1,"transcodeEncoder":""}""";
    Assert.True((await source.PublishAsync(
      Publish(StateKinds.StreamStats, statsKey, statsJson, assignmentRevision: 4), default)).Success);
    var heartbeat = Publish(StateKinds.MediaServerHeartbeat,
      StateKeys.MediaServerHeartbeat(ServerId), "\"online\"");
    Assert.True((await source.PublishAsync(heartbeat, default)).Success);
    await DeliverAllAsync(receiver, SourceId, MembershipId);

    var dapr = new DaprClientBuilder().UseHttpEndpoint("http://127.0.0.1:1").Build();
    var cache = new StreamStatsCache(dapr, NullLogger<StreamStatsCache>.Instance, receiver);
    var setup = new CameraSetup
    {
      CameraId = CameraId,
      ServerId = ServerId,
      AssignmentRevision = 4,
    };
    setup.Streams.Add(new CameraStream { StreamName = StreamName });
    await cache.ApplyAsync([setup], default);
    Assert.NotNull(setup.Streams[0].Stats);
    Assert.Equal(1920, setup.Streams[0].Stats.Width);
    Assert.Equal(4000000, setup.Streams[0].Stats.BitrateBps);

    // A stats record from an older assignment revision is not applied to the new owner revision.
    var oldSetup = new CameraSetup
    {
      CameraId = CameraId,
      ServerId = ServerId,
      AssignmentRevision = 5,
    };
    oldSetup.Streams.Add(new CameraStream { StreamName = StreamName });
    await cache.ApplyAsync([oldSetup], default);
    Assert.Null(oldSetup.Streams[0].Stats);

    var reader = new MediaServerStatusReader(
      dapr, new VmsCfgBusSettings("orderpubsub", "statestore"),
      NullLogger.Instance, receiver);
    Assert.Equal("online", await reader.ReadAsync(ServerId, default));
    await using (var cmd = db.Source.CreateCommand(
      "UPDATE node_state_projection SET received_at = now() - interval '10 minutes' WHERE kind = $1;"))
    {
      cmd.Parameters.AddWithValue(StateKinds.MediaServerHeartbeat);
      await cmd.ExecuteNonQueryAsync();
    }
    Assert.Equal(MediaServerStatusReader.Unknown, await reader.ReadAsync(ServerId, default));
  }

  [Fact]
  public void Local_dapr_key_is_not_accepted_as_a_state_identifier()
  {
    var record = StateRules.FromPublish(Publish(
      StateKinds.StreamStats, "stream-stats-camera/main", "{}", assignmentRevision: 1), 1);
    var error = Assert.Throws<InvalidDataException>(() => StateRules.ValidateRecord(record));
    Assert.Contains("local Dapr state-store key", error.Message);
  }
}
