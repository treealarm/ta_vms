using System.Collections.Concurrent;
using Grpc.Core;
using Vms.Cfg;
using web_srv.Types.Recording;
using CfgCameraSetup = Vms.Cfg.CameraSetup;

namespace VmsFs;

public sealed record CameraConfig(
  RecordingMode RecordingMode,
  int PreRecordSeconds,
  int PostRecordSeconds);

/// <summary>
/// The resolved policy of one camera read together with the assignment and per-stream manual
/// override revisions it was observed at (plan 47e §1). Retention captures these in its local
/// alarm job so a stale fact cannot override a newer manual command.
/// </summary>
public sealed record CameraRetentionConfig(
  CameraConfig Config,
  ulong AssignmentRevision,
  IReadOnlyDictionary<string, ulong> OverrideRevisionsByStream);

public sealed class CameraConfigCache
{
  // One short negative cache for NotFound and Unavailable together (including "neither config nor
  // snapshot"): a deleted camera or an unreachable VmsCfg must not cost one gRPC round trip per
  // camera on every ClipCleaner pass. While it holds, the last snapshot is served; once it
  // expires, VmsCfg is asked again. A config-change event clears it immediately.
  internal static readonly TimeSpan NegativeCacheTtl = TimeSpan.FromSeconds(30);
  private static readonly TimeSpan UnknownStreamWarnInterval = TimeSpan.FromMinutes(1);

  private sealed class CameraSlot
  {
    // Serializes publication of a read result with invalidation of the same camera, so a request
    // that started before an invalidation cannot overwrite the cache or the snapshot afterwards.
    public readonly SemaphoreSlim Gate = new(1, 1);
    public long Version;
  }

  private sealed record NegativeEntry(DateTimeOffset RetryAfter, CameraPolicySnapshot? Snapshot);

  private readonly CfgService.CfgServiceClient _cfgClient;
  private readonly ICameraPolicySnapshotStore _snapshotStore;
  private readonly ILogger<CameraConfigCache> _logger;
  private readonly TimeProvider _time;

  // Successful reads from VmsCfg, per camera, all streams at once.
  private readonly ConcurrentDictionary<string, CameraPolicySnapshot> _cache = new();
  // Last known snapshot while the live configuration is NotFound or Unavailable.
  private readonly ConcurrentDictionary<string, NegativeEntry> _negative = new();
  private readonly ConcurrentDictionary<string, DateTimeOffset> _unknownStreamWarnedAt = new();
  private readonly ConcurrentDictionary<string, CameraSlot> _slots = new();

  // Bumped by InvalidateAll. A read remembers both this and its camera slot's version before
  // asking VmsCfg, and publishes only while both are unchanged.
  private long _allVersion;

  public CameraConfigCache(
    CfgService.CfgServiceClient cfgClient,
    ICameraPolicySnapshotStore snapshotStore,
    ILogger<CameraConfigCache> logger)
    : this(cfgClient, snapshotStore, logger, TimeProvider.System)
  {
  }

  internal CameraConfigCache(
    CfgService.CfgServiceClient cfgClient,
    ICameraPolicySnapshotStore snapshotStore,
    ILogger<CameraConfigCache> logger,
    TimeProvider time)
  {
    _cfgClient = cfgClient;
    _snapshotStore = snapshotStore;
    _logger = logger;
    _time = time;
  }

  public async Task<CameraConfig?> GetAsync(string cameraId, CancellationToken ct, string? streamName = null)
  {
    var snapshot = await GetSnapshotAsync(cameraId, ct);
    return snapshot is null ? null : Resolve(CacheKey(cameraId), snapshot, streamName);
  }

  public async Task<CameraRetentionConfig?> GetForRetentionAsync(
    string cameraId, CancellationToken ct, string? streamName = null)
  {
    var snapshot = await GetSnapshotAsync(cameraId, ct);
    if (snapshot is null)
      return null;
    var config = Resolve(CacheKey(cameraId), snapshot, streamName);
    if (config is null)
      return null;
    var revisions = snapshot.Streams
      .GroupBy(s => s.StreamName, StringComparer.Ordinal)
      .ToDictionary(g => g.Key, g => g.First().OverrideRevision, StringComparer.Ordinal);
    return new CameraRetentionConfig(config, snapshot.AssignmentRevision, revisions);
  }

  private async Task<CameraPolicySnapshot?> GetSnapshotAsync(string cameraId, CancellationToken ct)
  {
    var key = CacheKey(cameraId);

    if (_cache.TryGetValue(key, out var live))
    {
      _negative.TryRemove(key, out _);
      return live;
    }

    if (_negative.TryGetValue(key, out var negative))
    {
      if (_time.GetUtcNow() < negative.RetryAfter)
        return negative.Snapshot;
      _negative.TryRemove(new KeyValuePair<string, NegativeEntry>(key, negative));
    }

    var slot = GetSlot(key);
    var version = Volatile.Read(ref slot.Version);
    var allVersion = Volatile.Read(ref _allVersion);

    CameraDevice? device;
    try
    {
      device = await CameraDevices.GetAsync(_cfgClient, cameraId, ct);
    }
    catch (OperationCanceledException) when (ct.IsCancellationRequested)
    {
      // The caller cancelled; that is not VmsCfg being unavailable.
      throw;
    }
    catch (RpcException) when (ct.IsCancellationRequested)
    {
      throw;
    }
    catch (Exception ex)
    {
      _logger.LogDebug(ex, "CameraConfigCache: VmsCfg unavailable while reading camera {CameraId}", cameraId);
      return await UseSnapshotAsync(key, slot, version, allVersion, markRemoved: false, ct);
    }

    if (device is null)
      return await UseSnapshotAsync(key, slot, version, allVersion, markRemoved: true, ct);

    var snapshot = BuildSnapshot(device.Setup);
    await PublishLiveAsync(key, slot, version, allVersion, snapshot, ct);
    return snapshot;
  }

  private async Task PublishLiveAsync(
    string key,
    CameraSlot slot,
    long version,
    long allVersion,
    CameraPolicySnapshot snapshot,
    CancellationToken ct)
  {
    await slot.Gate.WaitAsync(ct);
    try
    {
      if (IsStale(slot, version, allVersion))
        return;

      _cache[key] = snapshot;
      _negative.TryRemove(key, out _);

      // The live answer is returned even when the snapshot cannot be written; the previous snapshot
      // stays untouched and the failure is logged.
      try
      {
        await _snapshotStore.SaveAsync(key, snapshot.Streams, ct, snapshot.AssignmentRevision);
      }
      catch (OperationCanceledException) when (ct.IsCancellationRequested)
      {
        throw;
      }
      catch (Exception ex)
      {
        _logger.LogWarning(ex, "CameraConfigCache: could not write policy snapshot of camera {CameraId}", key);
      }
    }
    finally
    {
      slot.Gate.Release();
    }
  }

  private async Task<CameraPolicySnapshot?> UseSnapshotAsync(
    string key,
    CameraSlot slot,
    long version,
    long allVersion,
    bool markRemoved,
    CancellationToken ct)
  {
    await slot.Gate.WaitAsync(ct);
    try
    {
      var stale = IsStale(slot, version, allVersion);
      if (markRemoved && !stale)
      {
        try
        {
          await _snapshotStore.MarkRemovedAsync(key, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
          throw;
        }
        catch (Exception ex)
        {
          _logger.LogWarning(ex, "CameraConfigCache: could not mark policy snapshot of camera {CameraId} removed", key);
        }
      }

      CameraPolicySnapshot? snapshot = null;
      try
      {
        snapshot = await _snapshotStore.GetAsync(key, ct);
      }
      catch (OperationCanceledException) when (ct.IsCancellationRequested)
      {
        throw;
      }
      catch (Exception ex)
      {
        _logger.LogWarning(ex, "CameraConfigCache: could not read policy snapshot of camera {CameraId}", key);
      }

      if (!stale)
        _negative[key] = new NegativeEntry(_time.GetUtcNow().Add(NegativeCacheTtl), snapshot);
      return snapshot;
    }
    finally
    {
      slot.Gate.Release();
    }
  }

  private bool IsStale(CameraSlot slot, long version, long allVersion) =>
    Volatile.Read(ref slot.Version) != version || Volatile.Read(ref _allVersion) != allVersion;

  private static CameraPolicySnapshot BuildSnapshot(CfgCameraSetup setup)
  {
    if (setup.Streams.Count == 0)
    {
      var mode = RecordingModeProto.ToProto(RecordingRules.Effective(
        setup.ScheduleActive,
        recordable: true,
        overrideMode: null,
        baseMode: null));
      return new CameraPolicySnapshot(
        [new CameraStreamPolicy("", 0, 0, mode)],
        CameraPolicyState.Active,
        setup.AssignmentRevision);
    }

    var streams = setup.Streams.Select(stream =>
    {
      var profile = stream.OverrideProfile ?? stream.RecordingProfile;
      var mode = RecordingModeProto.ToProto(RecordingRules.Effective(
        setup.ScheduleActive,
        !stream.HasRecordable || stream.Recordable,
        stream.OverrideProfile is null ? null : RecordingModeProto.FromProto(stream.OverrideProfile.Mode),
        stream.RecordingProfile is null ? null : RecordingModeProto.FromProto(stream.RecordingProfile.Mode)));
      return new CameraStreamPolicy(
        stream.StreamName,
        profile != null ? (int)profile.PreRecordSeconds : 0,
        profile != null ? (int)profile.PostRecordSeconds : 0,
        mode,
        stream.OverrideRevision);
    }).ToList();

    return new CameraPolicySnapshot(streams, CameraPolicyState.Active, setup.AssignmentRevision);
  }

  private CameraConfig? Resolve(string cameraId, CameraPolicySnapshot snapshot, string? streamName)
  {
    var streams = snapshot.Streams;
    if (streams.Count == 0)
      return null;

    if (!string.IsNullOrEmpty(streamName))
    {
      var exact = streams.FirstOrDefault(s => string.Equals(s.StreamName, streamName, StringComparison.Ordinal));
      if (exact is not null)
        return new CameraConfig(exact.RecordingMode, exact.PreRecordSeconds, exact.PostRecordSeconds);

      WarnUnknownStream(cameraId, streamName, snapshot.State);
    }

    // No exact row. An empty stream name means "all streams of the camera" (analytics, ONVIF
    // events); a non-empty one names a stream with no policy of its own. Either way the
    // conservative reading is the camera's widest pre/post window.
    var pre = streams.Max(s => s.PreRecordSeconds);
    var post = streams.Max(s => s.PostRecordSeconds);
    var mode = streams.Any(s => s.RecordingMode == RecordingMode.RecordingContinuous)
      ? RecordingMode.RecordingContinuous
      : streams.Any(s => s.RecordingMode == RecordingMode.RecordingPrealarm)
        ? RecordingMode.RecordingPrealarm
        : RecordingMode.RecordingOff;
    return new CameraConfig(mode, pre, post);
  }

  private void WarnUnknownStream(string cameraId, string streamName, CameraPolicyState state)
  {
    var key = $"{cameraId}\n{streamName}";
    var now = _time.GetUtcNow();
    if (_unknownStreamWarnedAt.TryGetValue(key, out var last) && now - last < UnknownStreamWarnInterval)
      return;
    _unknownStreamWarnedAt[key] = now;
    _logger.LogWarning(
      "CameraConfigCache: camera {CameraId} has no policy for stream '{StreamName}' (state {State}) — using the camera's widest pre/post window",
      cameraId, streamName, state);
  }

  public void Invalidate(string cameraId)
  {
    var key = CacheKey(cameraId);
    var slot = GetSlot(key);
    slot.Gate.Wait();
    try
    {
      Interlocked.Increment(ref slot.Version);
      _cache.TryRemove(key, out _);
      _negative.TryRemove(key, out _);
    }
    finally
    {
      slot.Gate.Release();
    }
  }

  /// For "everything on this node changed", where the event names no cameras.
  public void InvalidateAll()
  {
    Interlocked.Increment(ref _allVersion);
    // Wait out publications that passed their version check before the bump; any request that has
    // not published yet will see the new generation and leave the cache alone.
    foreach (var slot in _slots.Values)
    {
      slot.Gate.Wait();
      slot.Gate.Release();
    }
    _cache.Clear();
    _negative.Clear();
  }

  private CameraSlot GetSlot(string key) => _slots.GetOrAdd(key, _ => new CameraSlot());

  private static string CacheKey(string cameraId) =>
    Guid.TryParse(cameraId, out var id) ? id.ToString("D") : cameraId;
}
