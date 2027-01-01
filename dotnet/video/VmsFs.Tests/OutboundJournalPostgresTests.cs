using Google.Protobuf.WellKnownTypes;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Vms.Fs;
using VmsJournal;
using VmsDb;

namespace VmsFs.Tests;

[Collection("outbound-journal-postgres")]
public sealed class OutboundJournalPostgresTests
{
  private static readonly string? Dsn = Environment.GetEnvironmentVariable("VMS_FS_TEST_DSN");
  private const string StreamName = "main";
  private const uint TimeoutSeconds = 30;
  private const string Producer = "vmsfs";
  private const string Authority = "site-1";
  private const string LinkId = "link-east-1";
  private const string ServerId = "vms-east";
  private const ulong LiveSession = 7;
  private const ulong ConfigGeneration = 11;
  private const ulong AssignmentRevision = 4;

  private sealed class FixedContextProvider(OutboundSourceContext context) : IOutboundSourceContextProvider
  {
    public OutboundSourceContext? Context { get; set; } = context;

    public Task<OutboundSourceContext?> GetAsync(string cameraId, CancellationToken ct) =>
      Task.FromResult<OutboundSourceContext?>(Context);
  }

  private sealed class Fixture : IAsyncDisposable
  {
    public required NpgsqlDataSource Source { get; init; }
    public required ClipStorage Storage { get; init; }
    public required SourceOutageStore Outages { get; init; }
    public required FixedContextProvider Provider { get; init; }
    public required string MembershipId { get; init; }

    public async ValueTask DisposeAsync() => await Source.DisposeAsync();
  }

  private static async Task<Fixture> CreateAsync()
  {
    await using (var migrationSource = new NpgsqlDataSourceBuilder(Dsn).Build())
    {
      await new VmsDbMigrator(migrationSource, "VmsFsTest", AppContext.BaseDirectory, "7743512879")
        .MigrateAsync();
    }

    var source = new NpgsqlDataSourceBuilder(Dsn).Build();
    var membershipId = "membership-" + Guid.NewGuid().ToString("N");
    var provider = new FixedContextProvider(new OutboundSourceContext(
      membershipId, Producer, ServerId, Authority, LinkId, LiveSession,
      ConfigGeneration, AssignmentRevision));
    var journal = new OutboundJournal(
      provider, TimeProvider.System, NullLogger<OutboundJournal>.Instance);
    var options = new DbContextOptionsBuilder<ClipsDbContext>().UseNpgsql(source).Options;
    var storage = new ClipStorage(
      new PooledDbContextFactory<ClipsDbContext>(options),
      source,
      new CameraConfigCache(
        new Vms.Cfg.CfgService.CfgServiceClient(
          Dapr.Client.DaprClient.CreateInvocationInvoker("no-such-cfg")),
        new PostgresCameraPolicySnapshotStore(source),
        NullLogger<CameraConfigCache>.Instance),
      null!, null!, journal);
    return new Fixture
    {
      Source = source,
      Storage = storage,
      Outages = new SourceOutageStore(source, journal),
      Provider = provider,
      MembershipId = membershipId,
    };
  }

  private static async Task<List<JournalRow>> ChangesAsync(
    NpgsqlDataSource source, string membershipId)
  {
    await using var cmd = source.CreateCommand("""
      SELECT seq, change_uid, fact_kind, fact_uuid, fact_revision, part_index, part_count,
             payload, part_sha256, payload_sha256, total_length, source_session_number,
             assignment_revision, config_generation, target_parent, epoch, origin,
             purge_requested
      FROM outbound_change
      WHERE membership_id = $1
      ORDER BY seq;
      """);
    cmd.Parameters.AddWithValue(membershipId);
    var rows = new List<JournalRow>();
    await using var reader = await cmd.ExecuteReaderAsync();
    while (await reader.ReadAsync())
    {
      rows.Add(new JournalRow(
        reader.GetInt64(0), reader.GetGuid(1), reader.GetString(2), reader.GetGuid(3),
        reader.GetInt64(4), reader.GetInt32(5), reader.GetInt32(6),
        reader.GetFieldValue<byte[]>(7), reader.GetString(8), reader.GetString(9),
        reader.GetInt64(10), reader.GetInt64(11), reader.GetInt64(12), reader.GetInt64(13),
        reader.GetString(14), reader.GetString(15), reader.GetString(16), reader.GetBoolean(17)));
    }
    return rows;
  }

  private sealed record JournalRow(
    long Seq, Guid ChangeUid, string FactKind, Guid FactUuid, long FactRevision,
    int PartIndex, int PartCount, byte[] Payload, string PartSha256, string PayloadSha256,
    long TotalLength, long SourceSession, long AssignmentRevision, long ConfigGeneration,
    string TargetParent, string Epoch, string Origin, bool PurgeRequested);

  private static RetainEventRequest Retain(string cameraId, string eventId, string deliveryKey, DateTime start) =>
    new()
    {
      EventId = eventId,
      CameraId = cameraId,
      AlarmStartTs = Timestamp.FromDateTime(start),
      TimeoutSeconds = TimeoutSeconds,
      DeliveryKey = deliveryKey,
    };

  [PostgresFact]
  public async Task RetentionCreateRenewAndDuplicateWriteImmutableRevisionSnapshots()
  {
    await using var f = await CreateAsync();
    var cameraId = Guid.NewGuid().ToString();
    var eventId = "group-" + Guid.NewGuid().ToString("N");
    var start = DateTime.UtcNow;
    var key1 = "k1-" + Guid.NewGuid().ToString("N");
    var key2 = "k2-" + Guid.NewGuid().ToString("N");

    var first = await f.Storage.RetainEventAsync(
      Retain(cameraId, eventId, key1, start), default);
    var second = await f.Storage.RetainEventAsync(
      Retain(cameraId, eventId, key2, start.AddSeconds(10)), default);
    // A repeat of the first key is not a new change.
    await f.Storage.RetainEventAsync(
      Retain(cameraId, eventId, key1, start), default);

    var rows = await ChangesAsync(f.Source, f.MembershipId);
    Assert.Equal(2, rows.Count);
    Assert.Equal([1L, 2L], rows.Select(r => r.Seq));
    Assert.All(rows, r =>
    {
      Assert.Equal(JournalFactKinds.RetentionEpisode, r.FactKind);
      Assert.Equal(first.EventUuid, r.FactUuid);
      Assert.Equal(0, r.PartIndex);
      Assert.Equal(1, r.PartCount);
      Assert.Equal((long)LiveSession, r.SourceSession);
      Assert.Equal((long)AssignmentRevision, r.AssignmentRevision);
      Assert.Equal((long)ConfigGeneration, r.ConfigGeneration);
      Assert.Equal(Authority, r.TargetParent);
      Assert.Equal(f.MembershipId, r.Epoch);
      Assert.Equal($"{Producer}/{ServerId}", r.Origin);
      Assert.Equal(JournalSha256.Hex(r.Payload), r.PartSha256);
      Assert.Equal(r.PartSha256, r.PayloadSha256);
      Assert.Equal((long)r.Payload.Length, r.TotalLength);
      Assert.False(r.PurgeRequested);
    });

    var rev1 = JournalSnapshots.DeserializeRetention(rows[0].Payload);
    var rev2 = JournalSnapshots.DeserializeRetention(rows[1].Payload);
    Assert.Equal(first.EventUuid.ToString("D"), rev1.EventUuid);
    Assert.Equal(1, rev1.Revision);
    Assert.Equal(2, rev2.Revision);
    Assert.True(rev2.ExpectedEndTs > rev1.ExpectedEndTs);
    Assert.Equal(rev2.AlarmEndTs.AddSeconds(rev2.PostRecordSeconds), rev2.ExpectedEndTs);

    await using var stream = f.Source.CreateCommand("""
      SELECT target_parent, next_seq, acked_seq, sent_through
      FROM outbound_stream WHERE membership_id = $1;
      """);
    stream.Parameters.AddWithValue(f.MembershipId);
    await using var reader = await stream.ExecuteReaderAsync();
    Assert.True(await reader.ReadAsync());
    Assert.Equal(Authority, reader.GetString(0));
    Assert.Equal(2L, reader.GetInt64(1));
    Assert.Equal(0L, reader.GetInt64(2));
    Assert.Equal(0L, reader.GetInt64(3));
  }

  [PostgresFact]
  public async Task PurgingAnUnsentEpisodeReplacesItsPositionsWithTombstoneMarkers()
  {
    await using var f = await CreateAsync();
    var cameraId = Guid.NewGuid().ToString();
    var eventId = "purge-" + Guid.NewGuid().ToString("N");
    var key = "pk-" + Guid.NewGuid().ToString("N");
    var first = await f.Storage.RetainEventAsync(
      Retain(cameraId, eventId, key, DateTime.UtcNow), default);

    Assert.True(await f.Storage.DeleteRetentionEpisodeAsync(first.EventUuid, "purged", default));

    var rows = await ChangesAsync(f.Source, f.MembershipId);
    var marker = Assert.Single(rows);
    Assert.Equal(1L, marker.Seq);
    Assert.Equal(JournalFactKinds.RetentionTombstone, marker.FactKind);
    var tombstone = JournalSnapshots.DeserializeTombstone(marker.Payload);
    Assert.Equal(JournalFactKinds.RetentionEpisode, tombstone.TargetKind);
    Assert.Equal(first.EventUuid.ToString("D"), tombstone.TargetUuid);
    Assert.Equal("purged", tombstone.Result);
    Assert.Equal(JournalSha256.Hex(marker.Payload), marker.PartSha256);

    // The outcome survives the episode row, so a repeat within the window answers with it.
    var repeat = await f.Storage.RetainEventAsync(
      Retain(cameraId, eventId, key, DateTime.UtcNow), default);
    Assert.False(repeat.Applied);
    Assert.Equal(first.EventUuid, repeat.EventUuid);
    Assert.Single(await ChangesAsync(f.Source, f.MembershipId));
  }

  [PostgresFact]
  public async Task A_sent_purge_waits_for_reconciliation_instead_of_substituting_bytes()
  {
    await using var f = await CreateAsync();
    var cameraId = Guid.NewGuid().ToString();
    var eventId = "sent-purge-" + Guid.NewGuid().ToString("N");
    var first = await f.Storage.RetainEventAsync(
      Retain(cameraId, eventId, "sk-" + Guid.NewGuid().ToString("N"), DateTime.UtcNow), default);
    await using (var mark = f.Source.CreateCommand(
      "UPDATE outbound_stream SET sent_through = 1 WHERE membership_id = $1;"))
    {
      mark.Parameters.AddWithValue(f.MembershipId);
      await mark.ExecuteNonQueryAsync();
    }

    Assert.True(await f.Storage.DeleteRetentionEpisodeAsync(first.EventUuid, "purged", default));

    var row = Assert.Single(await ChangesAsync(f.Source, f.MembershipId));
    Assert.Equal(JournalFactKinds.RetentionEpisode, row.FactKind);
    Assert.True(row.PurgeRequested);
    Assert.Equal(1, JournalSnapshots.DeserializeRetention(row.Payload).Revision);
  }

  [PostgresFact]
  public async Task OutageOpenCloseAndBackfillAreDistinctRevisionsAndCorrectionsKeepIdentity()
  {
    await using var f = await CreateAsync();
    var cameraId = Guid.NewGuid().ToString();
    var started = DateTime.UtcNow.AddMinutes(-5);
    var window = TimeSpan.FromSeconds(15);

    var opened = await f.Outages.OpenAsync(cameraId, StreamName, started, "link_lost", window, default);
    Assert.Equal(started, opened, TimeSpan.FromMilliseconds(1));
    await f.Outages.CloseAsync(cameraId, StreamName, started.AddSeconds(30), default);
    Assert.True(await f.Outages.UpdateOutcomeAsync(
      await OnlyOutageUidAsync(f.Source, cameraId), "filling", 1200, 1, "partially filled", default));

    var rows = await ChangesAsync(f.Source, f.MembershipId);
    Assert.Equal(3, rows.Count);
    Assert.All(rows, r => Assert.Equal(JournalFactKinds.SourceOutage, r.FactKind));
    var snapshots = rows.Select(r => JournalSnapshots.DeserializeOutage(r.Payload)).ToList();
    Assert.Equal([1L, 2L, 3L], snapshots.Select(s => s.Revision));
    Assert.All(snapshots, s => Assert.Equal(snapshots[0].OutageUid, s.OutageUid));
    Assert.Null(snapshots[0].EndedTs);
    Assert.Equal(started.AddSeconds(30), snapshots[1].EndedTs!.Value, TimeSpan.FromMilliseconds(1));
    Assert.Equal("filling", snapshots[2].State);
    Assert.Equal(1200, snapshots[2].FilledMs);
  }

  [PostgresFact]
  public async Task MergingARecoveredGapTombstonesTheDroppedRowAndWritesTheNewRevision()
  {
    await using var f = await CreateAsync();
    var cameraId = Guid.NewGuid().ToString();
    var started = DateTime.UtcNow.AddMinutes(-10);
    Guid oldUid;
    await using (var insert = f.Source.CreateCommand("""
      INSERT INTO source_outages (camera_id, stream_name, started_ts, ended_ts, cause)
      VALUES ($1::uuid, $2, $3, $3 + interval '0.2 seconds', 'link_lost')
      RETURNING outage_uid;
      """))
    {
      insert.Parameters.AddWithValue(cameraId);
      insert.Parameters.AddWithValue(StreamName);
      insert.Parameters.AddWithValue(started);
      oldUid = (Guid)(await insert.ExecuteScalarAsync())!;
    }

    Assert.True(await f.Outages.RecordRecoveredAsync(
      cameraId, StreamName, started, started.AddMinutes(1), "server_down", default));

    var rows = await ChangesAsync(f.Source, f.MembershipId);
    var tombstoneRow = Assert.Single(rows, r => r.FactKind == JournalFactKinds.SourceOutageTombstone);
    var tombstone = JournalSnapshots.DeserializeTombstone(tombstoneRow.Payload);
    Assert.Equal(oldUid.ToString("D"), tombstone.TargetUuid);
    Assert.Equal("merged", tombstone.Result);
    var outageRow = Assert.Single(rows, r => r.FactKind == JournalFactKinds.SourceOutage);
    var snapshot = JournalSnapshots.DeserializeOutage(outageRow.Payload);
    Assert.NotEqual(oldUid.ToString("D"), snapshot.OutageUid);
  }

  private static async Task<Guid> OnlyOutageUidAsync(NpgsqlDataSource source, string cameraId)
  {
    await using var cmd = source.CreateCommand(
      "SELECT outage_uid FROM source_outages WHERE camera_id = $1::uuid;");
    cmd.Parameters.AddWithValue(cameraId);
    return (Guid)(await cmd.ExecuteScalarAsync())!;
  }

  [PostgresFact]
  public async Task FactsWithoutActiveMembershipStayLocalWithoutAssignmentAndPurgeScrubsThem()
  {
    await using var f = await CreateAsync();
    var cameraId = Guid.NewGuid().ToString();
    var start = DateTime.UtcNow;

    // First epoch is addressed normally.
    var addressed = await f.Storage.RetainEventAsync(
      Retain(cameraId, "a-" + Guid.NewGuid().ToString("N"),
        "k-" + Guid.NewGuid().ToString("N"), start), default);

    // No active membership: the fact is kept in outbound_unassigned, not assigned to a stream.
    f.Provider.Context = null;
    var gapEventId = "gap-" + Guid.NewGuid().ToString("N");
    var unassigned = await f.Storage.RetainEventAsync(
      Retain(cameraId, gapEventId, "k-" + Guid.NewGuid().ToString("N"), start.AddSeconds(1)),
      default);
    var unassignedRows = await UnassignedAsync(f.Source, unassigned.EventUuid);
    var row = Assert.Single(unassignedRows);
    Assert.Equal(JournalFactKinds.RetentionEpisode, row.FactKind);
    Assert.Equal(unassigned.EventUuid, row.FactUuid);
    Assert.Equal("no_active_membership", row.Reason);
    Assert.Equal(unassigned.EventUuid, Guid.Parse(
      JournalSnapshots.DeserializeRetention(row.Payload).EventUuid));

    // Purge scrubs content from the local unassigned backlog into a delete marker.
    Assert.True(await f.Storage.DeleteRetentionEpisodeAsync(unassigned.EventUuid, "purged", default));
    row = Assert.Single(await UnassignedAsync(f.Source, unassigned.EventUuid));
    Assert.Equal(JournalFactKinds.RetentionTombstone, row.FactKind);
    Assert.Equal("purged", JournalSnapshots.DeserializeTombstone(row.Payload).Result);

    // A new membership epoch freezes the old one and addresses the new fact in its own stream.
    var newMembership = "membership-" + Guid.NewGuid().ToString("N");
    f.Provider.Context = new OutboundSourceContext(
      newMembership, Producer, ServerId, Authority, LinkId, LiveSession,
      ConfigGeneration, AssignmentRevision);
    var fresh = await f.Storage.RetainEventAsync(
      Retain(cameraId, "b-" + Guid.NewGuid().ToString("N"),
        "k-" + Guid.NewGuid().ToString("N"), start.AddSeconds(2)), default);
    Assert.Equal(1, await CountAsync(f.Source,
      "SELECT count(*) FROM outbound_addressing_barrier WHERE membership_id = $1;", f.MembershipId));
    var newRows = await ChangesAsync(f.Source, newMembership);
    var only = Assert.Single(newRows);
    Assert.Equal(1L, only.Seq);
    Assert.Equal(fresh.EventUuid, only.FactUuid);
    var oldRows = await ChangesAsync(f.Source, f.MembershipId);
    Assert.Single(oldRows);
    Assert.Equal(addressed.EventUuid, oldRows[0].FactUuid);
  }

  private sealed record UnassignedRow(string FactKind, Guid FactUuid, string Reason, byte[] Payload);

  private static async Task<List<UnassignedRow>> UnassignedAsync(
    NpgsqlDataSource source, Guid factUuid)
  {
    await using var cmd = source.CreateCommand(
      "SELECT fact_kind, fact_uuid, reason, payload FROM outbound_unassigned WHERE fact_uuid = $1 ORDER BY created_at;");
    cmd.Parameters.AddWithValue(factUuid);
    var rows = new List<UnassignedRow>();
    await using var reader = await cmd.ExecuteReaderAsync();
    while (await reader.ReadAsync())
      rows.Add(new UnassignedRow(reader.GetString(0), reader.GetGuid(1), reader.GetString(2),
        reader.GetFieldValue<byte[]>(3)));
    return rows;
  }

  private static async Task<long> CountAsync(NpgsqlDataSource source, string sql, params object[] args)
  {
    await using var cmd = source.CreateCommand(sql);
    foreach (var arg in args)
      cmd.Parameters.AddWithValue(arg);
    return Convert.ToInt64(await cmd.ExecuteScalarAsync() ?? 0L);
  }
}
