using Google.Protobuf.WellKnownTypes;
using Vms.Cfg;

namespace VmsSingleton.Scheduling;

/// Clears alarm recording overrides whose window has elapsed and tells the owning video_srv to
/// re-read its config.
///
/// An override is stored as state on camera_stream (override_profile_id + alarm_override_until),
/// not as a timer, so nothing expires it on its own: without this sweep the first alarm would pin
/// a camera to continuous recording forever. Activation stays in VmsFs, which is where the
/// retention deadline is computed.
///
/// The sweep lives here rather than in VmsCfg for the same reason as the schedule ticker: VmsCfg is
/// replicated, and periodic global work in a replicated service means every replica doing it. The
/// clearing itself is still VmsCfg's — ExpireAlarmOverrides runs the SQL over its own table and
/// answers with the rows it actually cleared — so no second service touches the schema.
public sealed class AlarmOverrideExpiryService(
  CfgService.CfgServiceClient cfgClient,
  ILogger<AlarmOverrideExpiryService> logger,
  TimeProvider? time = null) : BackgroundService
{
  private static readonly TimeSpan Interval = TimeSpan.FromSeconds(2);

  /// Floor on how often the notification goes out. Each one makes every media server on the affected
  /// node re-read its whole configuration, so a steady stream of alarms would otherwise reload it
  /// every tick. Clearing still happens at Interval, keeping what GetDevice reports accurate; only
  /// the announcement is batched, which at worst leaves a camera recording a few seconds longer than
  /// its window — the safe direction to err in.
  private static readonly TimeSpan MinNotifyInterval = TimeSpan.FromSeconds(5);

  private readonly TimeProvider _time = time ?? TimeProvider.System;

  // Cameras already cleared in the database whose notification has not gone out yet. The clear is
  // committed before the publish, and a cleared row no longer looks expired, so re-reading the
  // table cannot recover a failed publish. VmsCfg also keeps a durable pending marker for every
  // cleared override and returns it on the next sweep, so a restart of this service replays the
  // announcement instead of losing it.
  private readonly Dictionary<string, ulong> _pendingNotify = new(StringComparer.Ordinal);
  // Active leases restored on startup that could not be announced yet. They are runtime state
  // already persisted in the local ta_cfg, so a restart of this service must re-announce them,
  // otherwise a media server that restarted alongside would never re-enter alarm recording.
  private readonly HashSet<string> _restorePending = new(StringComparer.Ordinal);
  private DateTime _lastNotifyUtc = DateTime.MinValue;
  private DateTime? _lastWallUtc;
  private long? _lastMonotonicTimestamp;

  protected override async Task ExecuteAsync(CancellationToken stoppingToken)
  {
    // Before the loop starts: restore active leases so the media server and VmsFs have their
    // runtime decision before normal ticks, then sweep expired and pending rows.
    try
    {
      await RestoreActiveAsync(stoppingToken);
    }
    catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
    {
      return;
    }
    catch (Exception ex)
    {
      logger.LogError(ex, "AlarmOverrideExpiryService restore failed");
    }

    while (!stoppingToken.IsCancellationRequested)
    {
      try
      {
        await TickAsync(stoppingToken);
      }
      catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
      {
        return;
      }
      catch (Exception ex)
      {
        logger.LogError(ex, "AlarmOverrideExpiryService tick failed");
      }

      try
      {
        await Task.Delay(Interval, _time, stoppingToken);
      }
      catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
      {
        return;
      }
    }
  }

  /// <summary>
  /// Reads the leases still in force from VmsCfg and queues their runtime announcement. Called
  /// once before the background loop starts; a failed publish is retried by the normal sweep.
  /// </summary>
  internal async Task RestoreActiveAsync(CancellationToken ct)
  {
    var active = await cfgClient.GetActiveAlarmOverridesAsync(new Empty(), cancellationToken: ct);
    foreach (var entry in active.Overrides)
    {
      if (!string.IsNullOrWhiteSpace(entry.CameraId))
        _restorePending.Add(entry.CameraId);
    }
    if (_restorePending.Count > 0)
      logger.LogInformation(
        "Restoring {Count} active alarm recording override(s) from local configuration",
        _restorePending.Count);
  }

  internal async Task TickAsync(CancellationToken ct)
  {
    var nowUtc = _time.GetUtcNow().UtcDateTime;
    var nowMonotonic = _time.GetTimestamp();
    if (_lastWallUtc is { } lastWall && _lastMonotonicTimestamp is { } lastMonotonic)
    {
      var wallDelta = nowUtc - lastWall;
      var monotonicDelta = _time.GetElapsedTime(lastMonotonic, nowMonotonic);
      if ((wallDelta - monotonicDelta).Duration() > TimeSpan.FromSeconds(2))
      {
        // A time step means the wall-clock expiry boundary moved: sweep now instead of trusting
        // the monotonic delay that led here.
        logger.LogWarning(
          "Clock jump of {Delta:F1}s detected; re-evaluating alarm recording leases",
          (wallDelta - monotonicDelta).TotalSeconds);
      }
    }
    _lastWallUtc = nowUtc;
    _lastMonotonicTimestamp = nowMonotonic;

    var expired = await cfgClient.ExpireAlarmOverridesAsync(new Empty(), cancellationToken: ct);
    foreach (var pending in expired.Pending)
      _pendingNotify[pending.CameraId] = pending.Generation;

    var hasRestore = _restorePending.Count > 0;
    if ((_pendingNotify.Count == 0 && !hasRestore)
        || (!hasRestore && nowUtc - _lastNotifyUtc < MinNotifyInterval))
      return;

    var batch = _pendingNotify.ToList();
    var notify = new NotifyCameraRuntimeChangedRequest();
    var cameraIds = new HashSet<string>(StringComparer.Ordinal);
    foreach (var (cameraId, _) in batch)
    {
      if (cameraIds.Add(cameraId))
        notify.CameraIds.Add(cameraId);
    }
    foreach (var cameraId in _restorePending)
    {
      if (cameraIds.Add(cameraId))
        notify.CameraIds.Add(cameraId);
    }
    var status = await cfgClient.NotifyCameraRuntimeChangedAsync(notify, cancellationToken: ct);
    if (!status.Success)
    {
      logger.LogWarning("Alarm override expiry notification failed, retrying shortly");
      return;
    }
    // The restored active leases are announced; expiry entries still need their durable ack.
    _restorePending.Clear();

    if (batch.Count > 0)
    {
      var acknowledge = new AcknowledgeAlarmOverrideExpiryRequest();
      foreach (var (cameraId, generation) in batch)
      {
        acknowledge.Pending.Add(new PendingAlarmOverride
        {
          CameraId = cameraId,
          Generation = generation,
        });
      }
      var acknowledged = await cfgClient.AcknowledgeAlarmOverrideExpiryAsync(
        acknowledge, cancellationToken: ct);
      if (!acknowledged.Success)
      {
        logger.LogWarning("Alarm override expiry acknowledgement failed, retrying shortly");
        return;
      }
    }

    _lastNotifyUtc = nowUtc;
    foreach (var (cameraId, generation) in batch)
    {
      // A newer expiry for the same camera advanced its generation; leave it for the next round.
      if (_pendingNotify.TryGetValue(cameraId, out var current) && current == generation)
        _pendingNotify.Remove(cameraId);
    }
  }
}
