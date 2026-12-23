using System.Runtime.CompilerServices;
using Analytics;
using Grpc.Core;
using Grpc.Core.Testing;
using Microsoft.Extensions.Logging.Abstractions;
using Vms.Cfg;
using CameraControlService = Vms.Control.CameraControlService;
using EnsureAnalyticsPushRequest = Vms.Control.EnsureAnalyticsPushRequest;
using AnalyticsPushKey = Vms.Control.AnalyticsPushKey;
using MediaOperationStatus = Vms.Control.OperationStatus;

namespace VmsAnalytics.Tests;

public sealed class WatchReconcilerTests
{
  private const string WorkerAppId = "analytics-worker";
  private const string CameraId = "camera-1";
  private const string ServerId = "server-1";
  private const string StreamName = "stream-1";
  private const string UpdatedStreamName = "stream-2";
  private const string ListenUrl = "rtsp://worker/push/camera-1";
  private const uint DebounceSeconds = 10;

  [Fact]
  public async Task FailedConfigRestartForgetsTheActiveWatchAndStopsTheOldPush()
  {
    var worker = new RecordingWorkerClient();
    var media = new RecordingMediaInvoker();
    var reconciler = CreateReconciler(worker, media);
    media.EnqueueEnsureSuccess();
    media.EnqueueEnsureFailure();
    media.EnqueueEnsureSuccess();

    await reconciler.ReconcileAsync(Watches(Watch(StreamName)), CancellationToken.None);
    await reconciler.ReconcileAsync(Watches(Watch(UpdatedStreamName)), CancellationToken.None);

    Assert.Equal(2, worker.StartCalls);
    Assert.NotEmpty(worker.StopCalls);
    Assert.All(worker.StopCalls, call =>
    {
      Assert.Equal(CameraId, call.WatchId);
      Assert.True(call.TokenCanBeCanceled);
      Assert.False(call.TokenWasCanceled);
    });
    Assert.Contains(
      media.StopRequests,
      key => key.CameraId == CameraId && key.StreamName == StreamName);

    // The stale active record must be gone: reverting to the old config has to start the watch
    // again instead of assuming it still runs on the worker.
    await reconciler.ReconcileAsync(Watches(Watch(StreamName)), CancellationToken.None);

    Assert.Equal(3, worker.StartCalls);
  }

  [Fact]
  public async Task CancelledConfigRestartDropsTheActiveRecordAndStopsTheOldPush()
  {
    var worker = new RecordingWorkerClient();
    var media = new RecordingMediaInvoker();
    var reconciler = CreateReconciler(worker, media);
    media.EnqueueEnsureSuccess();

    await reconciler.ReconcileAsync(Watches(Watch(StreamName)), CancellationToken.None);

    using var cts = new CancellationTokenSource();
    media.EnqueueEnsureHandler(_ =>
    {
      cts.Cancel();
      return Task.FromException<MediaOperationStatus>(
        new OperationCanceledException(cts.Token));
    });

    await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
      reconciler.ReconcileAsync(Watches(Watch(UpdatedStreamName)), cts.Token));

    Assert.NotEmpty(worker.StopCalls);
    Assert.All(worker.StopCalls, call =>
    {
      Assert.Equal(CameraId, call.WatchId);
      Assert.True(call.TokenCanBeCanceled);
      Assert.False(call.TokenWasCanceled);
    });
    Assert.Contains(
      media.StopRequests,
      key => key.CameraId == CameraId && key.StreamName == StreamName);

    media.EnqueueEnsureSuccess();
    await reconciler.ReconcileAsync(Watches(Watch(StreamName)), CancellationToken.None);

    Assert.Equal(3, worker.StartCalls);
  }

  [Fact]
  public async Task StartWatchExceptionStillStopsTheWatchOnTheWorker()
  {
    var worker = new RecordingWorkerClient
    {
      NextStart = _ => Task.FromException<string?>(
        new RpcException(new Status(StatusCode.Unavailable, "connection lost"))),
    };
    var media = new RecordingMediaInvoker();
    var reconciler = CreateReconciler(worker, media);

    await reconciler.ReconcileAsync(Watches(Watch(StreamName)), CancellationToken.None);

    var stop = Assert.Single(worker.StopCalls);
    Assert.Equal(CameraId, stop.WatchId);
    Assert.True(stop.TokenCanBeCanceled);
    Assert.False(stop.TokenWasCanceled);
    Assert.Empty(media.EnsureRequests);
  }

  [Fact]
  public async Task CancelledStartWatchStopsTheWatchBeforePropagatingCancellation()
  {
    using var cts = new CancellationTokenSource();
    var worker = new RecordingWorkerClient
    {
      NextStart = _ =>
      {
        cts.Cancel();
        return Task.FromException<string?>(new OperationCanceledException(cts.Token));
      },
    };
    var media = new RecordingMediaInvoker();
    var reconciler = CreateReconciler(worker, media);

    await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
      reconciler.ReconcileAsync(Watches(Watch(StreamName)), cts.Token));

    var stop = Assert.Single(worker.StopCalls);
    Assert.Equal(CameraId, stop.WatchId);
    Assert.True(stop.TokenCanBeCanceled);
    Assert.False(stop.TokenWasCanceled);
  }

  private static AnalyticsWatch Watch(string streamName) => new()
  {
    CameraId = CameraId,
    StreamName = streamName,
    Enabled = true,
    MinConfidence = 0.5f,
    SampleFps = 1,
  };

  private static IReadOnlyDictionary<string, AnalyticsWatch> Watches(AnalyticsWatch watch) =>
    new Dictionary<string, AnalyticsWatch> { [CameraId] = watch };

  private static WatchReconciler CreateReconciler(
    RecordingWorkerClient worker, RecordingMediaInvoker media)
  {
    var deviceResponse = new GetDeviceResponse
    {
      Found = true,
      Device = new Device
      {
        Summary = new DeviceSummary
        {
          Id = CameraId,
          ContainerId = ServerId,
        },
      },
    };
    var cfg = new CfgService.CfgServiceClient(new SingleDeviceCfgInvoker(deviceResponse));
    var registry = new AnalyticsWorkerRegistry(
      new Dictionary<string, IAnalyticsWorkerClient> { [WorkerAppId] = worker });
    return new WatchReconciler(
      registry,
      cfg,
      new StubMediaRegistry(cfg, media),
      new CameraProcessingGate(),
      new WatchGenerationTracker(() => 1),
      new AnalyticsDebounceSettings(DebounceSeconds),
      new AnalyticsNode(ServerId),
      NullLogger<WatchReconciler>.Instance);
  }

  private sealed record StopWatchCall(
    string WatchId, bool TokenCanBeCanceled, bool TokenWasCanceled);

  private sealed class RecordingWorkerClient : IAnalyticsWorkerClient
  {
    public int StartCalls { get; private set; }
    public Func<CancellationToken, Task<string?>> NextStart { get; set; } =
      _ => Task.FromResult<string?>(ListenUrl);
    public List<StopWatchCall> StopCalls { get; } = [];

    public Task<string?> StartWatchAsync(
      string watchId,
      string rtspUrl,
      string? credUser,
      string? credPass,
      IReadOnlyList<string> classes,
      float minConfidence,
      uint sampleFps,
      bool attachDebugCrops,
      bool listenForPush,
      ulong watchGeneration,
      uint eventIntervalSec,
      CancellationToken ct)
    {
      StartCalls++;
      return NextStart(ct);
    }

    public Task StopWatchAsync(string watchId, CancellationToken ct)
    {
      StopCalls.Add(new StopWatchCall(
        watchId, ct.CanBeCanceled, ct.IsCancellationRequested));
      return Task.CompletedTask;
    }

    public async IAsyncEnumerable<DetectionEvent> StreamDetectionsAsync(
      [EnumeratorCancellation] CancellationToken ct)
    {
      await Task.CompletedTask;
      yield break;
    }

    public Task<EmbedImageResponse> EmbedImageAsync(
      byte[] jpeg,
      DetectionKind kind,
      BoundingBox? bbox,
      bool detectFirst,
      CancellationToken ct) => throw new NotSupportedException();

    public Task<EstimateGlobalMotionResponse> EstimateGlobalMotionAsync(
      byte[] beforeJpeg, byte[] afterJpeg, CancellationToken ct) =>
      throw new NotSupportedException();
  }

  private sealed class StubMediaRegistry(
    CfgService.CfgServiceClient cfg, RecordingMediaInvoker media) : ServerPairRegistry(cfg)
  {
    public override CameraControlService.CameraControlServiceClient GetMediaClient(
      string? serverId) => new(media);
  }

  private sealed class RecordingMediaInvoker : CallInvoker
  {
    private readonly Queue<Func<CallOptions, Task<MediaOperationStatus>>> _ensureResults = new();

    public List<EnsureAnalyticsPushRequest> EnsureRequests { get; } = [];
    public List<AnalyticsPushKey> StopRequests { get; } = [];

    public void EnqueueEnsureSuccess() =>
      _ensureResults.Enqueue(_ =>
        Task.FromResult(new MediaOperationStatus { Success = true }));

    public void EnqueueEnsureFailure() =>
      _ensureResults.Enqueue(_ =>
        Task.FromResult(new MediaOperationStatus { Success = false, Message = "push failed" }));

    public void EnqueueEnsureHandler(
      Func<CallOptions, Task<MediaOperationStatus>> handler) =>
      _ensureResults.Enqueue(handler);

    public override AsyncUnaryCall<TResponse> AsyncUnaryCall<TRequest, TResponse>(
      Method<TRequest, TResponse> method, string? host, CallOptions options, TRequest request)
    {
      if (request is EnsureAnalyticsPushRequest ensure)
      {
        EnsureRequests.Add(ensure);
        var handler = _ensureResults.Dequeue();
        return Unary<TResponse>(handler(options));
      }

      if (request is AnalyticsPushKey stop)
      {
        StopRequests.Add(stop);
        return Unary<TResponse>(
          Task.FromResult(new MediaOperationStatus { Success = true }));
      }

      throw new NotSupportedException(method.Name);
    }

    private static AsyncUnaryCall<TResponse> Unary<TResponse>(
      Task<MediaOperationStatus> task) =>
      TestCalls.AsyncUnaryCall(
        AwaitAs<TResponse>(task),
        Task.FromResult(new Metadata()),
        () => Status.DefaultSuccess,
        () => new Metadata(),
        () => { });

    private static async Task<TResponse> AwaitAs<TResponse>(Task<MediaOperationStatus> task) =>
      (TResponse)(object)await task;

    public override TResponse BlockingUnaryCall<TRequest, TResponse>(
      Method<TRequest, TResponse> method, string? host, CallOptions options, TRequest request) =>
      throw new NotSupportedException(method.Name);

    public override AsyncServerStreamingCall<TResponse> AsyncServerStreamingCall<TRequest, TResponse>(
      Method<TRequest, TResponse> method, string? host, CallOptions options, TRequest request) =>
      throw new NotSupportedException(method.Name);

    public override AsyncClientStreamingCall<TRequest, TResponse> AsyncClientStreamingCall<TRequest, TResponse>(
      Method<TRequest, TResponse> method, string? host, CallOptions options) =>
      throw new NotSupportedException(method.Name);

    public override AsyncDuplexStreamingCall<TRequest, TResponse> AsyncDuplexStreamingCall<TRequest, TResponse>(
      Method<TRequest, TResponse> method, string? host, CallOptions options) =>
      throw new NotSupportedException(method.Name);
  }

  private sealed class SingleDeviceCfgInvoker(GetDeviceResponse response) : CallInvoker
  {
    public override AsyncUnaryCall<TResponse> AsyncUnaryCall<TRequest, TResponse>(
      Method<TRequest, TResponse> method, string? host, CallOptions options, TRequest request)
    {
      if (response is TResponse typed)
      {
        return TestCalls.AsyncUnaryCall(
          Task.FromResult(typed),
          Task.FromResult(new Metadata()),
          () => Status.DefaultSuccess,
          () => new Metadata(),
          () => { });
      }
      throw new NotSupportedException(method.Name);
    }

    public override TResponse BlockingUnaryCall<TRequest, TResponse>(
      Method<TRequest, TResponse> method, string? host, CallOptions options, TRequest request) =>
      throw new NotSupportedException(method.Name);

    public override AsyncServerStreamingCall<TResponse> AsyncServerStreamingCall<TRequest, TResponse>(
      Method<TRequest, TResponse> method, string? host, CallOptions options, TRequest request) =>
      throw new NotSupportedException(method.Name);

    public override AsyncClientStreamingCall<TRequest, TResponse> AsyncClientStreamingCall<TRequest, TResponse>(
      Method<TRequest, TResponse> method, string? host, CallOptions options) =>
      throw new NotSupportedException(method.Name);

    public override AsyncDuplexStreamingCall<TRequest, TResponse> AsyncDuplexStreamingCall<TRequest, TResponse>(
      Method<TRequest, TResponse> method, string? host, CallOptions options) =>
      throw new NotSupportedException(method.Name);
  }
}
