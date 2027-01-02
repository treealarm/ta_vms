using Grpc.Core;
using Npgsql;
using VmsDb;
using VmsJournal;
using VmsSingleton.Reactions;
using ProtoJournal = Vms.Journal;

namespace VmsSingleton.Tests;

/// <summary>
/// Plan 47e §3.3: the Node's reactions outbox is served to the link from the reactions database
/// with the same barrier, dense-sequence pull and reconcile acknowledgement as the FS source, so
/// reaction history and alarms reach the Site over 47g.
/// </summary>
public class ReactionsOutboundJournalSourcePostgresTests
{
  private const string DsnVariable = "VMS_REACTIONS_TEST_DSN";
  private const string MembershipId = "membership-1";
  private const string AuthorityId = "authority-1";
  private const string Receiver = "map";
  private const string Partition = JournalStreamKey.DefaultPartition;
  private const string Origin = "vmsreactions/node-1";
  private const ulong Session = 5;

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
      var name = "ta_reactions_outbox_test_" + Guid.NewGuid().ToString("N")[..12];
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

  private static ProtoJournal.JournalStream Stream() => new()
  {
    MembershipId = MembershipId,
    Producer = ReactionsOutbox.Producer,
    Receiver = Receiver,
    Partition = Partition,
    TargetParent = AuthorityId,
  };

  private static async Task SeedStreamAsync(TempDatabase db, int facts)
  {
    await using (var stream = db.Source.CreateCommand("""
      INSERT INTO outbound_stream
        (membership_id, producer, receiver, partition, target_parent, next_seq)
      VALUES ($1, $2, $3, $4, $5, $6);
      """))
    {
      stream.Parameters.AddWithValue(MembershipId);
      stream.Parameters.AddWithValue(ReactionsOutbox.Producer);
      stream.Parameters.AddWithValue(Receiver);
      stream.Parameters.AddWithValue(Partition);
      stream.Parameters.AddWithValue(AuthorityId);
      stream.Parameters.AddWithValue((long)facts);
      await stream.ExecuteNonQueryAsync();
    }
    for (var seq = 1; seq <= facts; seq++)
    {
      var payload = System.Text.Encoding.UTF8.GetBytes($"fact-{seq}");
      var hash = JournalSha256.Hex(payload);
      await using var change = db.Source.CreateCommand("""
        INSERT INTO outbound_change
          (membership_id, producer, receiver, partition, seq, change_uid, fact_kind, fact_uuid,
           fact_revision, part_index, part_count, payload, part_sha256, payload_sha256,
           total_length, occurred_at, source_session_number, assignment_revision,
           config_generation, target_parent, epoch, origin)
        VALUES ($1, $2, $3, $4, $5, $6, $7, $8, 1, 0, 1, $9, $10, $10, $11, now(),
                0, 0, 0, $12, $1, $13);
        """);
      change.Parameters.AddWithValue(MembershipId);
      change.Parameters.AddWithValue(ReactionsOutbox.Producer);
      change.Parameters.AddWithValue(Receiver);
      change.Parameters.AddWithValue(Partition);
      change.Parameters.AddWithValue((long)seq);
      change.Parameters.AddWithValue(Guid.NewGuid());
      change.Parameters.AddWithValue(JournalFactKinds.ReactionFact);
      change.Parameters.AddWithValue(Guid.NewGuid());
      change.Parameters.AddWithValue(payload);
      change.Parameters.AddWithValue(hash);
      change.Parameters.AddWithValue((long)payload.Length);
      change.Parameters.AddWithValue(AuthorityId);
      change.Parameters.AddWithValue(Origin);
      await change.ExecuteNonQueryAsync();
    }
  }

  [Fact]
  public async Task TheReactionsSourceServesAndAcknowledgesTheNodeOutbox()
  {
    await using var db = await TempDatabase.CreateAsync();
    if (db is null)
      return;
    await SeedStreamAsync(db, facts: 2);
    var source = new ReactionsOutboundJournalSource(db.Source);

    var missingBarrier = await Assert.ThrowsAsync<RpcException>(() =>
      source.PullBatchAsync(new ProtoJournal.PullOutboundBatchRequest
      {
        Stream = Stream(),
        DeliverySessionNumber = Session,
      }, DateTime.MaxValue, None));
    Assert.Contains("barrier", missingBarrier.Status.Detail);

    var installed = await source.InstallBarrierAsync(
      new ProtoJournal.InstallJournalBarrierRequest
      {
        MembershipId = MembershipId,
        Producer = ReactionsOutbox.Producer,
        SessionNumber = Session,
        Allowed = true,
      }, DateTime.MaxValue, None);
    Assert.True(installed.Success, installed.Detail);

    var listed = await source.ListStreamsAsync(
      new ProtoJournal.ListOutboundStreamsRequest { MembershipId = MembershipId },
      DateTime.MaxValue, None);
    var stream = Assert.Single(listed.Streams);
    Assert.Equal(ReactionsOutbox.Producer, stream.Producer);
    Assert.Equal(Partition, stream.Partition);

    var batch = await source.PullBatchAsync(new ProtoJournal.PullOutboundBatchRequest
    {
      Stream = Stream(),
      DeliverySessionNumber = Session,
      AfterSeq = 0,
      MaxFacts = 10,
    }, DateTime.MaxValue, None);
    Assert.Equal(2, batch.Entries.Count);
    Assert.Equal(1UL, batch.Entries[0].Seq);
    Assert.Equal(2UL, batch.Entries[1].Seq);
    Assert.Equal("fact-1", System.Text.Encoding.UTF8.GetString(batch.Entries[0].Payload.ToByteArray()));
    Assert.Equal(Origin, batch.Entries[1].Origin);
    Assert.Equal(2UL, batch.NextSeq);
    Assert.Equal(2L, await db.CountAsync(
      "SELECT sent_through FROM outbound_stream WHERE membership_id = $1;", MembershipId));

    var acked = await source.AckOutboundChangesAsync(new ProtoJournal.AckOutboundChangesRequest
    {
      Stream = Stream(),
      DeliverySessionNumber = Session,
      AckSeq = 2,
      Reconcile = true,
    }, DateTime.MaxValue, None);
    Assert.True(acked.Success, acked.Detail);
    Assert.Equal(0L, await db.CountAsync("SELECT count(*) FROM outbound_change;"));
    Assert.Equal(2L, await db.CountAsync(
      "SELECT acked_seq FROM outbound_stream WHERE membership_id = $1;", MembershipId));

    var stale = await source.InstallBarrierAsync(
      new ProtoJournal.InstallJournalBarrierRequest
      {
        MembershipId = MembershipId,
        Producer = ReactionsOutbox.Producer,
        SessionNumber = Session - 1,
        Allowed = true,
      }, DateTime.MaxValue, None);
    Assert.False(stale.Success);
    Assert.Contains("older", stale.Detail);
  }

  [Fact]
  public async Task AReceiverCursorBehindTheAcknowledgedWatermarkRequiresRecovery()
  {
    await using var db = await TempDatabase.CreateAsync();
    if (db is null)
      return;
    await SeedStreamAsync(db, facts: 1);
    var source = new ReactionsOutboundJournalSource(db.Source);
    Assert.True((await source.InstallBarrierAsync(new ProtoJournal.InstallJournalBarrierRequest
    {
      MembershipId = MembershipId,
      Producer = ReactionsOutbox.Producer,
      SessionNumber = Session,
      Allowed = true,
    }, DateTime.MaxValue, None)).Success);

    var batch = await source.PullBatchAsync(new ProtoJournal.PullOutboundBatchRequest
    {
      Stream = Stream(),
      DeliverySessionNumber = Session,
    }, DateTime.MaxValue, None);
    Assert.Single(batch.Entries);
    Assert.True((await source.AckOutboundChangesAsync(new ProtoJournal.AckOutboundChangesRequest
    {
      Stream = Stream(),
      DeliverySessionNumber = Session,
      AckSeq = 1,
    }, DateTime.MaxValue, None)).Success);

    var behind = await source.AckOutboundChangesAsync(new ProtoJournal.AckOutboundChangesRequest
    {
      Stream = Stream(),
      DeliverySessionNumber = Session,
      AckSeq = 0,
      Reconcile = true,
    }, DateTime.MaxValue, None);
    Assert.False(behind.Success);
    Assert.True(behind.RecoveryRequired);
    Assert.Contains("recovery_required", behind.Detail);
    Assert.Equal(1L, await db.CountAsync(
      "SELECT count(*) FROM outbound_stream WHERE recovery_required = true;"));

    var recovery = await Assert.ThrowsAsync<RpcException>(() =>
      source.PullBatchAsync(new ProtoJournal.PullOutboundBatchRequest
      {
        Stream = Stream(),
        DeliverySessionNumber = Session,
        AfterSeq = 1,
      }, DateTime.MaxValue, None));
    Assert.Contains("recovery_required", recovery.Status.Detail);
  }

  private static readonly CancellationToken None = CancellationToken.None;
}
