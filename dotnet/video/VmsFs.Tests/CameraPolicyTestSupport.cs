using Dapr.Client;
using Grpc.Core;
using Microsoft.Extensions.Logging;
using Vms.Cfg;
using CfgCameraSetup = Vms.Cfg.CameraSetup;

namespace VmsFs.Tests;

internal sealed class FakeCfgClient : CfgService.CfgServiceClient
{
  public FakeCfgClient() : base(DaprClient.CreateInvocationInvoker("no-such-cfg")) { }

  public Func<GetDeviceRequest, GetDeviceResponse>? Handler { get; set; }
  public Func<GetDeviceRequest, Task<GetDeviceResponse>>? AsyncHandler { get; set; }
  public Exception? Failure { get; set; }
  public int Calls { get; private set; }

  public override AsyncUnaryCall<GetDeviceResponse> GetDeviceAsync(
    GetDeviceRequest request, CallOptions options)
  {
    Calls++;
    if (Failure is not null)
      throw Failure;

    var answer = AsyncHandler is not null
      ? AsyncHandler(request)
      : Task.FromResult(Handler?.Invoke(request) ?? new GetDeviceResponse { Found = false });
    return new AsyncUnaryCall<GetDeviceResponse>(
      answer, Task.FromResult(new Metadata()),
      () => Status.DefaultSuccess, () => [], () => { });
  }
}

internal sealed class RecordingLogger<T> : ILogger<T>
{
  public List<(LogLevel Level, string Message)> Entries { get; } = [];

  public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

  public bool IsEnabled(LogLevel logLevel) => true;

  public void Log<TState>(
    LogLevel logLevel, EventId eventId, TState state, Exception? exception,
    Func<TState, Exception?, string> formatter) =>
    Entries.Add((logLevel, formatter(state, exception)));
}

internal static class TestCameras
{
  public static GetDeviceResponse FoundCamera(params CameraStream[] streams) => new()
  {
    Found = true,
    Device = new Device
    {
      Summary = new DeviceSummary { Enabled = true },
      Camera = new CfgCameraSetup { Streams = { streams } },
    },
  };

  public static CameraStream Stream(
    string streamName, RecordingMode mode, int preRecordSeconds, int postRecordSeconds) =>
    new()
    {
      StreamName = streamName,
      RecordingProfile = new RecordingProfile
      {
        Mode = mode,
        PreRecordSeconds = (uint)preRecordSeconds,
        PostRecordSeconds = (uint)postRecordSeconds,
      },
      EffectiveRecordingMode = mode,
      EffectiveSegmentSeconds = mode switch
      {
        RecordingMode.RecordingContinuous => 60u,
        RecordingMode.RecordingPrealarm => 5u,
        _ => 0u,
      },
    };
}

/// <summary>
/// ClipCleaner backend backed by the real camera config cache and PostgreSQL retention window, with
/// a fixed candidate list and no filesystem work.
/// </summary>
internal sealed class CacheBackedCleanerBackend(
  CameraConfigCache cache,
  ClipCleanupCandidate candidate,
  Func<string, CancellationToken, Task<bool>> hasActiveRetentionWindow) : IClipCleanerBackend
{
  public List<Guid> RemovedClipUids { get; } = [];

  public Task<IReadOnlyList<ClipCleanupCandidate>> GetCandidatesAsync(
    int minOlderThanSeconds, ClipCleanupCursor? after, int batchSize, CancellationToken ct) =>
    Task.FromResult<IReadOnlyList<ClipCleanupCandidate>>(after is null ? [candidate] : []);

  public Task<CameraConfig?> GetCameraConfigAsync(string cameraId, string streamName, CancellationToken ct) =>
    cache.GetAsync(cameraId, ct, streamName);

  public Task<IAsyncDisposable?> TryLockCameraAsync(string cameraId, CancellationToken ct) =>
    Task.FromResult<IAsyncDisposable?>(new NoopLock());

  public Task<bool> HasActiveRetentionWindowAsync(string cameraId, CancellationToken ct) =>
    hasActiveRetentionWindow(cameraId, ct);

  public Task<bool> IsClipUnretainedAsync(Guid clipUid, CancellationToken ct) => Task.FromResult(true);

  public string? GetStorageRootPath(string storageId) => "/archive";

  public Task<bool> TryRemoveAsync(ClipCleanupCandidate clip, string basePath, CancellationToken ct)
  {
    RemovedClipUids.Add(clip.ClipUid);
    return Task.FromResult(true);
  }

  private sealed class NoopLock : IAsyncDisposable
  {
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
  }
}
