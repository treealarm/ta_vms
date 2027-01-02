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
  ILogger<AlarmOverrideExpiryService> logger) : BackgroundService
{
  private static readonly TimeSpan Interval = TimeSpan.FromSeconds(2);

  /// Floor on how often the notification goes out. Each one makes every media server on the affected
  /// node re-read its whole configuration, so a steady stream of alarms would otherwise reload it
  /// every tick. Clearing still happens at Interval, keeping what GetDevice reports accurate; only
  /// the announcement is batched, which at worst leaves a camera recording a few seconds longer than
  /// its window — the safe direction to err in.
  private static readonly TimeSpan MinNotifyInterval = TimeSpan.FromSeconds(5);

  // Cameras already cleared in the database whose notification has not gone out yet. The clear is
  // committed before the publish, and a cleared row no longer looks expired, so re-reading the
  // table cannot recover a failed publish. VmsCfg also keeps a durable pending marker for every
  // cleared override and returns it on the next sweep, so a restart of this service replays the
  // announcement instead of losing it.
  private readonly Dictionary<string, ulong> _pendingNotify = new(StringComparer.Ordinal);
  private DateTime _lastNotifyUtc = DateTime.MinValue;

  protected override async Task ExecuteAsync(CancellationToken stoppingToken)
  {
    while (!stoppingToken.IsCancellationRequested)
    {
      try
      {
        await Task.Delay(Interval, stoppingToken);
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
    }
  }

  internal async Task TickAsync(CancellationToken ct)
  {
    var expired = await cfgClient.ExpireAlarmOverridesAsync(new Empty(), cancellationToken: ct);
    foreach (var pending in expired.Pending)
      _pendingNotify[pending.CameraId] = pending.Generation;

    if (_pendingNotify.Count == 0 || DateTime.UtcNow - _lastNotifyUtc < MinNotifyInterval)
      return;

    var batch = _pendingNotify.ToList();
    var notify = new NotifyCameraRuntimeChangedRequest();
    notify.CameraIds.AddRange(batch.Select(entry => entry.Key));
    var status = await cfgClient.NotifyCameraRuntimeChangedAsync(notify, cancellationToken: ct);
    if (!status.Success)
    {
      logger.LogWarning("Alarm override expiry notification failed, retrying shortly");
      return;
    }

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

    _lastNotifyUtc = DateTime.UtcNow;
    foreach (var (cameraId, generation) in batch)
    {
      // A newer expiry for the same camera advanced its generation; leave it for the next round.
      if (_pendingNotify.TryGetValue(cameraId, out var current) && current == generation)
        _pendingNotify.Remove(cameraId);
    }
  }
}
