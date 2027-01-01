using System.Collections.Concurrent;
using Dapr.Client;
using Vms.Cfg;

namespace VmsUtils;

/// Which MediaMTX server serves a camera.
///
/// Resolved from VmsCfg once and then held. VmsUtils may run in several replicas that share one
/// Dapr app id, so the pub/sub event reaches only one of them: each replica therefore compares the
/// shared device-config-version key at most every five seconds and drops its cache when it moves.
/// A TTL of sixty seconds bounds staleness if the state store cannot be read, and the pub/sub
/// subscriber stays the fast path for the replica that received the event.
///
/// Without the cache every reader-count poll — one per published stream, every few seconds, from
/// every video_srv — would put a GetCameraMediaMtxServer call on VmsCfg, which is exactly the
/// per-request config read in a hot path that CLAUDE.md forbids.
public class MediaMtxServerCache
{
  private const string VersionKey = "device-config-version";
  internal static readonly TimeSpan DefaultTtl = TimeSpan.FromSeconds(60);
  internal static readonly TimeSpan DefaultVersionProbeInterval = TimeSpan.FromSeconds(5);
  private static readonly TimeSpan VersionProbeTimeout = TimeSpan.FromSeconds(2);
  private const int MaxLoadAttempts = 3;

  private readonly CfgService.CfgServiceClient _cfgClient;
  private readonly DaprClient _dapr;
  private readonly string _stateStoreName;
  private readonly ILogger<MediaMtxServerCache> _logger;
  private readonly TimeProvider _time;
  private readonly TimeSpan _ttl;
  private readonly TimeSpan _versionProbeInterval;

  // A null value means VmsCfg has no server for this camera. Cached like any other answer, so a
  // camera that cannot be assigned does not turn into a retry on every poll.
  private sealed record Entry(MediaMtxServer? Value, DateTimeOffset FetchedAt);

  private readonly ConcurrentDictionary<string, Entry> _cache = new(StringComparer.Ordinal);
  // One gate per camera: a burst of polls after an invalidation or a TTL expiry coalesces into one
  // resolution per camera instead of stampeding VmsCfg.
  private readonly ConcurrentDictionary<string, SemaphoreSlim> _gates = new(StringComparer.Ordinal);

  // Bumped whenever the cache is cleared or an entry is dropped. A load that was already in flight
  // checks it before writing: an answer fetched before an invalidation must not be installed.
  private long _generation;

  private readonly SemaphoreSlim _versionLock = new(1, 1);
  private DateTimeOffset _versionCheckedAt = DateTimeOffset.MinValue;
  private string? _lastSeenVersion;

  public MediaMtxServerCache(
    CfgService.CfgServiceClient cfgClient,
    DaprClient dapr,
    string stateStoreName,
    ILogger<MediaMtxServerCache> logger)
    : this(cfgClient, dapr, stateStoreName, logger, TimeProvider.System,
      DefaultTtl, DefaultVersionProbeInterval)
  {
  }

  internal MediaMtxServerCache(
    CfgService.CfgServiceClient cfgClient,
    DaprClient dapr,
    string stateStoreName,
    ILogger<MediaMtxServerCache> logger,
    TimeProvider time,
    TimeSpan ttl,
    TimeSpan versionProbeInterval)
  {
    _cfgClient = cfgClient;
    _dapr = dapr;
    _stateStoreName = stateStoreName;
    _logger = logger;
    _time = time;
    _ttl = ttl;
    _versionProbeInterval = versionProbeInterval;
  }

  public virtual async Task<MediaMtxServer?> GetAsync(string cameraId, CancellationToken ct)
  {
    await EnsureFreshAsync(ct);

    if (TryGetFresh(cameraId, out var cached))
      return cached;

    var gate = _gates.GetOrAdd(cameraId, _ => new SemaphoreSlim(1, 1));
    await gate.WaitAsync(ct);
    try
    {
      // Another caller may have refreshed this camera while we waited, and a version change may
      // have been noticed meanwhile.
      if (TryGetFresh(cameraId, out cached))
        return cached;

      MediaMtxServer? server = null;
      for (var attempt = 0; attempt < MaxLoadAttempts; attempt++)
      {
        var generation = Volatile.Read(ref _generation);

        // Read-only resolution: explicit camera override -> node default -> none. The RPC never
        // writes an assignment or substitutes an unavailable server behind the caller's back.
        var reply = await _cfgClient.GetCameraMediaMtxServerAsync(
          new SourceRequest { SourceId = cameraId }, cancellationToken: ct);

        server = reply.Found && !string.IsNullOrWhiteSpace(reply.Server?.Host)
          ? reply.Server
          : null;

        if (Volatile.Read(ref _generation) == generation)
        {
          _cache[cameraId] = new Entry(server, _time.GetUtcNow());
          return server;
        }

        // An invalidation landed while the read was in flight, so this answer may predate it.
        // Do not cache it; try once more, and after repeated invalidations hand back the last read
        // uncached rather than spinning.
        await EnsureFreshAsync(ct);
        if (TryGetFresh(cameraId, out cached))
          return cached;
      }

      return server;
    }
    finally
    {
      gate.Release();
    }
  }

  private bool TryGetFresh(string cameraId, out MediaMtxServer? server)
  {
    if (_cache.TryGetValue(cameraId, out var entry)
        && _time.GetUtcNow() - entry.FetchedAt < _ttl)
    {
      server = entry.Value;
      return true;
    }

    server = null;
    return false;
  }

  public void Invalidate(string cameraId)
  {
    Interlocked.Increment(ref _generation);
    _cache.TryRemove(cameraId, out _);
  }

  public void Clear()
  {
    Interlocked.Increment(ref _generation);
    _cache.Clear();
  }

  /// Drops the cache when VmsCfg has bumped the shared version since the last probe. Never throws:
  /// an unreadable state store leaves the cache in place, degrading propagation to the TTL rather
  /// than failing every camera call.
  private async Task EnsureFreshAsync(CancellationToken ct)
  {
    if (_time.GetUtcNow() - _versionCheckedAt < _versionProbeInterval)
      return;

    // Best-effort, and never a queue: every poll routes through here, so waiting on someone else's
    // state store read would serialize all of them behind it.
    if (!await _versionLock.WaitAsync(0, ct))
      return;

    try
    {
      if (_time.GetUtcNow() - _versionCheckedAt < _versionProbeInterval)
        return;

      string version;
      try
      {
        using var probe = CancellationTokenSource.CreateLinkedTokenSource(ct);
        probe.CancelAfter(VersionProbeTimeout);
        version = await ReadVersionAsync(probe.Token);
      }
      catch
      {
        // Leave _versionCheckedAt alone so the next call retries rather than waiting the interval.
        return;
      }

      _versionCheckedAt = _time.GetUtcNow();

      // The first read only records where the counter stands: clearing on it would discard a warm
      // cache for nothing.
      if (_lastSeenVersion is null)
      {
        _lastSeenVersion = version;
        return;
      }

      if (string.Equals(_lastSeenVersion, version, StringComparison.Ordinal))
        return;

      _lastSeenVersion = version;
      Clear();
    }
    finally
    {
      _versionLock.Release();
    }
  }

  protected virtual async Task<string> ReadVersionAsync(CancellationToken ct) =>
    await _dapr.GetStateAsync<string>(_stateStoreName, VersionKey, cancellationToken: ct)
      ?? string.Empty;
}
