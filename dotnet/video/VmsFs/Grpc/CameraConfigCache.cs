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

public sealed class CameraConfigCache(
  CfgService.CfgServiceClient cfgClient,
  ICameraPolicySnapshotStore snapshotStore,
  ILogger<CameraConfigCache> logger)
{
  // One short negative cache for NotFound and Unavailable together (including "neither config nor
  // snapshot"): a deleted camera or an unreachable VmsCfg must not cost one gRPC round trip per
  // camera on every ClipCleaner pass. While it holds, the last snapshot is served; once it
  // expires, VmsCfg is asked again. A config-change event clears it immediately.
  private const int NegativeCacheSeconds = 30;
  private static readonly TimeSpan UnknownStreamWarnInterval = TimeSpan.FromMinutes(1);

  // Successful reads from VmsCfg, per camera, all streams at once.
  private readonly ConcurrentDictionary<string, CameraPolicySnapshot> _cache = new();
  // Last known snapshot while the live configuration is NotFound or Unavailable.
  private readonly ConcurrentDictionary<string, NegativeEntry> _negative = new();
  private readonly ConcurrentDictionary<string, DateTime> _unknownStreamWarnedAt = new();

  private sealed record NegativeEntry(DateTime RetryAfter, CameraPolicySnapshot? Snapshot);

  public async Task<CameraConfig?> GetAsync(string cameraId, CancellationToken ct, string? streamName = null)
  {
    var key = CacheKey(cameraId);

    if (_cache.TryGetValue(key, out var live))
    {
      _negative.TryRemove(key, out _);
      return Resolve(key, live, streamName);
    }

    if (_negative.TryGetValue(key, out var negative))
    {
      if (DateTime.UtcNow < negative.RetryAfter)
        return negative.Snapshot is null ? null : Resolve(key, negative.Snapshot, streamName);
      _negative.TryRemove(new KeyValuePair<string, NegativeEntry>(key, negative));
    }

    CameraDevice? device;
    try
    {
      device = await CameraDevices.GetAsync(cfgClient, cameraId, ct);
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
      logger.LogDebug(ex, "CameraConfigCache: VmsCfg unavailable while reading camera {CameraId}", cameraId);
      return await UseSnapshotAsync(key, markRemoved: false, streamName, ct);
    }

    if (device is null)
      return await UseSnapshotAsync(key, markRemoved: true, streamName, ct);

    var snapshot = BuildSnapshot(device.Setup);
    _cache[key] = snapshot;
    _negative.TryRemove(key, out _);

    // The live answer is returned even when the snapshot cannot be written; the previous snapshot
    // stays untouched and the failure is logged.
    try
    {
      await snapshotStore.SaveAsync(key, snapshot.Streams, ct);
    }
    catch (OperationCanceledException) when (ct.IsCancellationRequested)
    {
      throw;
    }
    catch (Exception ex)
    {
      logger.LogWarning(ex, "CameraConfigCache: could not write policy snapshot of camera {CameraId}", key);
    }

    return Resolve(key, snapshot, streamName);
  }

  private async Task<CameraConfig?> UseSnapshotAsync(
    string key, bool markRemoved, string? streamName, CancellationToken ct)
  {
    if (markRemoved)
    {
      try
      {
        await snapshotStore.MarkRemovedAsync(key, ct);
      }
      catch (OperationCanceledException) when (ct.IsCancellationRequested)
      {
        throw;
      }
      catch (Exception ex)
      {
        logger.LogWarning(ex, "CameraConfigCache: could not mark policy snapshot of camera {CameraId} removed", key);
      }
    }

    CameraPolicySnapshot? snapshot = null;
    try
    {
      snapshot = await snapshotStore.GetAsync(key, ct);
    }
    catch (OperationCanceledException) when (ct.IsCancellationRequested)
    {
      throw;
    }
    catch (Exception ex)
    {
      logger.LogWarning(ex, "CameraConfigCache: could not read policy snapshot of camera {CameraId}", key);
    }

    _negative[key] = new NegativeEntry(DateTime.UtcNow.AddSeconds(NegativeCacheSeconds), snapshot);
    return snapshot is null ? null : Resolve(key, snapshot, streamName);
  }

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
        CameraPolicyState.Active);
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
        mode);
    }).ToList();

    return new CameraPolicySnapshot(streams, CameraPolicyState.Active);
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
    var now = DateTime.UtcNow;
    if (_unknownStreamWarnedAt.TryGetValue(key, out var last) && now - last < UnknownStreamWarnInterval)
      return;
    _unknownStreamWarnedAt[key] = now;
    logger.LogWarning(
      "CameraConfigCache: camera {CameraId} has no policy for stream '{StreamName}' (state {State}) — using the camera's widest pre/post window",
      cameraId, streamName, state);
  }

  public void Invalidate(string cameraId)
  {
    var key = CacheKey(cameraId);
    _cache.TryRemove(key, out _);
    _negative.TryRemove(key, out _);
  }

  /// For "everything on this node changed", where the event names no cameras.
  public void InvalidateAll()
  {
    _cache.Clear();
    _negative.Clear();
  }

  private static string CacheKey(string cameraId) =>
    Guid.TryParse(cameraId, out var id) ? id.ToString("D") : cameraId;
}
