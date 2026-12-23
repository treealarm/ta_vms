namespace VmsAnalytics.Tests;

public sealed class DetectionSaveServiceTests
{
  private static readonly byte[] Jpeg = [1, 2, 3];
  private const uint TimeoutSeconds = 30;

  private sealed class Harness
  {
    public FakeDeliveryStore Deliveries { get; } = new();
    public FakeObjectIdentityResolver Resolver { get; } = new();
    public FakeObjectSessionStore Sessions { get; } = new();
    public FakeCropWriter Crop { get; } = new();
    public FakeRetainSender Retain { get; } = new();
    public RecordingLogger<DetectionSaveService> Logger { get; } = new();
    public DetectionSaveService Service { get; }
    public string OwnServerId { get; }

    public Harness(string serverId = "vms")
    {
      OwnServerId = serverId;
      Service = BuildService(serverId, Deliveries, Resolver, Sessions, Crop, Retain);
    }

    public static DetectionSaveService BuildService(
      string serverId,
      FakeDeliveryStore deliveries,
      FakeObjectIdentityResolver resolver,
      FakeObjectSessionStore sessionStore,
      FakeCropWriter crop,
      FakeRetainSender retain)
    {
      var policy = new ObjectSessionPolicy(TimeSpan.FromSeconds(300));
      var sessions = new ObjectSessionService(
        sessionStore, policy, new RecordingLogger<ObjectSessionService>(),
        () => TestDetection.Start);
      return new DetectionSaveService(
        deliveries, resolver, sessions, crop, retain, new AnalyticsNode(serverId),
        new RecordingLogger<DetectionSaveService>());
    }

    public Task<DetectionSaveResult> SaveAsync(
      Analytics.DetectionEvent? evt = null, bool retain = true,
      DateTime? detectedAt = null, CancellationToken ct = default)
    {
      var detection = evt ?? TestDetection.Event(cropJpeg: Jpeg, detectedAt: detectedAt ?? TestDetection.Start);
      return Service.SaveAsync(
        detection,
        TestDetection.Effective(detection),
        TestDetection.CameraA,
        TestDetection.PersonKind,
        detectedAt ?? TestDetection.Start,
        retain,
        storeEmbeddings: true,
        TimeoutSeconds,
        ct);
    }

    public DetectionDeliveryKey Key(DateTime? detectedAt = null) =>
      DetectionDeliveryKey.Create(
        TestDetection.CameraA, 7, TestDetection.PersonKind,
        detectedAt ?? TestDetection.Start);
  }

  [Fact]
  public async Task SavesAllStagesOnceAndDuplicateReturnsSameUidWithoutRepeatingWork()
  {
    var h = new Harness();
    var evt = TestDetection.Event(cropJpeg: Jpeg);

    var first = await h.SaveAsync(evt);
    var second = await h.SaveAsync(evt);

    Assert.Equal(DetectionSaveStatus.Saved, first.Status);
    Assert.Equal(DetectionSaveStatus.AlreadySaved, second.Status);
    Assert.Equal(first.DetectionUid, second.DetectionUid);
    Assert.Equal("evt-test", first.EventId);
    Assert.Equal("obj-test", first.ObjectId);
    Assert.NotNull(first.EventUuid);

    var record = h.Deliveries.Record(h.Key());
    Assert.Equal(DeliveryStates.Done, record.CropState);
    Assert.Equal(DeliveryStates.Done, record.RetainState);
    Assert.Equal(first.DetectionUid, record.DetectionUid);
    Assert.Equal(1, h.Resolver.ResolveCalls);
    Assert.Equal(1, h.Sessions.Calls);
    Assert.Equal(1, h.Crop.PlanCalls);
    Assert.Single(h.Crop.Writes);
    Assert.Single(h.Retain.Calls);
    Assert.Equal(h.Key().Canonical, h.Retain.Calls.Single().DeliveryKey);
    Assert.Equal(1, h.Deliveries.CompleteDetectionCalls);
    Assert.NotNull(h.Deliveries.CompletedDrafts.Single().NormalizedEmbedding);
    Assert.Equal(h.OwnServerId, record.ServerId);
    Assert.Equal(h.OwnServerId, h.Deliveries.CompletedDrafts.Single().ServerId);
  }

  [Fact]
  public async Task UnarmedCameraSkipsRetainButStillSaves()
  {
    var h = new Harness();

    var result = await h.SaveAsync(retain: false);

    Assert.Equal(DetectionSaveStatus.Saved, result.Status);
    Assert.Null(result.EventUuid);
    Assert.Empty(h.Retain.Calls);
    var record = h.Deliveries.Record(h.Key());
    Assert.Equal(DeliveryStates.Skipped, record.RetainState);
    Assert.Equal(DeliveryStates.Done, record.CropState);
  }

  [Fact]
  public async Task RetainFailureIsRecordedAndDuplicateDoesNotRetry()
  {
    var h = new Harness();
    h.Retain.Succeed = false;

    var first = await h.SaveAsync();
    var second = await h.SaveAsync();

    Assert.Equal(DetectionSaveStatus.Saved, first.Status);
    Assert.Null(first.EventUuid);
    Assert.Equal(DeliveryStates.Failed, h.Deliveries.Record(h.Key()).RetainState);
    Assert.Equal(DetectionSaveStatus.AlreadySaved, second.Status);
    Assert.Single(h.Retain.Calls);
  }

  [Fact]
  public async Task RetainStartedRetriesSameKeyAfterSenderCrash()
  {
    var h = new Harness();
    var firstAttempt = true;
    h.Retain.OnSend = call =>
    {
      if (firstAttempt)
      {
        firstAttempt = false;
        throw new OperationCanceledException();
      }
      return Task.FromResult(new RetainEventOutcome(true, Guid.NewGuid()));
    };

    await Assert.ThrowsAnyAsync<OperationCanceledException>(() => h.SaveAsync());
    Assert.Equal(DeliveryStates.Started, h.Deliveries.Record(h.Key()).RetainState);
    Assert.Equal(0, h.Deliveries.CompleteDetectionCalls);

    var retry = await h.SaveAsync();

    Assert.Equal(DetectionSaveStatus.Saved, retry.Status);
    Assert.NotNull(retry.EventUuid);
    Assert.Equal(2, h.Retain.Calls.Count);
    Assert.All(h.Retain.Calls, call => Assert.Equal(h.Key().Canonical, call.DeliveryKey));
    Assert.Equal(DeliveryStates.Done, h.Deliveries.Record(h.Key()).RetainState);
    Assert.Equal(1, h.Deliveries.CompleteDetectionCalls);
  }

  [Fact]
  public async Task LostRetainResultRetriesSameKeyAndKeepsTheOneEpisodeUuid()
  {
    var h = new Harness();
    h.Deliveries.FailNextCompleteRetain = new InvalidOperationException("journal write failed");

    await Assert.ThrowsAsync<InvalidOperationException>(() => h.SaveAsync());
    Assert.Equal(DeliveryStates.Started, h.Deliveries.Record(h.Key()).RetainState);
    Assert.Single(h.Retain.Calls);

    var retry = await h.SaveAsync();

    Assert.Equal(DetectionSaveStatus.Saved, retry.Status);
    Assert.Equal(2, h.Retain.Calls.Count);
    Assert.Equal(h.Retain.Calls[0].DeliveryKey, h.Retain.Calls[1].DeliveryKey);
    Assert.NotNull(retry.EventUuid);
    Assert.Equal(DeliveryStates.Done, h.Deliveries.Record(h.Key()).RetainState);
  }

  [Fact]
  public async Task FailureAfterCropStartedResumesSamePathWithoutReplanning()
  {
    var h = new Harness();
    h.Deliveries.FailNextCompleteCrop = new InvalidOperationException("journal write failed");

    await Assert.ThrowsAsync<InvalidOperationException>(() => h.SaveAsync());
    var record = h.Deliveries.Record(h.Key());
    Assert.Equal(DeliveryStates.Started, record.CropState);
    Assert.NotNull(record.StorageId);
    Assert.NotNull(record.CropPath);
    Assert.Equal(1, h.Crop.PlanCalls);
    Assert.Single(h.Crop.Writes);

    var retry = await h.SaveAsync();

    Assert.Equal(DetectionSaveStatus.Saved, retry.Status);
    Assert.Equal(1, h.Crop.PlanCalls);
    Assert.Equal(2, h.Crop.Writes.Count);
    Assert.Equal(h.Crop.Writes[0].StorageId, h.Crop.Writes[1].StorageId);
    Assert.Equal(h.Crop.Writes[0].RelativePath, h.Crop.Writes[1].RelativePath);
    Assert.Equal(DeliveryStates.Done, h.Deliveries.Record(h.Key()).CropState);
  }

  [Fact]
  public async Task FailureBeforeCropKeepsResolvedIdsAndRetryDoesNotReselect()
  {
    var h = new Harness();
    h.Crop.PlanError = new InvalidOperationException("storage lookup failed");

    await Assert.ThrowsAsync<InvalidOperationException>(() => h.SaveAsync());
    var record = h.Deliveries.Record(h.Key());
    Assert.Equal("obj-test", record.ObjectId);
    Assert.Equal("evt-test", record.EventId);
    Assert.Equal(DeliveryStates.Pending, record.CropState);

    h.Crop.PlanError = null;
    var retry = await h.SaveAsync();

    Assert.Equal(DetectionSaveStatus.Saved, retry.Status);
    Assert.Equal(1, h.Resolver.ResolveCalls);
    Assert.Equal(1, h.Sessions.Calls);
    Assert.Equal("obj-test", retry.ObjectId);
    Assert.Equal("evt-test", retry.EventId);
  }

  [Fact]
  public async Task FailureAtCompletionRetryReusesFinishedStages()
  {
    var h = new Harness();
    h.Deliveries.FailNextCompleteDetection = new InvalidOperationException("transaction failed");

    await Assert.ThrowsAsync<InvalidOperationException>(() => h.SaveAsync());
    var retry = await h.SaveAsync();

    Assert.Equal(DetectionSaveStatus.Saved, retry.Status);
    Assert.Equal(1, h.Resolver.ResolveCalls);
    Assert.Equal(1, h.Sessions.Calls);
    Assert.Equal(1, h.Crop.PlanCalls);
    Assert.Single(h.Crop.Writes);
    Assert.Single(h.Retain.Calls);
    Assert.Equal(2, h.Deliveries.CompleteDetectionCalls);
  }

  [Fact]
  public async Task CropWriteFailureSavesWithoutCrop()
  {
    var h = new Harness();
    h.Crop.WriteResult = false;

    var result = await h.SaveAsync();

    Assert.Equal(DetectionSaveStatus.Saved, result.Status);
    var record = h.Deliveries.Record(h.Key());
    Assert.Equal(DeliveryStates.Done, record.CropState);
    Assert.Null(record.StorageId);
    Assert.Null(record.CropPath);
    var draft = Assert.Single(h.Deliveries.CompletedDrafts);
    Assert.Null(draft.StorageId);
    Assert.Null(draft.CropPath);
  }

  [Fact]
  public async Task EmptyCropSkipsCropWriter()
  {
    var h = new Harness();

    var result = await h.SaveAsync(TestDetection.Event(cropJpeg: null));

    Assert.Equal(DetectionSaveStatus.Saved, result.Status);
    Assert.Equal(0, h.Crop.PlanCalls);
    Assert.Empty(h.Crop.Writes);
    Assert.Equal(DeliveryStates.Done, h.Deliveries.Record(h.Key()).CropState);
  }

  [Fact]
  public async Task RetryOfPendingCropOnAnotherNodeKeepsOwnerAndSkipsDiskWrite()
  {
    var deliveries = new FakeDeliveryStore();
    var resolver = new FakeObjectIdentityResolver();
    var sessions = new FakeObjectSessionStore();
    var cropA = new FakeCropWriter { PlanError = new InvalidOperationException("storage lookup failed") };
    var retain = new FakeRetainSender();
    var nodeA = Harness.BuildService("vms-a", deliveries, resolver, sessions, cropA, retain);

    var nodeAEvent = TestDetection.Event(cropJpeg: Jpeg);
    await Assert.ThrowsAsync<InvalidOperationException>(() => nodeA.SaveAsync(
      nodeAEvent, TestDetection.Effective(nodeAEvent), TestDetection.CameraA, TestDetection.PersonKind,
      TestDetection.Start, retain: true, true, TimeoutSeconds, default));
    var key = DetectionDeliveryKey.Create(
      TestDetection.CameraA, 7, TestDetection.PersonKind, TestDetection.Start);
    Assert.Equal(DeliveryStates.Pending, deliveries.Record(key).CropState);
    Assert.Equal("vms-a", deliveries.Record(key).ServerId);

    var cropB = new FakeCropWriter();
    var nodeB = Harness.BuildService("vms-b", deliveries, resolver, sessions, cropB, retain);
    var nodeBEvent = TestDetection.Event(cropJpeg: Jpeg);
    var result = await nodeB.SaveAsync(
      nodeBEvent, TestDetection.Effective(nodeBEvent), TestDetection.CameraA, TestDetection.PersonKind,
      TestDetection.Start, retain: true, true, TimeoutSeconds, default);

    Assert.Equal(DetectionSaveStatus.Saved, result.Status);
    Assert.Equal(0, cropB.PlanCalls);
    Assert.Empty(cropB.Writes);
    Assert.Equal(1, cropA.PlanCalls);
    var record = deliveries.Record(key);
    Assert.Equal("vms-a", record.ServerId);
    Assert.Equal(DeliveryStates.Done, record.CropState);
    Assert.Null(record.StorageId);
    Assert.Null(record.CropPath);
    var draft = Assert.Single(deliveries.CompletedDrafts);
    Assert.Equal("vms-a", draft.ServerId);
    Assert.Null(draft.CropPath);
  }

  [Fact]
  public async Task RetryOfStartedCropOnAnotherNodeKeepsFrozenPathWithoutWritingFile()
  {
    var deliveries = new FakeDeliveryStore();
    var resolver = new FakeObjectIdentityResolver();
    var sessions = new FakeObjectSessionStore();
    var cropA = new FakeCropWriter();
    var retain = new FakeRetainSender();
    deliveries.FailNextCompleteCrop = new InvalidOperationException("journal write failed");
    var nodeA = Harness.BuildService("vms-a", deliveries, resolver, sessions, cropA, retain);

    var nodeAEvent = TestDetection.Event(cropJpeg: Jpeg);
    await Assert.ThrowsAsync<InvalidOperationException>(() => nodeA.SaveAsync(
      nodeAEvent, TestDetection.Effective(nodeAEvent), TestDetection.CameraA, TestDetection.PersonKind,
      TestDetection.Start, retain: true, true, TimeoutSeconds, default));
    var key = DetectionDeliveryKey.Create(
      TestDetection.CameraA, 7, TestDetection.PersonKind, TestDetection.Start);
    var started = deliveries.Record(key);
    Assert.Equal(DeliveryStates.Started, started.CropState);
    Assert.NotNull(started.CropPath);

    var cropB = new FakeCropWriter();
    var nodeB = Harness.BuildService("vms-b", deliveries, resolver, sessions, cropB, retain);
    var nodeBEvent = TestDetection.Event(cropJpeg: Jpeg);
    var result = await nodeB.SaveAsync(
      nodeBEvent, TestDetection.Effective(nodeBEvent), TestDetection.CameraA, TestDetection.PersonKind,
      TestDetection.Start, retain: true, true, TimeoutSeconds, default);

    Assert.Equal(DetectionSaveStatus.Saved, result.Status);
    Assert.Empty(cropB.Writes);
    Assert.Single(cropA.Writes);
    var draft = Assert.Single(deliveries.CompletedDrafts);
    Assert.Equal("vms-a", draft.ServerId);
    Assert.Equal(started.StorageId, draft.StorageId);
    Assert.Equal(started.CropPath, draft.CropPath);
    Assert.Equal(DeliveryStates.Done, deliveries.Record(key).CropState);
  }

  [Fact]
  public async Task ConcurrentDuplicateWaitsForOwnerAndReturnsAlreadySaved()
  {
    var h = new Harness();
    var enteredWrite = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var releaseWrite = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    h.Crop.OnWrite = async (_, _, _) =>
    {
      enteredWrite.TrySetResult();
      await releaseWrite.Task;
      return true;
    };

    var first = h.SaveAsync();
    await enteredWrite.Task;
    var second = h.SaveAsync();

    await Task.Delay(150);
    Assert.False(second.IsCompleted);

    releaseWrite.TrySetResult();
    var results = await Task.WhenAll(first, second);

    Assert.Equal(DetectionSaveStatus.Saved, results[0].Status);
    Assert.Equal(DetectionSaveStatus.AlreadySaved, results[1].Status);
    Assert.Equal(results[0].DetectionUid, results[1].DetectionUid);
    Assert.Equal(1, h.Resolver.ResolveCalls);
    Assert.Equal(1, h.Sessions.Calls);
    Assert.Single(h.Retain.Calls);
    Assert.Equal(1, h.Deliveries.CompleteDetectionCalls);
  }
}
