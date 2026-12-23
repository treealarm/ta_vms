using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace VmsAnalytics.Tests;

[Collection("analytics-postgres")]
public sealed class DetectionIdempotencyPostgresTests
{
  private const long TrackId = 7;
  private const uint TimeoutSeconds = 30;
  private static readonly byte[] Jpeg = [1, 2, 3, 4];
  private static readonly ObjectSessionPolicy Policy = new(TimeSpan.FromMinutes(5));

  private sealed class CountingObjectSessionStore(IObjectSessionStore inner) : IObjectSessionStore
  {
    public int Calls { get; private set; }

    public Task<SessionDecision> SelectEventIdAsync(
      string objectId, DateTime detectedAtUtc, CancellationToken ct = default)
    {
      Calls++;
      return inner.SelectEventIdAsync(objectId, detectedAtUtc, ct);
    }
  }

  private sealed class ThrowAfterWriteCropWriter(IDetectionCropWriter inner) : IDetectionCropWriter
  {
    public int Calls { get; private set; }
    public bool ThrowNext { get; set; } = true;

    public Task<CropWriteTarget?> PlanAsync(
      string cameraId, DetectionDeliveryKey key, CancellationToken ct) =>
      inner.PlanAsync(cameraId, key, ct);

    public async Task<bool> WriteAsync(
      string storageId, string relativePath, byte[] jpeg, CancellationToken ct)
    {
      Calls++;
      var ok = await inner.WriteAsync(storageId, relativePath, jpeg, ct);
      if (ThrowNext)
      {
        ThrowNext = false;
        throw new InvalidOperationException("crash after crop write");
      }
      return ok;
    }
  }

  private sealed class ThrowAfterSendRetainSender(IRetainEventSender inner) : IRetainEventSender
  {
    public int Calls { get; private set; }
    public bool ThrowNext { get; set; } = true;

    public async Task<RetainEventOutcome> SendAsync(RetainEventCall call, CancellationToken ct)
    {
      Calls++;
      var outcome = await inner.SendAsync(call, ct);
      if (ThrowNext)
      {
        ThrowNext = false;
        throw new OperationCanceledException();
      }
      return outcome;
    }
  }

  private sealed class RecordingSink : IAnalyticsEventSink
  {
    public List<AnalyticsEventPublisher.Message> Sent { get; } = [];
    public TaskCompletionSource FirstMessage { get; } =
      new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Task PublishAsync(AnalyticsEventPublisher.Message message, CancellationToken ct)
    {
      Sent.Add(message);
      FirstMessage.TrySetResult();
      return Task.CompletedTask;
    }
  }

  private sealed class Harness
  {
    public FakeObjectIdentityResolver Resolver { get; }
    public CountingObjectSessionStore SessionStore { get; }
    public EmbeddingSpaceRegistry Spaces { get; } = new();
    public DetectionEmbeddingWriter Writer { get; }
    public PostgresDetectionDeliveryStore Deliveries { get; }
    public IDetectionCropWriter Crop { get; }
    public IRetainEventSender Retain { get; }
    public DetectionSaveService Service { get; }

    public Harness(
      AnalyticsPostgres.Fixture fixture,
      IDetectionCropWriter? crop = null,
      IRetainEventSender? retain = null,
      FakeObjectIdentityResolver? resolver = null,
      EmbeddingSpaceRegistry? spaces = null)
    {
      Resolver = resolver ?? new FakeObjectIdentityResolver();
      SessionStore = new CountingObjectSessionStore(
        new PostgresObjectSessionStore(fixture.Factory, Policy));
      if (spaces is not null)
        Spaces = spaces;
      Writer = new DetectionEmbeddingWriter(fixture.Factory, Spaces);
      Deliveries = new PostgresDetectionDeliveryStore(
        fixture.DataSource, fixture.Factory, Writer);
      Crop = crop ?? new FakeCropWriter { PlanResult = null };
      Retain = retain ?? new FakeRetainSender();
      var sessions = new ObjectSessionService(
        SessionStore, Policy, NullLogger<ObjectSessionService>.Instance,
        () => DateTime.UtcNow);
      Service = new DetectionSaveService(
        Deliveries, Resolver, sessions, Crop, Retain,
        new AnalyticsNode(TestDetection.ServerId),
        NullLogger<DetectionSaveService>.Instance);
    }

    public Task<DetectionSaveResult> SaveAsync(
      Analytics.DetectionEvent evt, bool retain = true, bool storeEmbeddings = true,
      CancellationToken ct = default) =>
      Service.SaveAsync(
        evt, TestDetection.Effective(evt), TestDetection.CameraA, TestDetection.PersonKind,
        evt.DetectedAt.ToDateTime(), retain, storeEmbeddings, TimeoutSeconds, ct);
  }

  private static (TempDirectory Temp, DetectionCropWriter Crop) RealCrop()
  {
    var temp = new TempDirectory();
    var lookup = new FakeCameraStorageLookup();
    lookup.Roots[TestDetection.StorageA] = temp.FullPath;
    lookup.Primaries[TestDetection.CameraA] = TestDetection.StorageA;
    var crop = new DetectionCropWriter(lookup, NullLogger<DetectionCropWriter>.Instance);
    return (temp, crop);
  }

  [PostgresFact]
  public async Task FullSaveWritesOneFileRowEmbeddingAndDuplicateReturnsSameUid()
  {
    await using var fixture = await AnalyticsPostgres.OpenAsync();
    if (fixture is null) return;
    var (temp, crop) = RealCrop();
    using var _temp = temp;
    var retain = new FakeRetainSender();
    var harness = new Harness(fixture, crop: crop, retain: retain);
    var at = DetectionDeliveryKey.CanonicalUtc(DateTime.UtcNow);
    var evt = TestDetection.Event(trackId: TrackId, detectedAt: at, cropJpeg: Jpeg);

    var first = await harness.SaveAsync(evt);

    Assert.Equal(DetectionSaveStatus.Saved, first.Status);
    Assert.Equal("obj-test", first.ObjectId);
    Assert.StartsWith("evt-", first.EventId);
    Assert.NotNull(first.EventUuid);
    var key = DetectionDeliveryKey.Create(
      TestDetection.CameraA, TrackId, TestDetection.PersonKind, at);

    await using (var db = await fixture.Factory.CreateDbContextAsync())
    {
      var delivery = await db.DetectionDeliveries.SingleAsync();
      Assert.Equal("obj-test", delivery.ObjectId);
      Assert.Equal(first.EventId, delivery.EventId);
      Assert.Equal(DeliveryStates.Done, delivery.CropState);
      Assert.Equal(TestDetection.StorageA, delivery.StorageId);
      Assert.Equal(DetectionCropWriter.BuildRelativePath(key), delivery.CropPath);
      Assert.Equal(DeliveryStates.Done, delivery.RetainState);
      Assert.Equal(first.EventUuid, delivery.EventUuid);
      Assert.NotNull(delivery.DetectionId);

      var detection = await db.Detections.SingleAsync();
      Assert.Equal(first.DetectionUid, detection.Uid);
      Assert.Equal(first.EventUuid, detection.EventUuid);
      Assert.Equal("obj-test", detection.ObjectId);
      Assert.Equal(delivery.CropPath, detection.CropPath);

      var embedding = await db.DetectionEmbeddings.SingleAsync();
      Assert.Equal(detection.Id, embedding.DetectionId);
      Assert.Equal(TestDetection.CameraA, embedding.CameraId);
      Assert.Equal(at, embedding.DetectedAt);
      Assert.Equal(TestDetection.PersonKind, embedding.Kind);
      Assert.Equal(TestDetection.Model, embedding.Model);
      Assert.Equal(1, await db.Database
        .SqlQueryRaw<int>("SELECT count(*)::int AS \"Value\" FROM embedding_spaces")
        .SingleAsync());
    }
    Assert.True(harness.Spaces.IsRegistered(TestDetection.PersonKind, TestDetection.Model, 2));
    Assert.Single(retain.Calls);
    Assert.Equal(key.Canonical, retain.Calls.Single().DeliveryKey);
    Assert.Equal(1, harness.SessionStore.Calls);

    var relative = DetectionCropWriter.BuildRelativePath(key);
    var finalPath = Path.Combine(temp.FullPath, relative);
    Assert.Equal(Jpeg, await File.ReadAllBytesAsync(finalPath));
    Assert.False(File.Exists(finalPath + ".tmp"));
    Assert.Single(Directory.GetFiles(temp.FullPath, "*", SearchOption.AllDirectories));

    var duplicateResolver = new FakeObjectIdentityResolver();
    var duplicateRetain = new FakeRetainSender();
    var duplicate = new Harness(fixture, crop: crop, retain: duplicateRetain, resolver: duplicateResolver);
    var second = await duplicate.SaveAsync(evt);

    Assert.Equal(DetectionSaveStatus.AlreadySaved, second.Status);
    Assert.Equal(first.DetectionUid, second.DetectionUid);
    Assert.Equal(first.EventId, second.EventId);
    Assert.Equal(0, duplicateResolver.ResolveCalls);
    Assert.Empty(duplicateRetain.Calls);
    await using (var db = await fixture.Factory.CreateDbContextAsync())
    {
      Assert.Equal(1, await db.Detections.CountAsync());
      Assert.Equal(1, await db.DetectionEmbeddings.CountAsync());
      Assert.Equal(1, await db.DetectionDeliveries.CountAsync());
    }
    Assert.Single(Directory.GetFiles(temp.FullPath, "*", SearchOption.AllDirectories));
  }

  [PostgresFact]
  public async Task RepeatedMapEventOfferPublishesTheDetectionOnce()
  {
    await using var fixture = await AnalyticsPostgres.OpenAsync();
    if (fixture is null) return;
    var harness = new Harness(fixture);
    var at = DetectionDeliveryKey.CanonicalUtc(DateTime.UtcNow);
    var result = await harness.SaveAsync(TestDetection.Event(trackId: TrackId, detectedAt: at));
    var sink = new RecordingSink();
    var publisher = new AnalyticsEventPublisher(
      fixture.Factory, sink, new AnalyticsNode(TestDetection.ServerId),
      NullLogger<AnalyticsEventPublisher>.Instance);

    publisher.Offer(result.DetectionUid);
    publisher.Offer(result.DetectionUid);
    await publisher.StartAsync(CancellationToken.None);
    try
    {
      await sink.FirstMessage.Task.WaitAsync(TimeSpan.FromSeconds(5));
      await Task.Delay(200);
      Assert.Single(sink.Sent);
      Assert.Equal(result.DetectionUid, sink.Sent.Single().DetectionUid);
    }
    finally
    {
      await publisher.StopAsync(CancellationToken.None);
      publisher.Dispose();
    }
  }

  [PostgresFact]
  public async Task FailureBeforeCropResumesWithoutReselectingObjectOrGroup()
  {
    await using var fixture = await AnalyticsPostgres.OpenAsync();
    if (fixture is null) return;
    var crop = new FakeCropWriter { PlanError = new InvalidOperationException("storage down") };
    var harness = new Harness(fixture, crop: crop);
    var at = DetectionDeliveryKey.CanonicalUtc(DateTime.UtcNow);
    var evt = TestDetection.Event(trackId: TrackId, detectedAt: at, cropJpeg: Jpeg);

    await Assert.ThrowsAsync<InvalidOperationException>(() => harness.SaveAsync(evt));
    var key = DetectionDeliveryKey.Create(
      TestDetection.CameraA, TrackId, TestDetection.PersonKind, at);
    await using (var db = await fixture.Factory.CreateDbContextAsync())
    {
      var delivery = await db.DetectionDeliveries.SingleAsync();
      Assert.Equal("obj-test", delivery.ObjectId);
      Assert.StartsWith("evt-", delivery.EventId);
      Assert.Equal(DeliveryStates.Pending, delivery.CropState);
      Assert.Null(delivery.DetectionId);
    }

    crop.PlanError = null;
    var retry = await harness.SaveAsync(evt);

    Assert.Equal(DetectionSaveStatus.Saved, retry.Status);
    Assert.Equal("obj-test", retry.ObjectId);
    Assert.StartsWith("evt-", retry.EventId);
    Assert.Equal(1, harness.Resolver.ResolveCalls);
    Assert.Equal(1, harness.SessionStore.Calls);
    await using (var db = await fixture.Factory.CreateDbContextAsync())
    {
      Assert.Single(await db.ObjectSessions.ToListAsync());
      Assert.Equal(1, await db.Detections.CountAsync());
    }
  }

  [PostgresFact]
  public async Task CrashAfterCropWriteRewritesTheSameFileOnRetry()
  {
    await using var fixture = await AnalyticsPostgres.OpenAsync();
    if (fixture is null) return;
    var (temp, realCrop) = RealCrop();
    using var _temp = temp;
    var crashing = new ThrowAfterWriteCropWriter(realCrop);
    var harness = new Harness(fixture, crop: crashing);
    var at = DetectionDeliveryKey.CanonicalUtc(DateTime.UtcNow);
    var evt = TestDetection.Event(trackId: TrackId, detectedAt: at, cropJpeg: Jpeg);

    await Assert.ThrowsAsync<InvalidOperationException>(() => harness.SaveAsync(evt));
    var key = DetectionDeliveryKey.Create(
      TestDetection.CameraA, TrackId, TestDetection.PersonKind, at);
    var relative = DetectionCropWriter.BuildRelativePath(key);
    var finalPath = Path.Combine(temp.FullPath, relative);
    Assert.True(File.Exists(finalPath));
    await using (var db = await fixture.Factory.CreateDbContextAsync())
    {
      var delivery = await db.DetectionDeliveries.SingleAsync();
      Assert.Equal(DeliveryStates.Started, delivery.CropState);
      Assert.Equal(TestDetection.StorageA, delivery.StorageId);
      Assert.Equal(relative, delivery.CropPath);
      Assert.Null(delivery.DetectionId);
    }

    var retryHarness = new Harness(fixture, crop: realCrop);
    var retry = await retryHarness.SaveAsync(evt);

    Assert.Equal(DetectionSaveStatus.Saved, retry.Status);
    Assert.Single(Directory.GetFiles(temp.FullPath, "*", SearchOption.AllDirectories));
    Assert.Equal(Jpeg, await File.ReadAllBytesAsync(finalPath));
    await using (var db = await fixture.Factory.CreateDbContextAsync())
    {
      var delivery = await db.DetectionDeliveries.SingleAsync();
      Assert.Equal(DeliveryStates.Done, delivery.CropState);
      Assert.Equal(relative, delivery.CropPath);
      Assert.NotNull(delivery.DetectionId);
    }
  }

  [PostgresFact]
  public async Task CrashAfterRetainSuccessRetriesSameKeyToOneUuid()
  {
    await using var fixture = await AnalyticsPostgres.OpenAsync();
    if (fixture is null) return;
    var innerRetain = new FakeRetainSender();
    var crashing = new ThrowAfterSendRetainSender(innerRetain);
    var harness = new Harness(fixture, retain: crashing);
    var at = DetectionDeliveryKey.CanonicalUtc(DateTime.UtcNow);
    var evt = TestDetection.Event(trackId: TrackId, detectedAt: at);

    await Assert.ThrowsAnyAsync<OperationCanceledException>(() => harness.SaveAsync(evt));
    await using (var db = await fixture.Factory.CreateDbContextAsync())
    {
      var delivery = await db.DetectionDeliveries.SingleAsync();
      Assert.Equal(DeliveryStates.Started, delivery.RetainState);
      Assert.Null(delivery.EventUuid);
      Assert.Null(delivery.DetectionId);
    }
    Assert.Single(innerRetain.Calls);

    crashing.ThrowNext = false;
    var retry = await harness.SaveAsync(evt);

    Assert.Equal(DetectionSaveStatus.Saved, retry.Status);
    Assert.NotNull(retry.EventUuid);
    Assert.Equal(2, innerRetain.Calls.Count);
    Assert.Equal(innerRetain.Calls[0].DeliveryKey, innerRetain.Calls[1].DeliveryKey);
    await using (var db = await fixture.Factory.CreateDbContextAsync())
    {
      var delivery = await db.DetectionDeliveries.SingleAsync();
      Assert.Equal(DeliveryStates.Done, delivery.RetainState);
      Assert.Equal(retry.EventUuid, delivery.EventUuid);
      var detection = await db.Detections.SingleAsync();
      Assert.Equal(retry.EventUuid, detection.EventUuid);
      Assert.Equal(1, await db.Detections.CountAsync());
    }
  }

  [PostgresFact]
  public async Task RetainFailureAndUnarmedAreRecordedAndNotRetried()
  {
    await using var fixture = await AnalyticsPostgres.OpenAsync();
    if (fixture is null) return;
    var failing = new FakeRetainSender { Succeed = false };
    var harness = new Harness(fixture, retain: failing);
    var at = DetectionDeliveryKey.CanonicalUtc(DateTime.UtcNow);
    var evt = TestDetection.Event(trackId: TrackId, detectedAt: at);

    var first = await harness.SaveAsync(evt);
    var duplicate = await harness.SaveAsync(evt);

    Assert.Equal(DetectionSaveStatus.Saved, first.Status);
    Assert.Null(first.EventUuid);
    Assert.Equal(DetectionSaveStatus.AlreadySaved, duplicate.Status);
    Assert.Single(failing.Calls);
    await using (var db = await fixture.Factory.CreateDbContextAsync())
    {
      var delivery = await db.DetectionDeliveries.SingleAsync();
      Assert.Equal(DeliveryStates.Failed, delivery.RetainState);
      Assert.Null((await db.Detections.SingleAsync()).EventUuid);
    }

    await using var fixture2 = await AnalyticsPostgres.OpenAsync();
    if (fixture2 is null) return;
    var unarmedRetain = new FakeRetainSender();
    var unarmed = new Harness(fixture2, retain: unarmedRetain);
    var unarmedResult = await unarmed.SaveAsync(evt, retain: false);

    Assert.Equal(DetectionSaveStatus.Saved, unarmedResult.Status);
    Assert.Empty(unarmedRetain.Calls);
    await using (var db = await fixture2.Factory.CreateDbContextAsync())
      Assert.Equal(DeliveryStates.Skipped, (await db.DetectionDeliveries.SingleAsync()).RetainState);
  }

  [PostgresFact]
  public async Task EmbeddingWriteFailureRollsBackDetectionRowAndJournalLink()
  {
    await using var fixture = await AnalyticsPostgres.OpenAsync();
    if (fixture is null) return;
    await using (var cmd = fixture.DataSource.CreateCommand("""
      CREATE OR REPLACE FUNCTION test_fail_embedding() RETURNS trigger
      LANGUAGE plpgsql AS $$ BEGIN RAISE EXCEPTION 'embedding insert failed'; END $$;
      CREATE TRIGGER test_fail_embedding_trg BEFORE INSERT ON detection_embeddings
      FOR EACH ROW EXECUTE FUNCTION test_fail_embedding();
      """))
    {
      await cmd.ExecuteNonQueryAsync();
    }

    var spaces = new EmbeddingSpaceRegistry();
    var harness = new Harness(fixture, spaces: spaces);
    var at = DetectionDeliveryKey.CanonicalUtc(DateTime.UtcNow);
    var evt = TestDetection.Event(trackId: TrackId, detectedAt: at);
    try
    {
      await Assert.ThrowsAnyAsync<Exception>(() => harness.SaveAsync(evt));

      await using (var db = await fixture.Factory.CreateDbContextAsync())
      {
        Assert.Equal(0, await db.Detections.CountAsync());
        Assert.Equal(0, await db.DetectionEmbeddings.CountAsync());
        var delivery = await db.DetectionDeliveries.SingleAsync();
        Assert.Null(delivery.DetectionId);
        Assert.Equal(DeliveryStates.Done, delivery.CropState);
        Assert.Equal(DeliveryStates.Done, delivery.RetainState);
        Assert.Equal(0, await db.Database
          .SqlQueryRaw<int>("SELECT count(*)::int AS \"Value\" FROM embedding_spaces")
          .SingleAsync());
      }
      Assert.False(spaces.IsRegistered(TestDetection.PersonKind, TestDetection.Model, 2));
    }
    finally
    {
      await using var drop = fixture.DataSource.CreateCommand(
        "DROP TRIGGER IF EXISTS test_fail_embedding_trg ON detection_embeddings; " +
        "DROP FUNCTION IF EXISTS test_fail_embedding();");
      await drop.ExecuteNonQueryAsync();
    }

    var retry = await harness.SaveAsync(evt);

    Assert.Equal(DetectionSaveStatus.Saved, retry.Status);
    Assert.True(spaces.IsRegistered(TestDetection.PersonKind, TestDetection.Model, 2));
    await using (var db = await fixture.Factory.CreateDbContextAsync())
    {
      Assert.Equal(1, await db.Detections.CountAsync());
      Assert.Equal(1, await db.DetectionEmbeddings.CountAsync());
      var delivery = await db.DetectionDeliveries.SingleAsync();
      Assert.NotNull(delivery.DetectionId);
    }
  }

  [PostgresFact]
  public async Task ConcurrentDuplicateWaitsForOwnerThenReturnsAlreadySaved()
  {
    await using var fixture = await AnalyticsPostgres.OpenAsync();
    if (fixture is null) return;
    var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var writes = 0;
    var crop = new FakeCropWriter
    {
      OnWrite = async (_, _, _) =>
      {
        Interlocked.Increment(ref writes);
        entered.TrySetResult();
        await release.Task;
        return true;
      },
    };
    var retain = new FakeRetainSender();
    var harness = new Harness(fixture, crop: crop, retain: retain);
    var at = DetectionDeliveryKey.CanonicalUtc(DateTime.UtcNow);
    var evt = TestDetection.Event(trackId: TrackId, detectedAt: at, cropJpeg: Jpeg);

    var first = harness.SaveAsync(evt);
    await entered.Task;
    var second = harness.SaveAsync(evt);

    await Task.Delay(150);
    Assert.False(second.IsCompleted);
    release.TrySetResult();

    var results = await Task.WhenAll(first, second);
    Assert.Equal(DetectionSaveStatus.Saved, results[0].Status);
    Assert.Equal(DetectionSaveStatus.AlreadySaved, results[1].Status);
    Assert.Equal(results[0].DetectionUid, results[1].DetectionUid);
    Assert.Equal(1, writes);
    Assert.Single(retain.Calls);
    await using (var db = await fixture.Factory.CreateDbContextAsync())
    {
      Assert.Equal(1, await db.Detections.CountAsync());
      Assert.Equal(1, await db.DetectionDeliveries.CountAsync());
    }
  }

  [PostgresFact]
  public async Task DeletingDetectionCascadesTheJournalRow()
  {
    await using var fixture = await AnalyticsPostgres.OpenAsync();
    if (fixture is null) return;
    var harness = new Harness(fixture);
    var at = DetectionDeliveryKey.CanonicalUtc(DateTime.UtcNow);
    await harness.SaveAsync(TestDetection.Event(trackId: TrackId, detectedAt: at));

    await using (var db = await fixture.Factory.CreateDbContextAsync())
    {
      var detection = await db.Detections.SingleAsync();
      db.Detections.Remove(detection);
      await db.SaveChangesAsync();
      Assert.Equal(0, await db.DetectionDeliveries.CountAsync());
    }
  }

  [PostgresFact]
  public async Task CleanupRemovesStaleSessionsAndOldAbandonedDeliveryWithFiles()
  {
    await using var fixture = await AnalyticsPostgres.OpenAsync();
    if (fixture is null) return;
    using var temp = new TempDirectory();
    var roots = new FakeStorageRoots();
    roots.Roots[TestDetection.StorageA] = temp.FullPath;
    var now = DateTime.UtcNow;

    var relative = "crops/camera/2026/12/22/16/abandoned.jpg";
    var finalPath = Path.Combine(temp.FullPath, relative);
    Directory.CreateDirectory(Path.GetDirectoryName(finalPath)!);
    await File.WriteAllBytesAsync(finalPath, [1, 2, 3]);
    await File.WriteAllBytesAsync(finalPath + ".tmp", [4, 5]);

    await using (var db = await fixture.Factory.CreateDbContextAsync())
    {
      db.ObjectSessions.AddRange(
        new DbObjectSession
        {
          ObjectId = "obj-stale", EventId = "evt-stale",
          StartedAt = now.AddMinutes(-31), LastSeen = now.AddMinutes(-30),
        },
        new DbObjectSession
        {
          ObjectId = "obj-active", EventId = "evt-active",
          StartedAt = now.AddMinutes(-2), LastSeen = now.AddMinutes(-1),
        });
      db.DetectionDeliveries.AddRange(
        new DbDetectionDelivery
        {
          CameraId = TestDetection.CameraA, ServerId = TestDetection.ServerId, TrackId = 70,
          Kind = TestDetection.PersonKind,
          DetectedAt = DetectionDeliveryKey.CanonicalUtc(now.AddHours(-25)),
          CropState = DeliveryStates.Started,
          StorageId = TestDetection.StorageA,
          CropPath = relative,
          RetainState = DeliveryStates.Skipped,
        },
        new DbDetectionDelivery
        {
          CameraId = TestDetection.CameraA, ServerId = TestDetection.ServerId, TrackId = 71,
          Kind = TestDetection.PersonKind,
          DetectedAt = DetectionDeliveryKey.CanonicalUtc(now.AddHours(-1)),
          CropState = DeliveryStates.Pending,
          RetainState = DeliveryStates.Pending,
        });
      await db.SaveChangesAsync();
    }

    var cleanup = new AnalyticsOperationCleanup(
      fixture.Factory, Policy, roots, new CropFileCleanup(),
      new AnalyticsNode(TestDetection.ServerId),
      NullLogger<AnalyticsOperationCleanup>.Instance);
    await cleanup.SweepAsync(default);

    await using (var db = await fixture.Factory.CreateDbContextAsync())
    {
      Assert.False(await db.ObjectSessions.AnyAsync(s => s.ObjectId == "obj-stale"));
      Assert.True(await db.ObjectSessions.AnyAsync(s => s.ObjectId == "obj-active"));
      Assert.False(await db.DetectionDeliveries.AnyAsync(d => d.TrackId == 70));
      Assert.True(await db.DetectionDeliveries.AnyAsync(d => d.TrackId == 71));
    }
    Assert.False(File.Exists(finalPath));
    Assert.False(File.Exists(finalPath + ".tmp"));
  }
}
