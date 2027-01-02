using Google.Protobuf;
using Google.Protobuf.WellKnownTypes;
using Npgsql;
using Vms.Reactions;
using VmsDb;
using VmsJournal;
using VmsSingleton.Reactions;

namespace VmsSingleton.Tests;

/// <summary>
/// Plan 47e §2: the Node's local reactions database accepts a fact/operation atomically with its
/// condition state, transition, job and outbox row; a retried key is idempotent; without an active
/// membership the outbox row stays local as unassigned.
/// </summary>
public class ReactionsStorePostgresTests
{
  private const string DsnVariable = "VMS_REACTIONS_TEST_DSN";
  private const string CameraId = "3f2504e0-4f89-11d3-9a0c-0305e82c3301";
  private const string InputToken = "input1";
  private const string MembershipId = "membership-1";
  private const string AuthorityId = "authority-1";
  private const string ServerId = "node-1";

  private static readonly ReactionsSourceContext Context = new(
    MembershipId, ReactionsOutbox.Producer, ServerId, AuthorityId, "link-1", 5, 3);

  private sealed class FixedClock(DateTime utcNow) : TimeProvider
  {
    public override DateTimeOffset GetUtcNow() => new(utcNow, TimeSpan.Zero);
  }

  private sealed class TempDatabase : IAsyncDisposable
  {
    private TempDatabase(string name, NpgsqlDataSource source)
    {
      Name = name;
      Source = source;
    }

    public string Name { get; }
    public NpgsqlDataSource Source { get; }

    public static async Task<TempDatabase?> CreateAsync()
    {
      var dsn = Environment.GetEnvironmentVariable(DsnVariable);
      if (string.IsNullOrWhiteSpace(dsn))
        return null;
      var baseBuilder = new NpgsqlConnectionStringBuilder(dsn);
      var name = "ta_reactions_test_" + Guid.NewGuid().ToString("N")[..12];
      var adminBuilder = new NpgsqlConnectionStringBuilder(baseBuilder.ConnectionString)
      {
        Database = "postgres", Pooling = false,
      };
      await using (var admin = new NpgsqlConnection(adminBuilder.ConnectionString))
      {
        await admin.OpenAsync();
        await using var create = new NpgsqlCommand($"CREATE DATABASE {name};", admin);
        await create.ExecuteNonQueryAsync();
      }
      var dbBuilder = new NpgsqlConnectionStringBuilder(baseBuilder.ConnectionString)
      {
        Database = name, Pooling = false,
      };
      await using (var migrationSource =
                   new NpgsqlDataSourceBuilder(dbBuilder.ConnectionString).Build())
      {
        await new VmsDbMigrator(migrationSource, "VmsSingletonTest", AppContext.BaseDirectory,
          "hashtext('ta_reactions_test_migrations')").MigrateAsync();
      }
      var source = new NpgsqlDataSourceBuilder(dbBuilder.ConnectionString).Build();
      return new TempDatabase(name, source);
    }

    public async Task<long> CountAsync(string sql, params object[] values)
    {
      await using var cmd = Source.CreateCommand(sql);
      foreach (var value in values)
        cmd.Parameters.AddWithValue(value);
      return Convert.ToInt64(await cmd.ExecuteScalarAsync());
    }

    public async ValueTask DisposeAsync()
    {
      await Source.DisposeAsync();
      var baseBuilder = new NpgsqlConnectionStringBuilder(
        Environment.GetEnvironmentVariable(DsnVariable)!);
      var adminBuilder = new NpgsqlConnectionStringBuilder(baseBuilder.ConnectionString)
      {
        Database = "postgres", Pooling = false,
      };
      await using var admin = new NpgsqlConnection(adminBuilder.ConnectionString);
      await admin.OpenAsync();
      await using var drop = new NpgsqlCommand(
        $"DROP DATABASE IF EXISTS {Name} WITH (FORCE);", admin);
      await drop.ExecuteNonQueryAsync();
    }
  }

  private static AcceptFactRequest Fact(
    string key, string? contact, bool? active, long seq, string epoch = "epoch-a")
  {
    var request = new AcceptFactRequest
    {
      DeliveryKey = key,
      SourceKind = "camera",
      SourceId = CameraId,
      PartKind = "digital_input",
      PartToken = InputToken,
      Initialized = false,
      PolarityKnown = true,
      ObservedAt = Timestamp.FromDateTime(
        new DateTime(2026, 1, 2, 9, 0, 0, DateTimeKind.Utc).AddSeconds(seq)),
      Epoch = epoch,
      Seq = seq,
      ParametersJson = ByteString.CopyFromUtf8("{}"),
    };
    if (contact is not null)
      request.Contact = contact;
    if (active.HasValue)
      request.Active = active.Value;
    return request;
  }

  [Fact]
  public async Task AFactIsAcceptedAtomicallyWithStateTransitionJobAndOutboxAndRetryIsIdempotent()
  {
    await using var db = await TempDatabase.CreateAsync();
    if (db is null) return;
    var store = new ReactionsStore(db.Source, new FixedClock(new DateTime(2026, 1, 2, 9, 0, 0, DateTimeKind.Utc)));

    var first = await store.AcceptFactAsync(Fact("fact-1", "closed", true, 1), Context, default);
    Assert.True(first.Accepted);
    Assert.False(first.Duplicate);
    Assert.Equal("started", first.Transition);
    var jobId = Assert.Single(first.JobIds);

    Assert.Equal(1, await db.CountAsync("SELECT count(*) FROM ingress_fact;"));
    Assert.Equal(1, await db.CountAsync(
      "SELECT count(*) FROM condition_state WHERE contact = 'closed' AND active AND last_seq = 1;"));
    Assert.Equal(1, await db.CountAsync(
      "SELECT count(*) FROM reaction_transition WHERE transition = 'started';"));
    Assert.Equal(1, await db.CountAsync(
      "SELECT count(*) FROM reaction_job WHERE job_id = $1::uuid AND status = 'pending' AND job_kind = 'condition.transition';",
      jobId));
    Assert.Equal(1, await db.CountAsync(
      "SELECT next_seq FROM outbound_stream WHERE membership_id = $1 AND producer = $2;",
      MembershipId, ReactionsOutbox.Producer));
    Assert.Equal(1, await db.CountAsync(
      "SELECT count(*) FROM outbound_change WHERE fact_kind = 'reaction.fact';"));

    // The same delivery key returns the saved acceptance and writes nothing new.
    var retry = await store.AcceptFactAsync(Fact("fact-1", "closed", true, 1), Context, default);
    Assert.True(retry.Accepted);
    Assert.True(retry.Duplicate);
    Assert.Equal("none", retry.Transition);
    Assert.Equal(1, await db.CountAsync("SELECT count(*) FROM ingress_fact;"));
    Assert.Equal(1, await db.CountAsync("SELECT count(*) FROM reaction_job;"));
    Assert.Equal(1, await db.CountAsync("SELECT count(*) FROM outbound_change;"));

    // The clearing edge and a stale out-of-order repeat.
    var ended = await store.AcceptFactAsync(Fact("fact-2", "open", false, 2), Context, default);
    Assert.Equal("ended", ended.Transition);
    Assert.Single(ended.JobIds);
    var stale = await store.AcceptFactAsync(Fact("fact-3", "closed", true, 1), Context, default);
    Assert.Equal("stale", stale.Transition);
    Assert.Empty(stale.JobIds);
    Assert.Equal(3, await db.CountAsync("SELECT count(*) FROM ingress_fact;"));
    Assert.Equal(2, await db.CountAsync("SELECT count(*) FROM reaction_transition;"));
    Assert.Equal(2, await db.CountAsync("SELECT count(*) FROM reaction_job;"));
    Assert.Equal(3, await db.CountAsync("SELECT count(*) FROM outbound_change;"));

    // The outbox payload is the immutable history snapshot, not a command to repeat locally.
    await using var payloadCmd = db.Source.CreateCommand(
      "SELECT payload FROM outbound_change WHERE seq = 1;");
    var payload = await payloadCmd.ExecuteScalarAsync() as byte[];
    Assert.NotNull(payload);
    var snapshot = JournalSnapshots.DeserializeReaction(payload!);
    Assert.Equal("fact-1", snapshot.DeliveryKey);
    Assert.Equal("device.fact", snapshot.Kind);
    Assert.Equal("started", snapshot.Transition);
  }

  [Fact]
  public async Task WithoutAnActiveMembershipTheOutboxRowStaysLocalAndUnassigned()
  {
    await using var db = await TempDatabase.CreateAsync();
    if (db is null) return;
    var store = new ReactionsStore(db.Source, TimeProvider.System);

    var result = await store.AcceptFactAsync(
      Fact("fact-local", "closed", true, 1), context: null, default);

    Assert.True(result.Accepted);
    Assert.Equal(1, await db.CountAsync("SELECT count(*) FROM ingress_fact;"));
    Assert.Equal(1, await db.CountAsync("SELECT count(*) FROM reaction_job;"));
    Assert.Equal(1, await db.CountAsync(
      "SELECT count(*) FROM outbound_unassigned WHERE fact_kind = 'reaction.fact';"));
    Assert.Equal(0, await db.CountAsync("SELECT count(*) FROM outbound_change;"));
  }

  [Fact]
  public async Task AnInvalidFactWritesNothingAndTheSourceMustRetryTheSameKey()
  {
    await using var db = await TempDatabase.CreateAsync();
    if (db is null) return;
    var store = new ReactionsStore(db.Source, TimeProvider.System);
    var invalid = Fact("fact-bad", "closed", true, 1);
    invalid.ParametersJson = ByteString.CopyFromUtf8("not json");

    await Assert.ThrowsAsync<ArgumentException>(() =>
      store.AcceptFactAsync(invalid, Context, default));
    Assert.Equal(0, await db.CountAsync("SELECT count(*) FROM ingress_fact;"));
    Assert.Equal(0, await db.CountAsync("SELECT count(*) FROM outbound_change;"));
  }

  [Fact]
  public async Task AnOnvifRetentionOperationPersistsEpisodeDecisionWithItsJobAndEachRenewalHasItsKey()
  {
    await using var db = await TempDatabase.CreateAsync();
    if (db is null) return;
    var now = new DateTime(2026, 1, 2, 9, 0, 0, DateTimeKind.Utc);
    var store = new ReactionsStore(db.Source, new FixedClock(now));
    var episode = Guid.NewGuid();

    AcceptRetentionOperationRequest Request(string key, string decision) => new()
    {
      DeliveryKey = key,
      CameraId = CameraId,
      EventId = "onvif-motion",
      AlarmStartTs = Timestamp.FromDateTime(now),
      TimeoutSeconds = 30,
      FilterText = "Motion",
      Topic = "tns1:RuleEngine/CellMotionDetector/Motion",
      SourceKey = "video_main",
      EpisodeUuid = episode.ToString("D"),
      LastSentAt = Timestamp.FromDateTime(now),
      Decision = decision,
      ParametersJson = ByteString.CopyFromUtf8("{\"timeout\":30}"),
    };

    var started = await store.AcceptRetentionOperationAsync(Request("ret-1", "start"), Context, default);
    Assert.True(started.Accepted);
    Assert.False(started.Duplicate);
    Assert.NotEmpty(started.JobId);
    Assert.Equal(1, await db.CountAsync("SELECT count(*) FROM ingress_operation;"));
    Assert.Equal(1, await db.CountAsync(
      "SELECT count(*) FROM reaction_job WHERE job_id = $1::uuid AND job_kind = 'onvif.retain_recording' AND episode_uuid = $2::uuid AND decision = 'start';",
      started.JobId, episode));
    Assert.Equal(1, await db.CountAsync("SELECT count(*) FROM outbound_change;"));

    // A lost response retried with the same key: same job, nothing new written.
    var retried = await store.AcceptRetentionOperationAsync(Request("ret-1", "start"), Context, default);
    Assert.True(retried.Duplicate);
    Assert.Equal(started.JobId, retried.JobId);
    Assert.Equal(1, await db.CountAsync("SELECT count(*) FROM reaction_job;"));

    // An extension has its own key and its own job.
    var renewed = await store.AcceptRetentionOperationAsync(Request("ret-2", "renew"), Context, default);
    Assert.False(renewed.Duplicate);
    Assert.NotEqual(started.JobId, renewed.JobId);
    Assert.Equal(2, await db.CountAsync("SELECT count(*) FROM reaction_job;"));
    Assert.Equal(2, await db.CountAsync("SELECT count(*) FROM outbound_change;"));

    Assert.True(await store.CompleteOperationAsync("ret-1", "done", string.Empty, default));
    Assert.Equal(1, await db.CountAsync(
      "SELECT count(*) FROM reaction_job WHERE job_id = $1::uuid AND status = 'done';",
      started.JobId));
  }
}
