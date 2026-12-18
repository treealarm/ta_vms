using Grpc.Core;
using Microsoft.Extensions.Logging.Abstractions;
using Vms.Cfg;

namespace VmsUtils.Tests;

/// <summary>
/// VmsUtils is replicable and its pub/sub invalidation reaches one replica, so the cache has to
/// notice the shared version key, survive a state-store outage for its TTL, coalesce a burst of
/// misses into one call, and never install a load that raced an invalidation.
/// </summary>
public class MediaMtxServerCacheTests
{
  private const string Camera = "camera-1";
  private const string StateStoreName = "statestore";
  private const string Host = "mtx.local";
  private const string NewHost = "mtx-new.local";

  private static readonly TimeSpan Ttl = TimeSpan.FromSeconds(60);
  private static readonly TimeSpan ProbeInterval = TimeSpan.FromSeconds(5);

  private sealed class ManualTime : TimeProvider
  {
    private DateTimeOffset _now = new(2026, 12, 18, 0, 0, 0, TimeSpan.Zero);
    public override DateTimeOffset GetUtcNow() => _now;
    public void Advance(TimeSpan by) => _now += by;
  }

  private sealed class FakeCfg : CfgService.CfgServiceClient
  {
    private int _calls;
    public int Calls => Volatile.Read(ref _calls);
    public Func<int, Task<GetOrAssignMediaMtxServerResponse>> Answer { get; set; } =
      _ => Task.FromResult(ServerReply(Host));

    public override AsyncUnaryCall<GetOrAssignMediaMtxServerResponse> GetOrAssignMediaMtxServerAsync(
      SourceRequest request, CallOptions options)
    {
      var call = Interlocked.Increment(ref _calls);
      var task = Answer(call);
      return new AsyncUnaryCall<GetOrAssignMediaMtxServerResponse>(
        task,
        Task.FromResult(new Metadata()),
        () => Status.DefaultSuccess,
        () => [],
        () => { });
    }
  }

  private static GetOrAssignMediaMtxServerResponse ServerReply(string host) => new()
  {
    Found = true,
    Server = new MediaMtxServer
    {
      Id = "11111111-1111-1111-1111-111111111111",
      Name = host,
      Host = host,
      RtspPort = 8554,
      WebrtcPort = 8889,
      ApiPort = 9997,
    },
  };

  private sealed class TestCache : MediaMtxServerCache
  {
    public string Version { get; set; } = "v0";
    public bool FailVersion { get; set; }
    public int VersionReads { get; private set; }
    public Func<CancellationToken, Task<string>>? OnVersionRead { get; set; }

    public TestCache(FakeCfg cfg, ManualTime time)
      : base(
        cfg,
        null!,
        StateStoreName,
        NullLogger<MediaMtxServerCache>.Instance,
        time,
        Ttl,
        ProbeInterval)
    {
    }

    protected override async Task<string> ReadVersionAsync(CancellationToken ct)
    {
      VersionReads++;
      if (OnVersionRead is not null)
        return await OnVersionRead(ct);
      if (FailVersion)
        throw new InvalidOperationException("state store down");
      return Version;
    }
  }

  [Fact]
  public async Task AnswersAndNullAnswersAreCachedUntilTheTtl()
  {
    var time = new ManualTime();
    var cfg = new FakeCfg();
    var cache = new TestCache(cfg, time);

    var first = await cache.GetAsync(Camera, default);
    var second = await cache.GetAsync(Camera, default);
    Assert.Equal(Host, first?.Host);
    Assert.Equal(Host, second?.Host);
    Assert.Equal(1, cfg.Calls);

    cfg.Answer = _ => Task.FromResult(new GetOrAssignMediaMtxServerResponse { Found = false });
    time.Advance(Ttl - TimeSpan.FromSeconds(1));
    Assert.Equal(Host, (await cache.GetAsync(Camera, default))?.Host);
    Assert.Equal(1, cfg.Calls);

    time.Advance(TimeSpan.FromSeconds(2));
    Assert.Null(await cache.GetAsync(Camera, default));
    Assert.Equal(2, cfg.Calls);
  }

  [Fact]
  public async Task AVersionsMoveDropsTheCacheForOtherReplicasAndAFailedProbeRetriesImmediately()
  {
    var time = new ManualTime();
    var cfg = new FakeCfg();
    var cache = new TestCache(cfg, time);

    Assert.Equal(Host, (await cache.GetAsync(Camera, default))?.Host);
    Assert.Equal(1, cfg.Calls);

    time.Advance(ProbeInterval);
    cache.Version = "v1";
    cfg.Answer = _ => Task.FromResult(ServerReply(NewHost));

    Assert.Equal(NewHost, (await cache.GetAsync(Camera, default))?.Host);
    Assert.Equal(2, cfg.Calls);

    // A failed state-store read leaves the timestamp alone so the next call retries at once.
    time.Advance(ProbeInterval);
    cache.FailVersion = true;
    Assert.Equal(NewHost, (await cache.GetAsync(Camera, default))?.Host);
    Assert.Equal(2, cfg.Calls);

    cache.FailVersion = false;
    cache.Version = "v2";
    cfg.Answer = _ => Task.FromResult(ServerReply(Host));
    Assert.Equal(Host, (await cache.GetAsync(Camera, default))?.Host);
    Assert.Equal(3, cfg.Calls);
  }

  [Fact]
  public async Task AConcurrentMissCoalescesIntoASingleGetOrAssign()
  {
    var time = new ManualTime();
    var firstLoaded = new TaskCompletionSource<GetOrAssignMediaMtxServerResponse>(
      TaskCreationOptions.RunContinuationsAsynchronously);
    var cfg = new FakeCfg
    {
      Answer = call => call == 1
        ? firstLoaded.Task
        : Task.FromResult(ServerReply(Host)),
    };
    var cache = new TestCache(cfg, time);

    var callers = Enumerable.Range(0, 8)
      .Select(_ => cache.GetAsync(Camera, default))
      .ToArray();

    var deadline = DateTime.UtcNow.AddSeconds(5);
    while (cfg.Calls == 0 && DateTime.UtcNow < deadline)
      await Task.Delay(5);
    Assert.Equal(1, cfg.Calls);

    // Let the other callers reach the per-camera gate and wait on the first load.
    await Task.Delay(50);
    Assert.Equal(1, cfg.Calls);

    firstLoaded.SetResult(ServerReply(Host));
    var answers = await Task.WhenAll(callers);

    Assert.Equal(1, cfg.Calls);
    Assert.All(answers, answer => Assert.Equal(Host, answer?.Host));
  }

  [Fact]
  public async Task ALoadThatRacedAnInvalidationIsNotCached()
  {
    var time = new ManualTime();
    var firstLoad = new TaskCompletionSource<GetOrAssignMediaMtxServerResponse>(
      TaskCreationOptions.RunContinuationsAsynchronously);
    var cfg = new FakeCfg
    {
      Answer = call => call == 1
        ? firstLoad.Task
        : Task.FromResult(ServerReply(NewHost)),
    };
    var cache = new TestCache(cfg, time);

    // First caller establishes the version baseline and starts a load that is deliberately slow.
    var loading = cache.GetAsync(Camera, default);
    var deadline = DateTime.UtcNow.AddSeconds(5);
    while (cfg.Calls == 0 && DateTime.UtcNow < deadline)
      await Task.Delay(5);
    Assert.Equal(1, cfg.Calls);

    // While that load is in flight the version moves and a second caller notices it, dropping the
    // cache and waiting on the same camera gate.
    time.Advance(ProbeInterval);
    cache.Version = "v1";
    var waiting = cache.GetAsync(Camera, default);
    while (cache.VersionReads < 2 && DateTime.UtcNow < deadline)
      await Task.Delay(5);
    await Task.Delay(50);

    // The first load answers with the value fetched before the invalidation. It must not be cached,
    // so it is retried and the second read (the current configuration) wins for both callers.
    firstLoad.SetResult(ServerReply(Host));
    var answers = await Task.WhenAll(loading, waiting);

    Assert.Equal(2, cfg.Calls);
    Assert.All(answers, answer => Assert.Equal(NewHost, answer?.Host));

    // The fresh answer is cached: a later read does not call VmsCfg again.
    var later = await cache.GetAsync(Camera, default);
    Assert.Equal(NewHost, later?.Host);
    Assert.Equal(2, cfg.Calls);
  }
}
