namespace VmsAnalyticsSingleton;

/// <summary>
/// The purge's view of the analytics watch set: whether a camera is still configured as watched,
/// and how to re-pull and stop watches so a permanently deleted camera can be cleaned safely.
/// </summary>
public interface IAnalyticsWatchStop
{
  /// <summary>True when the camera is still present in <see cref="AnalyticsWatchCache"/>.</summary>
  bool IsWatching(string cameraId);

  /// <summary>Re-pulls watches from VmsCfg and reconciles the workers (stopping ones that left).</summary>
  Task RefreshAndReconcileAsync(CancellationToken ct);

  /// <summary>Stops a watch still active on a worker even though it is absent from the cache.</summary>
  Task StopRemainingWatchAsync(string cameraId, CancellationToken ct);
}
