using System.Runtime.CompilerServices;
using Analytics;
using Grpc.Core;
using Grpc.Core.Testing;
using Microsoft.Extensions.Logging.Abstractions;
using Vms.Cfg;

namespace VmsAnalytics.Tests;

public sealed class AnalyticsWorkerRequestTests
{
  private const string workerAppId = "analytics-worker";
  private const uint debounceSeconds = 10;
  private const uint watchGeneration = 7;

  [Fact]
  public void StartWatchRequestCarriesTheDebounceWindowAsEventInterval()
  {
    var settings = new AnalyticsDebounceSettings(debounceSeconds);
    var request = AnalyticsWorkerClient.BuildStartWatchRequest(
      watchId: TestDetection.CameraA,
      rtspUrl: string.Empty,
      credUser: null,
      credPass: null,
      classes: [TestDetection.PersonKind],
      minConfidence: 0.5f,
      sampleFps: 1,
      attachDebugCrops: true,
      listenForPush: true,
      watchGeneration: watchGeneration,
      eventIntervalSec: settings.Seconds);

    Assert.Equal(settings.Seconds, request.EventIntervalSec);
    Assert.Equal(DetectionKind.Person, Assert.Single(request.Classes));
    Assert.True(request.AttachDebugCrops);
    Assert.True(request.ListenForPush);
    Assert.Equal(watchGeneration, request.WatchGeneration);
  }

  [Fact]
  public async Task ReconcilerPassesTheDebounceWindowOnEveryStartWatch()
  {
    var settings = new AnalyticsDebounceSettings(debounceSeconds);
    var worker = new RecordingWorkerClient();
    var registry = new AnalyticsWorkerRegistry(
      new Dictionary<string, IAnalyticsWorkerClient> { [workerAppId] = worker });
    var deviceResponse = new GetDeviceResponse
    {
      Found = true,
      Device = new Device
      {
        Summary = new DeviceSummary
        {
          Id = TestDetection.CameraA,
          ContainerId = TestDetection.ServerId,
        },
      },
    };
    var cfg = new CfgService.CfgServiceClient(new SingleDeviceCfgInvoker(deviceResponse));
    var reconciler = new WatchReconciler(
      registry,
      cfg,
      new ServerPairRegistry(cfg),
      new CameraProcessingGate(),
      new WatchGenerationTracker(() => watchGeneration),
      settings,
      new AnalyticsNode(TestDetection.ServerId),
      NullLogger<WatchReconciler>.Instance);
    var watches = new Dictionary<string, AnalyticsWatch>
    {
      [TestDetection.CameraA] = new AnalyticsWatch
      {
        CameraId = TestDetection.CameraA,
        StreamName = "stream-1",
        Enabled = true,
        MinConfidence = 0.5f,
        SampleFps = 1,
      },
    };

    await reconciler.ReconcileAsync(watches, CancellationToken.None);
    await reconciler.ReconcileAsync(watches, CancellationToken.None);

    Assert.Equal(
      [settings.Seconds, settings.Seconds],
      worker.EventIntervals);
  }

  private sealed class RecordingWorkerClient : IAnalyticsWorkerClient
  {
    public List<uint> EventIntervals { get; } = [];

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
      EventIntervals.Add(eventIntervalSec);
      return Task.FromResult<string?>(string.Empty);
    }

    public Task StopWatchAsync(string watchId, CancellationToken ct) => Task.CompletedTask;

    public async IAsyncEnumerable<DetectionEvent> StreamDetectionsAsync([EnumeratorCancellation] CancellationToken ct)
    {
      await Task.CompletedTask;
      yield break;
    }

    public Task<EmbedImageResponse> EmbedImageAsync(
      byte[] jpeg, DetectionKind kind, BoundingBox? bbox, bool detectFirst, CancellationToken ct) =>
      throw new NotSupportedException();

    public Task<EstimateGlobalMotionResponse> EstimateGlobalMotionAsync(
      byte[] beforeJpeg, byte[] afterJpeg, CancellationToken ct) =>
      throw new NotSupportedException();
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
