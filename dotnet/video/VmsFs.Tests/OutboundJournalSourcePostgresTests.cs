using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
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
public sealed class OutboundJournalSourcePostgresTests
{
  private static readonly string? Dsn = Environment.GetEnvironmentVariable("VMS_FS_TEST_DSN");
  private const string Producer = "vmsfs";
  private const string Authority = "site-1";
  private const string ServerId = "vms-east";
  private const string LinkId = "link-east-1";
  private const ulong DeliverySession = 7;
  private const uint TimeoutSeconds = 30;

  private sealed class FixedContextProvider(OutboundSourceContext context) : IOutboundSourceContextProvider
  {
    public OutboundSourceContext? Context { get; set; } = context;

    public Task<OutboundSourceContext?> GetAsync(string cameraId, CancellationToken ct) =>
      Task.FromResult(Context);
  }

  private sealed class Fixture : IAsyncDisposable
  {
    public required NpgsqlDataSource Source { get; init; }
    public required ClipStorage Storage { get; init; }
    public required OutboundJournalSourceService Service { get; init; }
    public required string MembershipId { get; init; }
    public required ProtoJournal.JournalStream Stream { get; init; }
    public required FixedContextProvider Provider { get; init; }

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
      membershipId, Producer, ServerId, Authority, LinkId, DeliverySession, 11, 4));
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
    var service = new OutboundJournalSourceService(source, Producer);
    var stream = new ProtoJournal.JournalStream
    {
      MembershipId = membershipId,
      Producer = Producer,
      Receiver = JournalReceivers.Map,
      Partition = JournalStreamKey.DefaultPartition,
      TargetParent = Authority,
    };
    return new Fixture
    {
      Source = source,
      Storage = storage,
      Service = service,
      MembershipId = membershipId,
      Stream = stream,
      Provider = provider,
    };
  }

  private static async Task<Guid> RetainAsync(
    Fixture f, string cameraId, string eventId, DateTime start, string? trigger = null)
  {
    var response = await f.Storage.RetainEventAsync(new RetainEventRequest
    {
      EventId = eventId,
      CameraId = cameraId,
      AlarmStartTs = Timestamp.FromDateTime(start),
      TimeoutSeconds = TimeoutSeconds,
      Trigger = trigger ?? string.Empty,
    }, default);
    return response.EventUuid;
  }

  private static ProtoJournal.PullOutboundBatchRequest Pull(
    Fixture f, ulong after, uint maxFacts = 0, uint maxBytes = 0) => new()
    {
      Stream = f.Stream,
      DeliverySessionNumber = DeliverySession,
      AfterSeq = after,
      MaxFacts = maxFacts,
      MaxBytes = maxBytes,
    };

  private static OutboundSourceContext ContextFor(string membershipId, ulong session = DeliverySession) =>
    new(membershipId, Producer, ServerId, Authority, LinkId, session, 11, 4);

  private static Task<ProtoJournal.JournalOperationStatus> BarrierAsync(
    Fixture f, ulong session, bool allowed, string? producer = null) =>
    f.Service.InstallBarrier(new ProtoJournal.InstallJournalBarrierRequest
    {
      MembershipId = f.MembershipId,
      Producer = producer ?? Producer,
      SessionNumber = session,
      Allowed = allowed,
    }, new JournalTestCallContext());

  [PostgresFact]
  public async Task PullRequiresTheBarrierAndAckReleasesOnlyTheContiguousPrefix()
  {
    await using var f = await CreateAsync();
    var cameraId = Guid.NewGuid().ToString();
    var eventId = "group-" + Guid.NewGuid().ToString("N");
    var start = DateTime.UtcNow;
    var episode = await RetainAsync(f, cameraId, eventId, start);
    await RetainAsync(f, cameraId, eventId, start.AddSeconds(5));

    // No barrier installed yet: pull is refused, not silently empty.
    var refused = await Assert.ThrowsAsync<RpcException>(
      () => f.Service.PullBatch(Pull(f, 0), new JournalTestCallContext()));
    Assert.Equal(StatusCode.FailedPrecondition, refused.StatusCode);

    Assert.True((await BarrierAsync(f, DeliverySession, true)).Success);
    var batch = await f.Service.PullBatch(Pull(f, 0), new JournalTestCallContext());
    Assert.Equal([1UL, 2UL], batch.Entries.Select(e => e.Seq));
    Assert.Equal(DeliverySession, batch.DeliverySessionNumber);
    Assert.Equal(2UL, batch.NextSeq);
    Assert.All(batch.Entries, e => Assert.Equal(episode, Guid.Parse(e.FactUuid)));

    // A second pull from the receiver's cursor sees nothing new and keeps the sent watermark.
    var none = await f.Service.PullBatch(Pull(f, 2), new JournalTestCallContext());
    Assert.Empty(none.Entries);

    // Ack cannot cover positions never sent (none are ahead, so an over-ack is rejected)...
    var over = await f.Service.AckOutboundChanges(new ProtoJournal.AckOutboundChangesRequest
    {
      Stream = f.Stream,
      DeliverySessionNumber = DeliverySession,
      AckSeq = 5,
    }, new JournalTestCallContext());
    Assert.False(over.Success);
    Assert.Contains("above sent", over.Detail);

    // ...and a prefix ack releases only the confirmed rows.
    var ack = await f.Service.AckOutboundChanges(new ProtoJournal.AckOutboundChangesRequest
    {
      Stream = f.Stream,
      DeliverySessionNumber = DeliverySession,
      AckSeq = 1,
    }, new JournalTestCallContext());
    Assert.True(ack.Success);
    Assert.Equal(1UL, ack.Watermark);
    var remaining = await f.Service.PullBatch(Pull(f, 1), new JournalTestCallContext());
    Assert.Equal([2UL], remaining.Entries.Select(e => e.Seq));
  }

  [PostgresFact]
  public async Task BarrierIsMonotonicAndKeysAStaleSessionOut()
  {
    await using var f = await CreateAsync();
    await RetainAsync(f, Guid.NewGuid().ToString(), "g-" + Guid.NewGuid().ToString("N"), DateTime.UtcNow);
    Assert.True((await BarrierAsync(f, 7, true)).Success);

    var stale = await BarrierAsync(f, 6, true);
    Assert.False(stale.Success);
    Assert.Contains("older", stale.Detail);

    Assert.True((await BarrierAsync(f, 7, false)).Success);
    var reopen = await BarrierAsync(f, 7, true);
    Assert.False(reopen.Success);
    Assert.Contains("re-opened", reopen.Detail);

    var denied = await Assert.ThrowsAsync<RpcException>(
      () => f.Service.PullBatch(Pull(f, 0), new JournalTestCallContext()));
    Assert.Equal(StatusCode.FailedPrecondition, denied.StatusCode);

    // A higher session is admitted and the old delivery number can never pull again.
    Assert.True((await BarrierAsync(f, 8, true)).Success);
    var old = await Assert.ThrowsAsync<RpcException>(() =>
      f.Service.PullBatch(new ProtoJournal.PullOutboundBatchRequest
      {
        Stream = f.Stream,
        DeliverySessionNumber = 7,
        AfterSeq = 0,
      }, new JournalTestCallContext()));
    Assert.Equal(StatusCode.FailedPrecondition, old.StatusCode);
    var fresh = await f.Service.PullBatch(new ProtoJournal.PullOutboundBatchRequest
    {
      Stream = f.Stream,
      DeliverySessionNumber = 8,
      AfterSeq = 0,
    }, new JournalTestCallContext());
    Assert.Single(fresh.Entries);
  }

  [PostgresFact]
  public async Task CursorBehindTheAcknowledgedWatermarkMarksRecoveryWithoutResettingTheCounter()
  {
    await using var f = await CreateAsync();
    var cameraId = Guid.NewGuid().ToString();
    await RetainAsync(f, cameraId, "g1-" + Guid.NewGuid().ToString("N"), DateTime.UtcNow);
    await RetainAsync(f, cameraId, "g2-" + Guid.NewGuid().ToString("N"), DateTime.UtcNow.AddSeconds(1));
    Assert.True((await BarrierAsync(f, DeliverySession, true)).Success);
    await f.Service.PullBatch(Pull(f, 0), new JournalTestCallContext());
    var ack = await f.Service.AckOutboundChanges(new ProtoJournal.AckOutboundChangesRequest
    {
      Stream = f.Stream,
      DeliverySessionNumber = DeliverySession,
      AckSeq = 2,
    }, new JournalTestCallContext());
    Assert.True(ack.Success);

    // The receiver rolled back its database and asks from before the cleaned tail.
    var recovery = await Assert.ThrowsAsync<RpcException>(
      () => f.Service.PullBatch(Pull(f, 1), new JournalTestCallContext()));
    Assert.Equal(StatusCode.FailedPrecondition, recovery.StatusCode);
    Assert.Contains("recovery_required", recovery.Status.Detail);

    var status = await f.Service.GetSourceStatus(
      new ProtoJournal.GetJournalSourceStatusRequest { MembershipId = f.MembershipId },
      new JournalTestCallContext());
    var stream = Assert.Single(status.Streams);
    Assert.True(stream.RecoveryRequired);
    Assert.Equal(2UL, stream.NextSeq);
    Assert.Equal(2UL, stream.AckedSeq);
  }

  [PostgresFact]
  public async Task ReconcileTurnsAConfirmedUnsentPurgeIntoATombstoneAndTheNextPositionHasNoGap()
  {
    await using var f = await CreateAsync();
    var cameraId = Guid.NewGuid().ToString();
    var eventId = "purge-" + Guid.NewGuid().ToString("N");
    var start = DateTime.UtcNow;
    var episode = await RetainAsync(f, cameraId, eventId, start);
    Assert.True((await BarrierAsync(f, DeliverySession, true)).Success);
    await f.Service.PullBatch(Pull(f, 0), new JournalTestCallContext());

    // n is acknowledged; n+1 was pulled (sent) but the receiver has not acknowledged it.
    Assert.True((await f.Service.AckOutboundChanges(new ProtoJournal.AckOutboundChangesRequest
    {
      Stream = f.Stream,
      DeliverySessionNumber = DeliverySession,
      AckSeq = 1,
    }, new JournalTestCallContext())).Success);
    var second = await RetainAsync(f, cameraId, "second-" + Guid.NewGuid().ToString("N"),
      start.AddSeconds(1));
    await f.Service.PullBatch(Pull(f, 1), new JournalTestCallContext());

    // Purge the first episode after it was already acknowledged: it only removes local content.
    // Purge the second, which is sent but unacknowledged: bytes wait for reconciliation.
    Assert.True(await f.Storage.DeleteRetentionEpisodeAsync(episode, "purged", default));
    Assert.True(await f.Storage.DeleteRetentionEpisodeAsync(second, "purged", default));

    // Receiver still has n=1: the unacknowledged position becomes a delete marker in place.
    var reconcile = await f.Service.AckOutboundChanges(new ProtoJournal.AckOutboundChangesRequest
    {
      Stream = f.Stream,
      DeliverySessionNumber = DeliverySession,
      AckSeq = 1,
      Reconcile = true,
    }, new JournalTestCallContext());
    Assert.True(reconcile.Success);
    var marker = await f.Service.PullBatch(Pull(f, 1), new JournalTestCallContext());
    var entry = Assert.Single(marker.Entries);
    Assert.Equal(2UL, entry.Seq);
    Assert.Equal(JournalFactKinds.RetentionTombstone, entry.FactKind);
    Assert.Equal(second, Guid.Parse(entry.FactUuid));
    Assert.Equal("purged", JournalSnapshots.DeserializeTombstone(entry.Payload.ToByteArray()).Result);

    // n+2 follows without a hole after the marker is acknowledged.
    await RetainAsync(f, cameraId, "third-" + Guid.NewGuid().ToString("N"), start.AddSeconds(2));
    Assert.True((await f.Service.AckOutboundChanges(new ProtoJournal.AckOutboundChangesRequest
    {
      Stream = f.Stream,
      DeliverySessionNumber = DeliverySession,
      AckSeq = 2,
    }, new JournalTestCallContext())).Success);
    var next = await f.Service.PullBatch(Pull(f, 2), new JournalTestCallContext());
    Assert.Equal([3UL], next.Entries.Select(e => e.Seq));
  }

  [PostgresFact]
  public async Task ReconcileWithTheReceiverHavingTheUnacknowledgedFactRestoresTheAckWithoutSubstitutingBytes()
  {
    await using var f = await CreateAsync();
    var cameraId = Guid.NewGuid().ToString();
    var first = await RetainAsync(f, cameraId, "p1-" + Guid.NewGuid().ToString("N"), DateTime.UtcNow);
    Assert.True((await BarrierAsync(f, DeliverySession, true)).Success);
    await f.Service.PullBatch(Pull(f, 0), new JournalTestCallContext());
    var second = await RetainAsync(f, cameraId, "p2-" + Guid.NewGuid().ToString("N"),
      DateTime.UtcNow.AddSeconds(1));
    await f.Service.PullBatch(Pull(f, 1), new JournalTestCallContext());

    // Receiver already accepted n+1 before the purge; the author only lost the ack.
    Assert.True(await f.Storage.DeleteRetentionEpisodeAsync(second, "purged", default));
    var reconcile = await f.Service.AckOutboundChanges(new ProtoJournal.AckOutboundChangesRequest
    {
      Stream = f.Stream,
      DeliverySessionNumber = DeliverySession,
      AckSeq = 2,
      Reconcile = true,
    }, new JournalTestCallContext());
    Assert.True(reconcile.Success);
    Assert.Equal(2UL, reconcile.Watermark);

    // Both rows are released by the restored ack; no substitute bytes were ever generated.
    var status = await f.Service.GetSourceStatus(
      new ProtoJournal.GetJournalSourceStatusRequest { MembershipId = f.MembershipId },
      new JournalTestCallContext());
    Assert.Equal(0UL, Assert.Single(status.Streams).PendingCount);

    await RetainAsync(f, cameraId, "p3-" + Guid.NewGuid().ToString("N"), DateTime.UtcNow.AddSeconds(2));
    var next = await f.Service.PullBatch(Pull(f, 2), new JournalTestCallContext());
    Assert.Equal([3UL], next.Entries.Select(e => e.Seq));
  }

  [PostgresFact]
  public async Task LargeFactIsPulledAsVerifiedPartsSharingTheFactIdAndBatchLimitsHold()
  {
    await using var f = await CreateAsync();
    var cameraId = Guid.NewGuid().ToString();
    var eventId = "large-" + Guid.NewGuid().ToString("N");
    var trigger = new string('x', JournalLimits.MaxPartBytes + 1024);
    var episode = await RetainAsync(f, cameraId, eventId, DateTime.UtcNow, trigger);
    Assert.True((await BarrierAsync(f, DeliverySession, true)).Success);

    var batch = await f.Service.PullBatch(Pull(f, 0, maxBytes: (uint)JournalLimits.MaxBatchBytes),
      new JournalTestCallContext());
    Assert.True(batch.Entries.Count >= 2);
    Assert.All(batch.Entries, e => Assert.Equal(episode, Guid.Parse(e.FactUuid)));
    Assert.Equal([0u, 1u], batch.Entries.Select(e => e.PartIndex).ToArray());
    Assert.All(batch.Entries, e => Assert.Equal(2u, e.PartCount));
    var full = batch.Entries.SelectMany(e => e.Payload.ToByteArray()).ToArray();
    Assert.Equal(batch.Entries[0].PayloadSha256, JournalSha256.Hex(full));
    Assert.Equal((ulong)full.Length, batch.Entries[0].TotalLength);
    JournalRules.ValidateBatch(JournalProto.FromProto(batch));
  }

  [PostgresFact]
  public async Task MembershipChangeFreezesTheOldEpochAndKeepsItsTailLocal()
  {
    await using var f = await CreateAsync();
    var oldMembership = f.MembershipId;
    var cameraId = Guid.NewGuid().ToString();
    var start = DateTime.UtcNow;
    await RetainAsync(f, cameraId, "old-" + Guid.NewGuid().ToString("N"), start);
    Assert.True((await BarrierAsync(f, DeliverySession, true)).Success);
    var pulled = await f.Service.PullBatch(Pull(f, 0), new JournalTestCallContext());
    Assert.Single(pulled.Entries);

    // The membership epoch changes: the new fact opens addressing in the new epoch and freezes
    // every earlier epoch in the same owner transaction.
    var newMembership = "membership-" + Guid.NewGuid().ToString("N");
    f.Provider.Context = ContextFor(newMembership, 8);
    var newFact = await RetainAsync(f, cameraId, "new-" + Guid.NewGuid().ToString("N"),
      start.AddSeconds(1));

    var oldStatus = Assert.Single(
      (await f.Service.GetSourceStatus(
        new ProtoJournal.GetJournalSourceStatusRequest { MembershipId = oldMembership },
        new JournalTestCallContext())).Streams);
    Assert.True(oldStatus.AddressingFrozen);
    Assert.Equal("membership_changed", oldStatus.AddressingDetail);
    Assert.Equal(1UL, oldStatus.PendingCount);

    // The frozen epoch can no longer be pulled or acknowledged: its unconfirmed tail stays local.
    var refusal = await Assert.ThrowsAsync<RpcException>(() =>
      f.Service.PullBatch(Pull(f, 0), new JournalTestCallContext()));
    Assert.Equal(StatusCode.FailedPrecondition, refusal.StatusCode);
    Assert.Contains("addressing barrier", refusal.Status.Detail, StringComparison.OrdinalIgnoreCase);
    var ackRefusal = await Assert.ThrowsAsync<RpcException>(() =>
      f.Service.AckOutboundChanges(new ProtoJournal.AckOutboundChangesRequest
      {
        Stream = f.Stream,
        DeliverySessionNumber = DeliverySession,
        AckSeq = 1,
      }, new JournalTestCallContext()));
    Assert.Equal(StatusCode.FailedPrecondition, ackRefusal.StatusCode);

    // The new epoch starts its own dense sequence at 1.
    var newStream = new ProtoJournal.JournalStream
    {
      MembershipId = newMembership,
      Producer = Producer,
      Receiver = JournalReceivers.Map,
      Partition = JournalStreamKey.DefaultPartition,
      TargetParent = Authority,
    };
    Assert.True((await f.Service.InstallBarrier(new ProtoJournal.InstallJournalBarrierRequest
    {
      MembershipId = newMembership,
      Producer = Producer,
      SessionNumber = 8,
      Allowed = true,
    }, new JournalTestCallContext())).Success);
    var newBatch = await f.Service.PullBatch(new ProtoJournal.PullOutboundBatchRequest
    {
      Stream = newStream,
      DeliverySessionNumber = 8,
      AfterSeq = 0,
    }, new JournalTestCallContext());
    var entry = Assert.Single(newBatch.Entries);
    Assert.Equal(1UL, entry.Seq);
    Assert.Equal(newFact, Guid.Parse(entry.FactUuid));
    Assert.Equal(newMembership, entry.Epoch);
  }

  [PostgresFact]
  public async Task RecoveryReportNamesTheGapAndFindsBackupCandidatesWithoutResettingTheCounter()
  {
    await using var f = await CreateAsync();
    var cameraId = Guid.NewGuid().ToString();
    var start = DateTime.UtcNow;
    await RetainAsync(f, cameraId, "r1-" + Guid.NewGuid().ToString("N"), start);
    await RetainAsync(f, cameraId, "r2-" + Guid.NewGuid().ToString("N"), start.AddSeconds(1));
    Assert.True((await BarrierAsync(f, DeliverySession, true)).Success);
    await f.Service.PullBatch(Pull(f, 0), new JournalTestCallContext());
    Assert.True((await f.Service.AckOutboundChanges(new ProtoJournal.AckOutboundChangesRequest
    {
      Stream = f.Stream,
      DeliverySessionNumber = DeliverySession,
      AckSeq = 2,
    }, new JournalTestCallContext())).Success);

    // The receiver reports a cursor behind the acknowledged watermark: positions 2..2 are the
    // gap; the owner already released them, the backup journal still has the inserted snapshot.
    var reconcile = await f.Service.AckOutboundChanges(new ProtoJournal.AckOutboundChangesRequest
    {
      Stream = f.Stream,
      DeliverySessionNumber = DeliverySession,
      AckSeq = 1,
      Reconcile = true,
    }, new JournalTestCallContext());
    Assert.False(reconcile.Success);
    Assert.True(reconcile.RecoveryRequired);
    Assert.Contains("recovery_required", reconcile.Detail);

    var report = await f.Service.GetRecoveryReport(
      new ProtoJournal.GetJournalRecoveryReportRequest { Stream = f.Stream },
      new JournalTestCallContext());
    Assert.True(report.Found);
    Assert.Equal(1UL, report.ReceiverCursor);
    Assert.Equal(2UL, report.AckedSeq);
    Assert.Equal(2UL, report.NextSeq);
    Assert.Equal(2UL, report.GapFrom);
    Assert.Equal(2UL, report.GapTo);
    Assert.Equal(0UL, report.OwnerRows);
    Assert.Equal(1UL, report.BackupRows);
    Assert.Equal("backup_journal_candidates_found", report.Hint);

    var status = Assert.Single(
      (await f.Service.GetSourceStatus(
        new ProtoJournal.GetJournalSourceStatusRequest { MembershipId = f.MembershipId },
        new JournalTestCallContext())).Streams);
    Assert.True(status.RecoveryRequired);
    Assert.True(status.Recovery.Found);
    Assert.Equal(2UL, status.Recovery.GapFrom);
    Assert.Equal(2UL, status.Recovery.GapTo);

    // The counter is never reset: next_seq and acked_seq stay where they were.
    await using var cmd = f.Source.CreateCommand("""
      SELECT next_seq, acked_seq FROM outbound_stream
      WHERE membership_id = $1 AND producer = $2 AND receiver = $3 AND partition = $4;
      """);
    cmd.Parameters.AddWithValue(f.MembershipId);
    cmd.Parameters.AddWithValue(Producer);
    cmd.Parameters.AddWithValue(JournalReceivers.Map);
    cmd.Parameters.AddWithValue(JournalStreamKey.DefaultPartition);
    await using var reader = await cmd.ExecuteReaderAsync();
    Assert.True(await reader.ReadAsync());
    Assert.Equal(2L, reader.GetInt64(0));
    Assert.Equal(2L, reader.GetInt64(1));
  }
}
