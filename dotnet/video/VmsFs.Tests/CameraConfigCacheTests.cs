using Grpc.Core;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Vms.Cfg;

namespace VmsFs.Tests;

public sealed class CameraConfigCacheTests
{
  private const string MainStream = "main";
  private const string SubStream = "sub";
  private const string UnknownStream = "unknown";
  private const int SingleCall = 1;

  [Fact]
  public async Task LiveConfigurationIsWrittenThroughForEveryStreamAndExactStreamGetsItsOwnPolicy()
  {
    const int mainPre = 10, mainPost = 20;
    const int subPre = 5, subPost = 7;
    var cameraId = Guid.NewGuid().ToString();
    var cfg = new FakeCfgClient
    {
      Handler = _ => TestCameras.FoundCamera(
        TestCameras.Stream(MainStream, RecordingMode.RecordingContinuous, mainPre, mainPost),
        TestCameras.Stream(SubStream, RecordingMode.RecordingPrealarm, subPre, subPost)),
    };
    var store = new MemorySnapshotStore();
    var cache = new CameraConfigCache(cfg, store, NullLogger<CameraConfigCache>.Instance);

    var main = await cache.GetAsync(cameraId, default, MainStream);
    var sub = await cache.GetAsync(cameraId, default, SubStream);

    Assert.Equal(new CameraConfig(RecordingMode.RecordingContinuous, mainPre, mainPost), main);
    Assert.Equal(new CameraConfig(RecordingMode.RecordingPrealarm, subPre, subPost), sub);
    Assert.Equal(SingleCall, store.SaveCalls);

    var saved = store.Snapshots[cameraId];
    Assert.Equal(CameraPolicyState.Active, saved.State);
    Assert.Equal(2, saved.Streams.Count);
    Assert.Equal(new CameraStreamPolicy(MainStream, mainPre, mainPost, RecordingMode.RecordingContinuous),
      saved.Streams.Single(s => s.StreamName == MainStream));
    Assert.Equal(new CameraStreamPolicy(SubStream, subPre, subPost, RecordingMode.RecordingPrealarm),
      saved.Streams.Single(s => s.StreamName == SubStream));
  }

  [Fact]
  public async Task UnknownNonEmptyStreamUsesTheWidestWindowAndWarnsOnce()
  {
    const int widePre = 40, widePost = 60;
    const int narrowPre = 5, narrowPost = 7;
    const int lookups = 3;
    var cameraId = Guid.NewGuid().ToString();
    var cfg = new FakeCfgClient
    {
      Handler = _ => TestCameras.FoundCamera(
        TestCameras.Stream(MainStream, RecordingMode.RecordingPrealarm, widePre, widePost),
        TestCameras.Stream(SubStream, RecordingMode.RecordingPrealarm, narrowPre, narrowPost)),
    };
    var logger = new RecordingLogger<CameraConfigCache>();
    var cache = new CameraConfigCache(cfg, new MemorySnapshotStore(), logger);

    CameraConfig? resolved = null;
    for (var i = 0; i < lookups; i++)
      resolved = await cache.GetAsync(cameraId, default, UnknownStream);

    Assert.Equal(new CameraConfig(RecordingMode.RecordingPrealarm, widePre, widePost), resolved);
    Assert.Single(logger.Entries, e => e.Level == LogLevel.Warning);
  }

  [Fact]
  public async Task EmptyStreamNameUsesTheWidestWindowWithoutWarning()
  {
    const int widePre = 40, widePost = 60;
    const int narrowPre = 5, narrowPost = 7;
    var cameraId = Guid.NewGuid().ToString();
    var cfg = new FakeCfgClient
    {
      Handler = _ => TestCameras.FoundCamera(
        TestCameras.Stream(MainStream, RecordingMode.RecordingPrealarm, widePre, widePost),
        TestCameras.Stream(SubStream, RecordingMode.RecordingPrealarm, narrowPre, narrowPost)),
    };
    var logger = new RecordingLogger<CameraConfigCache>();
    var cache = new CameraConfigCache(cfg, new MemorySnapshotStore(), logger);

    var resolved = await cache.GetAsync(cameraId, default, string.Empty);

    Assert.Equal(new CameraConfig(RecordingMode.RecordingPrealarm, widePre, widePost), resolved);
    Assert.DoesNotContain(logger.Entries, e => e.Level == LogLevel.Warning);
  }

  [Fact]
  public async Task AnyContinuousStreamMakesTheAllStreamsWindowContinuous()
  {
    const int widePre = 40, widePost = 60;
    var cameraId = Guid.NewGuid().ToString();
    var cfg = new FakeCfgClient
    {
      Handler = _ => TestCameras.FoundCamera(
        TestCameras.Stream(MainStream, RecordingMode.RecordingPrealarm, widePre, widePost),
        TestCameras.Stream(SubStream, RecordingMode.RecordingContinuous, 1, 2)),
    };
    var cache = new CameraConfigCache(cfg, new MemorySnapshotStore(), NullLogger<CameraConfigCache>.Instance);

    var resolved = await cache.GetAsync(cameraId, default, null);

    Assert.Equal(RecordingMode.RecordingContinuous, resolved?.RecordingMode);
  }

  [Fact]
  public async Task NotFoundMarksSnapshotRemovedAndServesItsLastPolicy()
  {
    const int pre = 15, post = 25;
    var cameraId = Guid.NewGuid().ToString();
    var cfg = new FakeCfgClient
    {
      Handler = _ => TestCameras.FoundCamera(
        TestCameras.Stream(MainStream, RecordingMode.RecordingContinuous, pre, post)),
    };
    var store = new MemorySnapshotStore();
    var cache = new CameraConfigCache(cfg, store, NullLogger<CameraConfigCache>.Instance);
    await cache.GetAsync(cameraId, default, MainStream);

    cache.Invalidate(cameraId);
    cfg.Handler = _ => new GetDeviceResponse { Found = false };

    var resolved = await cache.GetAsync(cameraId, default, MainStream);

    Assert.Equal(new CameraConfig(RecordingMode.RecordingContinuous, pre, post), resolved);
    Assert.Equal(SingleCall, store.MarkRemovedCalls);
    Assert.Equal(CameraPolicyState.Removed, store.Snapshots[cameraId].State);
    Assert.Equal(pre, store.Snapshots[cameraId].Streams.Single().PreRecordSeconds);
    Assert.Equal(post, store.Snapshots[cameraId].Streams.Single().PostRecordSeconds);
  }

  [Fact]
  public async Task UnavailableVmsCfgLeavesSnapshotUntouchedAndServesIt()
  {
    const int pre = 15, post = 25;
    var cameraId = Guid.NewGuid().ToString();
    var cfg = new FakeCfgClient
    {
      Handler = _ => TestCameras.FoundCamera(
        TestCameras.Stream(MainStream, RecordingMode.RecordingContinuous, pre, post)),
    };
    var store = new MemorySnapshotStore();
    var cache = new CameraConfigCache(cfg, store, NullLogger<CameraConfigCache>.Instance);
    await cache.GetAsync(cameraId, default, MainStream);

    cache.Invalidate(cameraId);
    cfg.Failure = new InvalidOperationException("vmscfg unavailable");

    var resolved = await cache.GetAsync(cameraId, default, MainStream);

    Assert.Equal(new CameraConfig(RecordingMode.RecordingContinuous, pre, post), resolved);
    Assert.Equal(0, store.MarkRemovedCalls);
    Assert.Equal(CameraPolicyState.Active, store.Snapshots[cameraId].State);
  }

  [Fact]
  public async Task NegativeCacheStopsRepeatedGrpcCallsUntilInvalidated()
  {
    const int pre = 15, post = 25;
    const int repeatedLookups = 3;
    var cameraId = Guid.NewGuid().ToString();
    var cfg = new FakeCfgClient
    {
      Handler = _ => TestCameras.FoundCamera(
        TestCameras.Stream(MainStream, RecordingMode.RecordingContinuous, pre, post)),
    };
    var store = new MemorySnapshotStore();
    var cache = new CameraConfigCache(cfg, store, NullLogger<CameraConfigCache>.Instance);
    await cache.GetAsync(cameraId, default, MainStream);

    cache.Invalidate(cameraId);
    cfg.Failure = new InvalidOperationException("vmscfg unavailable");
    var first = await cache.GetAsync(cameraId, default, MainStream);
    var callsAfterFirstFailure = cfg.Calls;

    for (var i = 0; i < repeatedLookups; i++)
    {
      var again = await cache.GetAsync(cameraId, default, MainStream);
      Assert.Equal(first, again);
    }
    Assert.Equal(callsAfterFirstFailure, cfg.Calls);

    cache.Invalidate(cameraId);
    await cache.GetAsync(cameraId, default, MainStream);
    Assert.Equal(callsAfterFirstFailure + SingleCall, cfg.Calls);
  }

  [Fact]
  public async Task UnknownCameraWithoutSnapshotReturnsNullAndCachesNotFound()
  {
    var cameraId = Guid.NewGuid().ToString();
    var cfg = new FakeCfgClient { Handler = _ => new GetDeviceResponse { Found = false } };
    var cache = new CameraConfigCache(cfg, new MemorySnapshotStore(), NullLogger<CameraConfigCache>.Instance);

    Assert.Null(await cache.GetAsync(cameraId, default, MainStream));
    Assert.Null(await cache.GetAsync(cameraId, default, MainStream));
    Assert.Equal(SingleCall, cfg.Calls);
  }

  [Fact]
  public async Task CallerCancellationIsNotSwallowedAsUnavailable()
  {
    using var cts = new CancellationTokenSource();
    cts.Cancel();
    var cameraId = Guid.NewGuid().ToString();
    var cfg = new FakeCfgClient { Failure = new OperationCanceledException(cts.Token) };
    var store = new MemorySnapshotStore();
    var cache = new CameraConfigCache(cfg, store, NullLogger<CameraConfigCache>.Instance);

    await Assert.ThrowsAnyAsync<OperationCanceledException>(
      () => cache.GetAsync(cameraId, cts.Token, MainStream));

    Assert.Equal(0, store.GetCalls);
    Assert.Equal(0, store.MarkRemovedCalls);
    Assert.Equal(SingleCall, cfg.Calls);
  }

  [Fact]
  public async Task CancelledRpcIsNotSwallowedAsUnavailable()
  {
    using var cts = new CancellationTokenSource();
    cts.Cancel();
    var cameraId = Guid.NewGuid().ToString();
    var cfg = new FakeCfgClient
    {
      Failure = new RpcException(new Status(StatusCode.Cancelled, "cancelled")),
    };
    var store = new MemorySnapshotStore();
    var cache = new CameraConfigCache(cfg, store, NullLogger<CameraConfigCache>.Instance);

    await Assert.ThrowsAsync<RpcException>(
      () => cache.GetAsync(cameraId, cts.Token, MainStream));

    Assert.Equal(0, store.GetCalls);
    Assert.Equal(SingleCall, cfg.Calls);
  }

  [Fact]
  public async Task SnapshotWriteFailureStillReturnsTheLiveConfiguration()
  {
    const int pre = 15, post = 25;
    var cameraId = Guid.NewGuid().ToString();
    var cfg = new FakeCfgClient
    {
      Handler = _ => TestCameras.FoundCamera(
        TestCameras.Stream(MainStream, RecordingMode.RecordingContinuous, pre, post)),
    };
    var store = new MemorySnapshotStore { FailSave = true };
    var logger = new RecordingLogger<CameraConfigCache>();
    var cache = new CameraConfigCache(cfg, store, logger);

    var resolved = await cache.GetAsync(cameraId, default, MainStream);

    Assert.Equal(new CameraConfig(RecordingMode.RecordingContinuous, pre, post), resolved);
    Assert.Contains(logger.Entries, e => e.Level == LogLevel.Warning);
  }

  [Fact]
  public async Task InFlightReadInvalidatedBeforeCompletionDoesNotOverwriteCacheOrSnapshot()
  {
    const int stalePre = 5, stalePost = 7;
    const int freshPre = 60, freshPost = 90;
    var cameraId = Guid.NewGuid().ToString();
    var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var release = new TaskCompletionSource<GetDeviceResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
    var cfg = new FakeCfgClient
    {
      AsyncHandler = _ =>
      {
        started.TrySetResult();
        return release.Task;
      },
    };
    var store = new MemorySnapshotStore();
    var cache = new CameraConfigCache(cfg, store, NullLogger<CameraConfigCache>.Instance);

    var inFlight = cache.GetAsync(cameraId, default, MainStream);
    await started.Task;
    cache.Invalidate(cameraId);
    release.SetResult(TestCameras.FoundCamera(
      TestCameras.Stream(MainStream, RecordingMode.RecordingContinuous, stalePre, stalePost)));

    var stale = await inFlight;
    Assert.Equal(new CameraConfig(RecordingMode.RecordingContinuous, stalePre, stalePost), stale);
    Assert.Equal(0, store.SaveCalls);

    cfg.AsyncHandler = _ => Task.FromResult(TestCameras.FoundCamera(
      TestCameras.Stream(MainStream, RecordingMode.RecordingContinuous, freshPre, freshPost)));
    var fresh = await cache.GetAsync(cameraId, default, MainStream);

    Assert.Equal(new CameraConfig(RecordingMode.RecordingContinuous, freshPre, freshPost), fresh);
    Assert.Equal(SingleCall, store.SaveCalls);
    var saved = store.Snapshots[cameraId].Streams.Single();
    Assert.Equal(freshPre, saved.PreRecordSeconds);
    Assert.Equal(freshPost, saved.PostRecordSeconds);
  }

  [Fact]
  public async Task StaleNotFoundDoesNotMarkSnapshotRemovedOrFillTheNegativeCache()
  {
    const int pre = 15, post = 25;
    var cameraId = Guid.NewGuid().ToString();
    var store = new MemorySnapshotStore();
    await store.SaveAsync(cameraId, [
      new CameraStreamPolicy(MainStream, pre, post, RecordingMode.RecordingContinuous),
    ], default);
    var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var release = new TaskCompletionSource<GetDeviceResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
    var cfg = new FakeCfgClient
    {
      AsyncHandler = _ =>
      {
        started.TrySetResult();
        return release.Task;
      },
    };
    var cache = new CameraConfigCache(cfg, store, NullLogger<CameraConfigCache>.Instance);

    var inFlight = cache.GetAsync(cameraId, default, MainStream);
    await started.Task;
    cache.Invalidate(cameraId);
    release.SetResult(new GetDeviceResponse { Found = false });

    var resolved = await inFlight;
    var callsAfterStale = cfg.Calls;

    Assert.Equal(new CameraConfig(RecordingMode.RecordingContinuous, pre, post), resolved);
    Assert.Equal(0, store.MarkRemovedCalls);
    Assert.Equal(CameraPolicyState.Active, store.Snapshots[cameraId].State);

    cfg.AsyncHandler = _ => Task.FromResult(TestCameras.FoundCamera(
      TestCameras.Stream(MainStream, RecordingMode.RecordingContinuous, pre, post)));
    await cache.GetAsync(cameraId, default, MainStream);

    Assert.Equal(callsAfterStale + SingleCall, cfg.Calls);
  }

  [Fact]
  public async Task NegativeCacheAsksVmsCfgAgainAfterItsWindowExpires()
  {
    const int pre = 15, post = 25;
    var cameraId = Guid.NewGuid().ToString();
    var cfg = new FakeCfgClient
    {
      Handler = _ => TestCameras.FoundCamera(
        TestCameras.Stream(MainStream, RecordingMode.RecordingContinuous, pre, post)),
    };
    var store = new MemorySnapshotStore();
    var time = new ManualTime();
    var cache = new CameraConfigCache(cfg, store, NullLogger<CameraConfigCache>.Instance, time);
    await cache.GetAsync(cameraId, default, MainStream);

    cache.Invalidate(cameraId);
    cfg.Failure = new InvalidOperationException("vmscfg unavailable");
    await cache.GetAsync(cameraId, default, MainStream);
    var callsAfterFailure = cfg.Calls;

    time.Advance(CameraConfigCache.NegativeCacheTtl - TimeSpan.FromSeconds(1));
    await cache.GetAsync(cameraId, default, MainStream);
    Assert.Equal(callsAfterFailure, cfg.Calls);

    time.Advance(TimeSpan.FromSeconds(2));
    await cache.GetAsync(cameraId, default, MainStream);
    Assert.Equal(callsAfterFailure + SingleCall, cfg.Calls);
  }

  private sealed class ManualTime : TimeProvider
  {
    private DateTimeOffset _now = new(2026, 12, 27, 0, 0, 0, TimeSpan.Zero);
    public override DateTimeOffset GetUtcNow() => _now;
    public void Advance(TimeSpan by) => _now += by;
  }

  private sealed class MemorySnapshotStore : ICameraPolicySnapshotStore
  {
    public Dictionary<string, CameraPolicySnapshot> Snapshots { get; } = [];
    public int SaveCalls { get; private set; }
    public int MarkRemovedCalls { get; private set; }
    public int GetCalls { get; private set; }
    public bool FailSave { get; set; }

    public Task<CameraPolicySnapshot?> GetAsync(string cameraId, CancellationToken ct)
    {
      GetCalls++;
      return Task.FromResult(Snapshots.TryGetValue(cameraId, out var snapshot) ? snapshot : null);
    }

    public Task SaveAsync(
      string cameraId, IReadOnlyList<CameraStreamPolicy> streams, CancellationToken ct,
      ulong assignmentRevision = 0)
    {
      SaveCalls++;
      if (FailSave)
        throw new InvalidOperationException("simulated snapshot write failure");

      var rows = Snapshots.TryGetValue(cameraId, out var previous)
        ? previous.Streams.ToDictionary(s => s.StreamName)
        : [];
      foreach (var stream in streams)
        rows[stream.StreamName] = stream;
      Snapshots[cameraId] = new CameraPolicySnapshot(
        rows.Values.OrderBy(s => s.StreamName).ToList(), CameraPolicyState.Active);
      return Task.CompletedTask;
    }

    public Task MarkRemovedAsync(string cameraId, CancellationToken ct)
    {
      MarkRemovedCalls++;
      if (Snapshots.TryGetValue(cameraId, out var previous))
        Snapshots[cameraId] = previous with { State = CameraPolicyState.Removed };
      return Task.CompletedTask;
    }
  }
}
