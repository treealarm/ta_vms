namespace VmsAnalytics;

/// <summary>
/// The single debounce window shared by both sides of the worker contract:
/// <see cref="DetectionDebouncer"/> guards persisted detections with <see cref="Window"/>, and
/// <see cref="WatchReconciler"/> sends <see cref="Seconds"/> as
/// <c>WatchRequest.EventIntervalSec</c> so the worker selects candidate frames at the same cadence.
/// </summary>
public sealed record AnalyticsDebounceSettings(uint Seconds)
{
  public TimeSpan Window => TimeSpan.FromSeconds(Seconds);
}
