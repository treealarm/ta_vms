using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Grpc.Core;
using Microsoft.Extensions.Logging.Abstractions;
using Vms.Analytics;
using Vms.Cfg;
using Vms.PtzTracking;

namespace VmsPtzTrackingSingleton.Tests;

public sealed class AnalyticsStreamingTests
{
  private const string AnalyticsA = "vmsanalytics-a";
  private const string AnalyticsB = "vmsanalytics-b";

  private static AnalyticsActivityEntry Entry(string cameraId, long trackId) => new()
  {
    CameraId = cameraId,
    TrackId = trackId,
    Kind = DetectionKind.Person,
    Confidence = 0.9f,
    Bbox = new BoundingBox { X = 1, Y = 2, Width = 3, Height = 4 },
    Source = "cv",
  };

  private static DetectionStreamClient Client(FakeInstances instances) =>
    new(instances, NullLogger<DetectionStreamClient>.Instance)
    {
      SupervisorInterval = TimeSpan.FromMilliseconds(20),
      RetryDelay = TimeSpan.FromMilliseconds(20),
    };

  [Fact]
  public async Task DetectionsFromTwoInstancesAreDispatchedSequentially()
  {
    var instances = new FakeInstances(AnalyticsA, AnalyticsB);
    instances.Clients[AnalyticsA] = new FakeStreamClient(_ => StreamCall(WaitThen("cam-a", 1)));
    instances.Clients[AnalyticsB] = new FakeStreamClient(_ => StreamCall(WaitThen("cam-b", 2)));
    var received = new ConcurrentBag<string>();
    var both = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var inDispatch = 0;
    var maxConcurrent = 0;

    using var cts = new CancellationTokenSource();
    var consume = Client(instances).ConsumeAsync((camera, _) =>
    {
      var now = Interlocked.Increment(ref inDispatch);
      maxConcurrent = Math.Max(maxConcurrent, now);
      received.Add(camera);
      if (received.Count == 2)
        both.TrySetResult();
      Interlocked.Decrement(ref inDispatch);
    }, cts.Token);

    await both.Task.WaitAsync(TimeSpan.FromSeconds(3));
    cts.Cancel();
    await consume;

    Assert.Equal(["cam-a", "cam-b"], received.Order(StringComparer.Ordinal));
    Assert.Equal(1, maxConcurrent);
  }

  [Fact]
  public async Task OneInstancesFailureReconnectsOnlyItsPump()
  {
    var instances = new FakeInstances(AnalyticsA, AnalyticsB);
    var aOpens = 0;
    instances.Clients[AnalyticsA] = new FakeStreamClient(_ =>
      Interlocked.Increment(ref aOpens) == 1
        ? StreamCall(FailAfter("cam-a1", 1))
        : StreamCall(WaitThen("cam-a2", 2)));
    instances.Clients[AnalyticsB] = new FakeStreamClient(_ => StreamCall(WaitThen("cam-b", 3)));
    var received = new ConcurrentBag<string>();
    var all = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

    using var cts = new CancellationTokenSource();
    var consume = Client(instances).ConsumeAsync((camera, _) =>
    {
      received.Add(camera);
      if (received.Count == 3)
        all.TrySetResult();
    }, cts.Token);

    await all.Task.WaitAsync(TimeSpan.FromSeconds(3));
    cts.Cancel();
    await consume;

    Assert.Equal(["cam-a1", "cam-a2", "cam-b"], received.Order(StringComparer.Ordinal));
    Assert.True(aOpens >= 2);
  }

  [Fact]
  public async Task NewInstanceIsPickedUpByTheSupervisor()
  {
    var instances = new FakeInstances(AnalyticsA);
    var a = new FakeStreamClient(_ => StreamCall(WaitThen("cam-a", 1)));
    instances.Clients[AnalyticsA] = a;
    var received = new ConcurrentBag<string>();
    var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var second = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

    using var cts = new CancellationTokenSource();
    var consume = Client(instances).ConsumeAsync((camera, _) =>
    {
      received.Add(camera);
      if (camera == "cam-a") first.TrySetResult();
      if (camera == "cam-b") second.TrySetResult();
    }, cts.Token);

    await first.Task.WaitAsync(TimeSpan.FromSeconds(3));
    instances.Ids.Add(AnalyticsB);
    instances.Clients[AnalyticsB] = new FakeStreamClient(_ => StreamCall(WaitThen("cam-b", 2)));
    await second.Task.WaitAsync(TimeSpan.FromSeconds(3));
    cts.Cancel();
    await consume;

    Assert.Equal(1, a.Opens);
    Assert.Contains("cam-b", received);
  }

  [Fact]
  public async Task RegistryReadsNodeAnalyticsIdsAndKeepsPreviousOnFailure()
  {
    var responses = new Queue<ListMediaServersResponse>(new[]
    {
      new ListMediaServersResponse
      {
        Servers =
        {
          new MediaServerNode { ServerId = "vms", AnalyticsId = "vmsanalytics" },
          new MediaServerNode { ServerId = "vms-hall", AnalyticsId = "vmsanalytics-hall" },
          new MediaServerNode { ServerId = "vms-old", AnalyticsId = "" },
        },
      },
    });
    var calls = 0;
    var fail = false;
    var registry = new AnalyticsInstanceRegistry(
      _ =>
      {
        Interlocked.Increment(ref calls);
        if (fail)
          return Task.FromException<ListMediaServersResponse>(
            new RpcException(new Status(StatusCode.Unavailable, "vmscfg down")));
        return Task.FromResult(responses.Count > 0
          ? responses.Dequeue()
          : new ListMediaServersResponse());
      },
      NullLogger<AnalyticsInstanceRegistry>.Instance,
      null);

    await registry.RefreshAsync(default);
    Assert.Equal(["vmsanalytics", "vmsanalytics-hall"], registry.Ids);

    responses.Enqueue(new ListMediaServersResponse
    {
      Servers = { new MediaServerNode { ServerId = "vms", AnalyticsId = "vmsanalytics-renamed" } },
    });
    fail = true;
    registry.RequestRefresh();
    await registry.RefreshAsync(default);
    Assert.Equal(["vmsanalytics", "vmsanalytics-hall"], registry.Ids);

    fail = false;
    registry.RequestRefresh();
    await registry.RefreshAsync(default);
    Assert.Equal(["vmsanalytics-renamed"], registry.Ids);
  }

  [Fact]
  public async Task SiteProfileNeverDiscoversOrAddressesNodeAnalytics()
  {
    var calls = 0;
    var registry = new AnalyticsInstanceRegistry(
      _ =>
      {
        Interlocked.Increment(ref calls);
        return Task.FromResult(new ListMediaServersResponse
        {
          Servers = { new MediaServerNode { ServerId = "test-node", AnalyticsId = AnalyticsA } },
        });
      },
      NullLogger<AnalyticsInstanceRegistry>.Instance,
      _ => throw new InvalidOperationException("node analytics must not be created"),
      VmsLog.AnalyticsAvailability.UnavailableSite);

    await registry.RefreshAsync(default);
    registry.RequestRefresh();
    await registry.RefreshAsync(default);

    Assert.Equal(0, calls);
    Assert.Empty(registry.Ids);
    Assert.Equal(VmsLog.AnalyticsAvailability.SiteUnavailableReason, registry.UnavailableReason);
    Assert.Throws<InvalidOperationException>(() => registry.ClientFor(AnalyticsA));
  }

  [Fact]
  public async Task DisabledSiteRejectsTargetsAndReportsNoTrackingStates()
  {
    var service = new VmsPtzTrackingSingleton.Grpc.PtzTrackingServiceImpl(
      null!, VmsLog.AnalyticsAvailability.UnavailableSite);

    var target = await service.SetTarget(new SetTargetRequest { CameraId = "cam-a" }, null!);
    Assert.False(target.Success);
    Assert.Equal(VmsLog.AnalyticsAvailability.SiteUnavailableReason, target.Error);

    var states = await service.ListTrackingStates(new ListTrackingStatesRequest(), null!);
    Assert.Empty(states.States);
  }

  [Fact]
  public async Task ReconcilerSkipsPoliciesWhenAnalyticsIsDisabled()
  {
    using var reconciler = new TrackingReconciler(
      null!, null!, NullLogger<TrackingReconciler>.Instance, VmsLog.AnalyticsAvailability.UnavailableSite);

    Assert.True(await reconciler.ReconcileOnceAsync(default));
  }

  private static async IAsyncEnumerable<AnalyticsActivityEntry> WaitThen(
    string cameraId, long trackId, [EnumeratorCancellation] CancellationToken ct = default)
  {
    yield return Entry(cameraId, trackId);
    await Task.Delay(Timeout.Infinite, ct);
  }

  private static async IAsyncEnumerable<AnalyticsActivityEntry> FailAfter(
    string cameraId, long trackId, [EnumeratorCancellation] CancellationToken ct = default)
  {
    yield return Entry(cameraId, trackId);
    throw new RpcException(new Status(StatusCode.Unavailable, "restarting"));
  }

  private static AsyncServerStreamingCall<AnalyticsActivityEntry> StreamCall(
    IAsyncEnumerable<AnalyticsActivityEntry> items) =>
    new(new Reader(items),
      Task.FromResult(new Metadata()),
      () => Status.DefaultSuccess,
      () => [],
      () => { });

  private sealed class Reader(IAsyncEnumerable<AnalyticsActivityEntry> items)
    : IAsyncStreamReader<AnalyticsActivityEntry>
  {
    private IAsyncEnumerator<AnalyticsActivityEntry>? _enumerator;
    public AnalyticsActivityEntry Current => _enumerator!.Current;

    public async Task<bool> MoveNext(CancellationToken cancellationToken)
    {
      _enumerator ??= items.GetAsyncEnumerator(cancellationToken);
      return await _enumerator.MoveNextAsync();
    }
  }

  private sealed class FakeStreamClient(
    Func<CallOptions, AsyncServerStreamingCall<AnalyticsActivityEntry>> open)
    : VmsAnalyticsService.VmsAnalyticsServiceClient
  {
    private int _opens;
    public int Opens => Volatile.Read(ref _opens);

    public override AsyncServerStreamingCall<AnalyticsActivityEntry> StreamCameraDetections(
      StreamCameraDetectionsRequest request, CallOptions options)
    {
      Interlocked.Increment(ref _opens);
      return open(options);
    }
  }

  private sealed class FakeInstances(params string[] ids) : IAnalyticsInstances
  {
    public string? UnavailableReason => null;
    public List<string> Ids { get; } = [.. ids];
    public Dictionary<string, VmsAnalyticsService.VmsAnalyticsServiceClient> Clients { get; } =
      new(StringComparer.OrdinalIgnoreCase);

    public Task RefreshAsync(CancellationToken ct) => Task.CompletedTask;

    IReadOnlyList<string> IAnalyticsInstances.Ids => Ids;

    public VmsAnalyticsService.VmsAnalyticsServiceClient ClientFor(string analyticsId) =>
      Clients[analyticsId];
  }
}
