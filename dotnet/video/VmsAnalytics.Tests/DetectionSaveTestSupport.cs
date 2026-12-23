using Analytics;
using Google.Protobuf;
using Google.Protobuf.WellKnownTypes;
using Microsoft.Extensions.Logging;

namespace VmsAnalytics.Tests;

internal static class TestDetection
{
  public static readonly DateTime Start = new(2026, 12, 23, 12, 0, 0, DateTimeKind.Utc);
  public const string CameraA = "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa";
  public const string CameraB = "bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb";
  public const string StorageA = "11111111-1111-1111-1111-111111111111";
  public const string PersonKind = "person";
  public const string FaceKind = "face";
  public const string Model = "reid";
  public const string ServerId = "vms";

  public static DetectionEvent Event(
    string cameraId = CameraA,
    long trackId = 7,
    DateTime? detectedAt = null,
    byte[]? cropJpeg = null,
    float[]? embedding = null,
    DetectionKind kind = DetectionKind.Person,
    long embeddingSlot = 0,
    ulong watchGeneration = 0,
    bool embeddingIsFresh = false,
    string? model = null,
    bool eventCandidate = false)
  {
    var at = detectedAt ?? Start;
    var evt = new DetectionEvent
    {
      WatchId = cameraId,
      TrackId = trackId,
      Kind = kind,
      Confidence = 0.9f,
      DetectedAt = Timestamp.FromDateTime(at),
      EmbeddingModel = model ?? Model,
      EmbeddingSlot = embeddingSlot,
      WatchGeneration = watchGeneration,
      EmbeddingIsFresh = embeddingIsFresh,
      EventCandidate = eventCandidate,
    };
    evt.Embedding.AddRange(embedding ?? [1f, 0f]);
    if (cropJpeg is not null)
      evt.CropJpeg = ByteString.CopyFrom(cropJpeg);
    return evt;
  }

  // Direct DetectionSaveService callers pass the effective embedding explicitly; tests that do
  // not exercise admission derive it from the event's own vector.
  public static EffectiveEmbedding Effective(DetectionEvent evt) =>
    EmbeddingCodec.TryNormalize(evt.Embedding, out var vector)
      ? new EffectiveEmbedding(vector, EmbeddingCodec.ModelOrEmpty(evt.EmbeddingModel), evt.EmbeddingIsFresh)
      : EffectiveEmbedding.Empty;
}

internal sealed class RecordingLogger<T> : ILogger<T>
{
  public List<(LogLevel Level, string Message)> Entries { get; } = [];

  public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

  public bool IsEnabled(LogLevel logLevel) => true;

  public void Log<TState>(
    LogLevel logLevel, EventId eventId, TState state, Exception? exception,
    Func<TState, Exception?, string> formatter)
  {
    Entries.Add((logLevel, formatter(state, exception)));
  }
}

internal sealed class FakeObjectIdentityResolver : IObjectIdentityResolver
{
  public int ResolveCalls { get; private set; }
  public string ObjectId { get; set; } = "obj-test";
  public Exception? ThrowOnResolve { get; set; }

  public Task<string> ResolveAsync(
    DetectionKind kind, IReadOnlyList<float> embedding, string? embeddingModel,
    bool embeddingIsFresh, string cameraId, long trackId, DateTime detectedAtUtc,
    string? recognizedText, CancellationToken ct = default)
  {
    ResolveCalls++;
    if (ThrowOnResolve is not null)
      throw ThrowOnResolve;
    return Task.FromResult(ObjectId);
  }

  public string? Peek(string cameraId, long trackId) => null;

  public Task<string> MergeAsync(
    string leftObjectId, string rightObjectId, CancellationToken ct = default) =>
    Task.FromResult(ObjectId);
}

internal sealed class FakeObjectSessionStore : IObjectSessionStore
{
  public int Calls { get; private set; }
  public string EventId { get; set; } = "evt-test";
  public Exception? ThrowOnSelect { get; set; }
  public List<(string ObjectId, DateTime DetectedAt)> Requests { get; } = [];
  public SessionDecision? Decision { get; set; }

  public Task<SessionDecision> SelectEventIdAsync(
    string objectId, DateTime detectedAtUtc, CancellationToken ct = default)
  {
    Calls++;
    Requests.Add((objectId, detectedAtUtc));
    if (ThrowOnSelect is not null)
      throw ThrowOnSelect;
    return Task.FromResult(
      Decision ?? new SessionDecision(
        EventId, new ObjectSessionRow(EventId, detectedAtUtc, detectedAtUtc)));
  }
}

internal sealed class FakeDeliveryStore : IDetectionDeliveryStore
{
  private sealed class Row
  {
    public DetectionDeliveryKey Key = null!;
    public string ServerId = string.Empty;
    public string? ObjectId;
    public string? EventId;
    public string CropState = DeliveryStates.Pending;
    public string? StorageId;
    public string? CropPath;
    public string RetainState = DeliveryStates.Pending;
    public Guid? EventUuid;
    public long? DetectionId;
    public Guid? DetectionUid;
  }

  private sealed class Lease(SemaphoreSlim gate) : IAsyncDisposable
  {
    public ValueTask DisposeAsync()
    {
      gate.Release();
      return ValueTask.CompletedTask;
    }
  }

  private readonly object _lock = new();
  private readonly Dictionary<DetectionDeliveryKey, Row> _rows = new();
  private readonly Dictionary<DetectionDeliveryKey, SemaphoreSlim> _locks = new();

  public List<DetectionDraft> CompletedDrafts { get; } = [];
  public int AcquireCalls { get; private set; }
  public int CompleteDetectionCalls { get; private set; }
  public int BeginRetainCalls { get; private set; }
  public int CompleteRetainCalls { get; private set; }
  public int BeginCropCalls { get; private set; }
  public Exception? FailNextCompleteDetection { get; set; }
  public Exception? FailNextCompleteCrop { get; set; }
  public Exception? FailNextCompleteRetain { get; set; }
  public Func<Task>? OnAcquired { get; set; }
  public List<DetectionDeliveryKey> AcquiredKeys { get; } = [];

  public async Task<IAsyncDisposable> AcquireAsync(
    DetectionDeliveryKey key, CancellationToken ct)
  {
    SemaphoreSlim gate;
    lock (_lock)
    {
      AcquireCalls++;
      AcquiredKeys.Add(key);
      if (!_locks.TryGetValue(key, out gate!))
      {
        gate = new SemaphoreSlim(1, 1);
        _locks[key] = gate;
      }
    }
    await gate.WaitAsync(ct);
    if (OnAcquired is not null)
      await OnAcquired();
    return new Lease(gate);
  }

  public Task<DeliveryRecord> InitializeAsync(
    DetectionDeliveryKey key, bool retain, string serverId, CancellationToken ct)
  {
    lock (_lock)
    {
      if (!_rows.TryGetValue(key, out var row))
      {
        row = new Row
        {
          Key = key,
          ServerId = serverId,
          RetainState = retain ? DeliveryStates.Pending : DeliveryStates.Skipped,
        };
        _rows[key] = row;
      }
      return Task.FromResult(ToRecord(row));
    }
  }

  public Task SetObjectIdAsync(DetectionDeliveryKey key, string objectId, CancellationToken ct)
  {
    lock (_lock)
      RowOf(key).ObjectId = objectId;
    return Task.CompletedTask;
  }

  public Task SetEventIdAsync(DetectionDeliveryKey key, string eventId, CancellationToken ct)
  {
    lock (_lock)
      RowOf(key).EventId = eventId;
    return Task.CompletedTask;
  }

  public Task BeginCropAsync(
    DetectionDeliveryKey key, string storageId, string cropPath, CancellationToken ct)
  {
    BeginCropCalls++;
    lock (_lock)
    {
      var row = RowOf(key);
      row.CropState = DeliveryStates.Started;
      row.StorageId = storageId;
      row.CropPath = cropPath;
    }
    return Task.CompletedTask;
  }

  public Task CompleteCropAsync(
    DetectionDeliveryKey key, string? storageId, string? cropPath, CancellationToken ct)
  {
    if (FailNextCompleteCrop is { } error)
    {
      FailNextCompleteCrop = null;
      throw error;
    }
    lock (_lock)
    {
      var row = RowOf(key);
      row.CropState = DeliveryStates.Done;
      row.StorageId = storageId;
      row.CropPath = cropPath;
    }
    return Task.CompletedTask;
  }

  public Task BeginRetainAsync(DetectionDeliveryKey key, CancellationToken ct)
  {
    BeginRetainCalls++;
    lock (_lock)
    {
      var row = RowOf(key);
      if (row.RetainState == DeliveryStates.Pending)
        row.RetainState = DeliveryStates.Started;
    }
    return Task.CompletedTask;
  }

  public Task CompleteRetainAsync(
    DetectionDeliveryKey key, Guid? eventUuid, bool succeeded, CancellationToken ct)
  {
    CompleteRetainCalls++;
    if (FailNextCompleteRetain is { } error)
    {
      FailNextCompleteRetain = null;
      throw error;
    }
    lock (_lock)
    {
      var row = RowOf(key);
      row.RetainState = succeeded ? DeliveryStates.Done : DeliveryStates.Failed;
      row.EventUuid = succeeded ? eventUuid : null;
    }
    return Task.CompletedTask;
  }

  public Task<Guid> CompleteDetectionAsync(
    DetectionDeliveryKey key, DetectionDraft draft, CancellationToken ct)
  {
    CompleteDetectionCalls++;
    if (FailNextCompleteDetection is { } error)
    {
      FailNextCompleteDetection = null;
      throw error;
    }
    lock (_lock)
    {
      var row = RowOf(key);
      if (row.DetectionId is not null && row.DetectionUid is { } existing)
        return Task.FromResult(existing);
      CompletedDrafts.Add(draft);
      row.DetectionId = CompletedDrafts.Count;
      row.DetectionUid = draft.Uid;
      return Task.FromResult(draft.Uid);
    }
  }

  public DeliveryRecord Record(DetectionDeliveryKey key)
  {
    lock (_lock)
      return ToRecord(RowOf(key));
  }

  private Row RowOf(DetectionDeliveryKey key) =>
    _rows.TryGetValue(key, out var row)
      ? row
      : throw new InvalidOperationException($"No delivery row for {key.Canonical}");

  private static DeliveryRecord ToRecord(Row row) =>
    new(row.Key, row.ServerId, row.ObjectId, row.EventId, row.CropState, row.StorageId,
      row.CropPath, row.RetainState, row.EventUuid, row.DetectionId, row.DetectionUid);
}

internal sealed class FakeCropWriter : IDetectionCropWriter
{
  public CropWriteTarget? PlanResult { get; set; } =
    new(TestDetection.StorageA, "crops/test.jpg");
  public bool WriteResult { get; set; } = true;
  public Exception? PlanError { get; set; }
  public Func<string, string, byte[], Task<bool>>? OnWrite { get; set; }
  public int PlanCalls { get; private set; }
  public List<(string StorageId, string RelativePath, byte[] Bytes)> Writes { get; } = [];

  public Task<CropWriteTarget?> PlanAsync(
    string cameraId, DetectionDeliveryKey key, CancellationToken ct)
  {
    PlanCalls++;
    if (PlanError is not null)
      throw PlanError;
    return Task.FromResult(PlanResult);
  }

  public async Task<bool> WriteAsync(
    string storageId, string relativePath, byte[] jpeg, CancellationToken ct)
  {
    if (OnWrite is not null)
      return await OnWrite(storageId, relativePath, jpeg);
    Writes.Add((storageId, relativePath, jpeg));
    return WriteResult;
  }
}

internal sealed class FakeRetainSender : IRetainEventSender
{
  private readonly Dictionary<string, Guid> _byDeliveryKey = new(StringComparer.Ordinal);
  public List<RetainEventCall> Calls { get; } = [];
  public Func<RetainEventCall, Task<RetainEventOutcome>>? OnSend { get; set; }
  public bool Succeed { get; set; } = true;

  public async Task<RetainEventOutcome> SendAsync(RetainEventCall call, CancellationToken ct)
  {
    Calls.Add(call);
    if (OnSend is not null)
      return await OnSend(call);
    if (!Succeed)
      return new RetainEventOutcome(false, null);
    if (!_byDeliveryKey.TryGetValue(call.DeliveryKey, out var uuid))
    {
      uuid = Guid.NewGuid();
      _byDeliveryKey[call.DeliveryKey] = uuid;
    }
    return new RetainEventOutcome(true, uuid);
  }
}

internal sealed class FakeCameraStorageLookup : ICameraStorageLookup
{
  public Dictionary<string, string?> Roots { get; } = new(StringComparer.Ordinal);
  public Dictionary<string, string?> Primaries { get; } = new(StringComparer.Ordinal);

  public Task<CameraStorage?> GetPrimaryAsync(string cameraId, CancellationToken ct) =>
    Task.FromResult(
      Primaries.TryGetValue(cameraId, out var storageId) && storageId is not null
        && Roots.TryGetValue(storageId, out var root) && root is not null
        ? new CameraStorage(storageId, root)
        : null);

  public Task<string?> GetRootPathAsync(string storageId, CancellationToken ct) =>
    Task.FromResult(Roots.TryGetValue(storageId, out var root) ? root : null);
}
