using Google.Protobuf.WellKnownTypes;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Vms.Fs;
using VmsJournal;
using VmsDb;
using ProtoJournal = Vms.Journal;

namespace VmsFs.Tests;

[Collection("outbound-journal-postgres")]
public sealed class OutboundStorageBudgetPostgresTests
{
  private static readonly string? Dsn = Environment.GetEnvironmentVariable("VMS_FS_TEST_DSN");
  private const string Producer = "vmsfs";
  private const string Authority = "site-1";
  private const string ServerId = "vms-east";
  private const string LinkId = "link-east-1";
  private const ulong DeliverySession = 7;
  private const uint TimeoutSeconds = 30;
  private const long LargeBudget = 100_000;
  private const long LossHeadroom = 100;

  private sealed class FixedContextProvider(OutboundSourceContext context) : IOutboundSourceContextProvider
  {
    public Task<OutboundSourceContext?> GetAsync(string cameraId, CancellationToken ct) =>
      Task.FromResult<OutboundSourceContext?>(context);
  }

  private sealed class Fixture : IAsyncDisposable
  {
    public required NpgsqlDataSource Source { get; init; }
    public required OutboundSourceContext Context { get; init; }
    public required OutboundJournalSourceService Service { get; init; }
    public required ProtoJournal.JournalStream Stream { get; init; }
    public required string MembershipId { get; init; }

    public async ValueTask DisposeAsync() => await Source.DisposeAsync();

    public ClipStorage StorageWithBudget(long budget) =>
      BuildStorage(Source, Context, budget);
  }

  private static ClipStorage BuildStorage(
    NpgsqlDataSource source, OutboundSourceContext context, long budget)
  {
    var provider = new FixedContextProvider(context);
    var journal = new OutboundJournal(
      provider, TimeProvider.System, NullLogger<OutboundJournal>.Instance,
      storageBudgetBytes: budget, dataSource: source);
    var options = new DbContextOptionsBuilder<ClipsDbContext>().UseNpgsql(source).Options;
    return new ClipStorage(
      new PooledDbContextFactory<ClipsDbContext>(options),
      source,
      new CameraConfigCache(
        new Vms.Cfg.CfgService.CfgServiceClient(
          Dapr.Client.DaprClient.CreateInvocationInvoker("no-such-cfg")),
        new PostgresCameraPolicySnapshotStore(source),
        NullLogger<CameraConfigCache>.Instance),
      null!, null!, journal);
  }

  private static async Task<Fixture> CreateAsync()
  {
    await using (var migrationSource = new NpgsqlDataSourceBuilder(Dsn).Build())
    {
      await new VmsDbMigrator(migrationSource, "VmsFsTest", AppContext.BaseDirectory, "7743512879")
        .MigrateAsync();
    }
    var source = new NpgsqlDataSourceBuilder(Dsn).Build();
    await using (var clean = source.CreateCommand("""
      DELETE FROM outbound_change;
      DELETE FROM outbound_unassigned;
      DELETE FROM outbound_stream_loss;
      DELETE FROM outbound_stream;
      DELETE FROM outbound_local_counter;
      UPDATE outbound_storage_budget SET used_bytes = 0, limit_bytes = 0 WHERE id = 1;
      """))
      await clean.ExecuteNonQueryAsync();
    var membershipId = "membership-" + Guid.NewGuid().ToString("N");
    var context = new OutboundSourceContext(
      membershipId, Producer, ServerId, Authority, LinkId, DeliverySession, 11, 4);
    return new Fixture
    {
      Source = source,
      Context = context,
      Service = new OutboundJournalSourceService(source, Producer),
      MembershipId = membershipId,
      Stream = new ProtoJournal.JournalStream
      {
        MembershipId = membershipId,
        Producer = Producer,
        Receiver = JournalReceivers.Map,
        Partition = JournalStreamKey.DefaultPartition,
        TargetParent = Authority,
      },
    };
  }

  private static async Task<Guid> RetainAsync(
    Fixture f, ClipStorage storage, string cameraId, string eventId, DateTime start)
  {
    var response = await storage.RetainEventAsync(new RetainEventRequest
    {
      EventId = eventId,
      CameraId = cameraId,
      AlarmStartTs = Timestamp.FromDateTime(start),
      TimeoutSeconds = TimeoutSeconds,
    }, default);
    return response.EventUuid;
  }

  private static async Task<(long Used, long Limit)> BudgetAsync(NpgsqlDataSource source)
  {
    await using var cmd = source.CreateCommand(
      "SELECT used_bytes, limit_bytes FROM outbound_storage_budget WHERE id = 1;");
    await using var reader = await cmd.ExecuteReaderAsync();
    Assert.True(await reader.ReadAsync());
    return (reader.GetInt64(0), reader.GetInt64(1));
  }

  private static async Task SetLimitAsync(NpgsqlDataSource source, long limit)
  {
    await using var cmd = source.CreateCommand(
      "UPDATE outbound_storage_budget SET limit_bytes = $1 WHERE id = 1;");
    cmd.Parameters.AddWithValue(limit);
    await cmd.ExecuteNonQueryAsync();
  }

  private static async Task<List<ProtoJournal.OutboundJournalEntry>> PullAllAsync(
    Fixture f, ulong afterSeq)
  {
    var batch = await f.Service.PullBatch(new ProtoJournal.PullOutboundBatchRequest
    {
      Stream = f.Stream,
      DeliverySessionNumber = DeliverySession,
      AfterSeq = afterSeq,
      MaxFacts = JournalLimits.MaxBatchFacts,
      MaxBytes = JournalLimits.MaxBatchBytes,
    }, new JournalTestCallContext());
    return batch.Entries.ToList();
  }

  private static Task<ProtoJournal.JournalOperationStatus> AckAsync(Fixture f, ulong seq) =>
    f.Service.AckOutboundChanges(new ProtoJournal.AckOutboundChangesRequest
    {
      Stream = f.Stream,
      DeliverySessionNumber = DeliverySession,
      AckSeq = seq,
    }, new JournalTestCallContext());

  [PostgresFact]
  public async Task Quota_exhaustion_records_a_stream_loss_gap_marker_and_resumes_dense_numbering()
  {
    await using var f = await CreateAsync();
    var cameraId = Guid.NewGuid().ToString();
    var start = DateTime.UtcNow;
    var largeStorage = f.StorageWithBudget(LargeBudget);
    var firstUuid = await RetainAsync(
      f, largeStorage, cameraId, "g-" + Guid.NewGuid().ToString("N"), start);
    var (usedAfterFirst, _) = await BudgetAsync(f.Source);
    Assert.True(usedAfterFirst > 0);
    Assert.True(usedAfterFirst < LargeBudget);

    // A budget with room only for a tiny fragment refuses new positions while the local fact is
    // still written; the loss row accumulates both dropped local changes.
    var tightStorage = f.StorageWithBudget(usedAfterFirst + LossHeadroom);
    var lostSecond = await RetainAsync(
      f, tightStorage, cameraId, "g-" + Guid.NewGuid().ToString("N"), start.AddSeconds(1));
    var lostThird = await RetainAsync(
      f, tightStorage, cameraId, "g-" + Guid.NewGuid().ToString("N"), start.AddSeconds(2));
    Assert.NotEqual(firstUuid, lostSecond);
    Assert.NotEqual(lostSecond, lostThird);

    var status = await f.Service.GetSourceStatus(new ProtoJournal.GetJournalSourceStatusRequest
    {
      MembershipId = f.MembershipId,
    }, new JournalTestCallContext());
    var streamStatus = Assert.Single(status.Streams);
    Assert.Equal(1UL, streamStatus.NextSeq);
    Assert.True(streamStatus.Loss.Active);
    Assert.Equal(2UL, streamStatus.Loss.Count);
    Assert.Equal(2UL, streamStatus.Loss.FirstLocalChange);
    Assert.Equal(3UL, streamStatus.Loss.LastLocalChange);
    Assert.Equal("storage_budget_exhausted", streamStatus.Loss.Reason);
    Assert.Equal(0UL, streamStatus.Loss.GapSeq);

    Assert.True((await f.Service.InstallBarrier(new ProtoJournal.InstallJournalBarrierRequest
    {
      MembershipId = f.MembershipId,
      Producer = Producer,
      SessionNumber = DeliverySession,
      Allowed = true,
    }, new JournalTestCallContext())).Success);
    var firstEntries = await PullAllAsync(f, 0);
    Assert.Equal([1UL], firstEntries.Select(e => e.Seq));
    Assert.True((await AckAsync(f, 1)).Success);

    // With room again the next ordinary fact first commits the dense gap marker at seq 2 and then
    // takes its own position at seq 3; numbering never skips or reuses a position.
    var recoveredStorage = f.StorageWithBudget(LargeBudget);
    var fourthUuid = await RetainAsync(
      f, recoveredStorage, cameraId, "g-" + Guid.NewGuid().ToString("N"), start.AddSeconds(3));
    var entries = await PullAllAsync(f, 1);
    Assert.Equal([2UL, 3UL], entries.Select(e => e.Seq));
    Assert.Equal(JournalFactKinds.JournalGap, entries[0].FactKind);
    var gap = JournalSnapshots.DeserializeGap(entries[0].Payload.ToByteArray());
    Assert.Equal(f.MembershipId, gap.MembershipId);
    Assert.Equal(2L, gap.FirstLocalChange);
    Assert.Equal(3L, gap.LastLocalChange);
    Assert.Equal(2L, gap.Count);
    Assert.Equal("storage_budget_exhausted", gap.Reason);
    Assert.Equal(JournalFactKinds.RetentionEpisode, entries[1].FactKind);
    Assert.Equal(fourthUuid, Guid.Parse(entries[1].FactUuid));

    status = await f.Service.GetSourceStatus(new ProtoJournal.GetJournalSourceStatusRequest
    {
      MembershipId = f.MembershipId,
    }, new JournalTestCallContext());
    streamStatus = Assert.Single(status.Streams);
    Assert.False(streamStatus.Loss.Active);
    Assert.Equal(2UL, streamStatus.Loss.GapSeq);
    Assert.Equal(3UL, streamStatus.NextSeq);

    var fifth = await RetainAsync(
      f, recoveredStorage, cameraId, "g-" + Guid.NewGuid().ToString("N"), start.AddSeconds(4));
    var normal = await PullAllAsync(f, 3);
    var next = Assert.Single(normal);
    Assert.Equal(4UL, next.Seq);
    Assert.Equal(fifth, Guid.Parse(next.FactUuid));
  }

  [PostgresFact]
  public async Task Storage_status_warns_at_eighty_percent_and_reports_exhaustion()
  {
    await using var f = await CreateAsync();
    var storage = f.StorageWithBudget(LargeBudget);
    await RetainAsync(f, storage, Guid.NewGuid().ToString(),
      "g-" + Guid.NewGuid().ToString("N"), DateTime.UtcNow);
    var (used, _) = await BudgetAsync(f.Source);
    var limit = used * 5 / 4;
    await SetLimitAsync(f.Source, limit);

    var status = await f.Service.GetSourceStatus(new ProtoJournal.GetJournalSourceStatusRequest
    {
      MembershipId = f.MembershipId,
    }, new JournalTestCallContext());
    Assert.Equal((ulong)used, status.StorageUsedBytes);
    Assert.Equal((ulong)limit, status.StorageLimitBytes);
    Assert.True(status.StorageWarning);
    Assert.False(status.StorageExhausted);

    await SetLimitAsync(f.Source, used);
    status = await f.Service.GetSourceStatus(new ProtoJournal.GetJournalSourceStatusRequest
    {
      MembershipId = f.MembershipId,
    }, new JournalTestCallContext());
    Assert.True(status.StorageWarning);
    Assert.True(status.StorageExhausted);

    var journalStatus = OutboundStorageStatus.From(used, limit);
    Assert.Equal(OutboundStoragePressure.Warning, journalStatus.Pressure);
    Assert.Equal(OutboundStoragePressure.Exhausted, OutboundStorageStatus.From(used, used).Pressure);
    Assert.Equal(OutboundStoragePressure.Normal, OutboundStorageStatus.From(1, 10).Pressure);
  }
}
