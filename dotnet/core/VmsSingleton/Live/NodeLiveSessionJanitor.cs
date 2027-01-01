using Microsoft.Extensions.Hosting;

namespace VmsSingleton.Live;

/// <summary>
/// Node-side close timer (plan 47g §4). Runs only in a Node's VmsSingleton and sweeps the local
/// VmsCfg live-session leases: leases whose 30 s heartbeat stopped expire after 55 s and are closed no later than 60 s
/// at their stored source Location; unconfirmed closes are retried until MediaMTX confirms them.
/// Restart recovery comes for free because every lease is durable in the Node's own ta_cfg.
/// </summary>
public sealed class NodeLiveSessionJanitor(
  ILiveSessionExecutor executor,
  TimeProvider? time = null,
  ILogger<NodeLiveSessionJanitor>? logger = null) : BackgroundService
{
  private static readonly TimeSpan DefaultSweepInterval = TimeSpan.FromSeconds(5);

  private readonly TimeSpan _interval = ParseInterval();
  private readonly ILogger<NodeLiveSessionJanitor>? _logger = logger;

  protected override async Task ExecuteAsync(CancellationToken stoppingToken)
  {
    while (!stoppingToken.IsCancellationRequested)
    {
      try
      {
        await executor.SweepAsync(stoppingToken);
      }
      catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
      {
        return;
      }
      catch (Exception ex)
      {
        _logger?.LogWarning(ex, "Live session sweep failed");
      }
      try
      {
        await Task.Delay(_interval, time ?? TimeProvider.System, stoppingToken);
      }
      catch (OperationCanceledException)
      {
        return;
      }
    }
  }

  private static TimeSpan ParseInterval()
  {
    var raw = Environment.GetEnvironmentVariable("VMS_LIVE_SESSION_SWEEP_MS");
    if (string.IsNullOrWhiteSpace(raw))
      return DefaultSweepInterval;
    return int.TryParse(raw, out var ms) && ms >= 100 && ms <= 600_000
      ? TimeSpan.FromMilliseconds(ms)
      : DefaultSweepInterval;
  }
}
