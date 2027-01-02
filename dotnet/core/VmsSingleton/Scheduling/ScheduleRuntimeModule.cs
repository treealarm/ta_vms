using Microsoft.Extensions.DependencyInjection;
using VmsLog;

namespace VmsSingleton.Scheduling;

/// <summary>
/// The local recording-schedule ticker, the alarm-override expiry sweep and the schedule-change
/// wake-up shared by every contour that owns cameras. One instance runs per runtime contour: a
/// Node runs its own copy against its local VmsCfg, the legacy shared contour keeps one copy for
/// the store, and a manifest Site runs none — each Node owns its own timer (plan 47e §1).
/// </summary>
public static class ScheduleRuntimeModule
{
  /// <summary>
  /// Whether this contour runs the local schedule runtime. A manifest Site only declares
  /// schedules; its Nodes evaluate and apply them. Legacy contours (no role, standalone, core)
  /// keep their single store-wide copy until plan 47i switches them over.
  /// </summary>
  public static bool EnabledForRole(string? role) =>
    !string.Equals((role ?? string.Empty).Trim(), "site", StringComparison.OrdinalIgnoreCase);

  public static IServiceCollection AddRecordingScheduleRuntime(this IServiceCollection services)
  {
    services.AddSingleton<ScheduleChangeSignal>();
    services.AddHostedService(sp => sp.GetRequiredService<ScheduleChangeSignal>());
    services.AddHostedService<RecordingScheduleService>();
    services.AddHostedService<AlarmOverrideExpiryService>();
    services.AddSingleton(sp => new ClockSyncMonitor(
      sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<ClockSyncMonitor>>(),
      sp.GetService<EntityStatePublisher>()));
    services.AddHostedService(sp => sp.GetRequiredService<ClockSyncMonitor>());
    return services;
  }
}
