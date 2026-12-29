using Microsoft.Extensions.Hosting;

namespace VmsCfg;

/// <summary>
/// Watches active maintenance pauses and records a lost VmsMap confirmation on the attempt so that
/// no success can be published for an export whose barrier was not held throughout.
/// </summary>
public sealed class BackupBarrierMonitor(
  SiteBackupService backup,
  ILogger<BackupBarrierMonitor> logger) : BackgroundService
{
  internal static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(500);

  protected override async Task ExecuteAsync(CancellationToken stoppingToken)
  {
    while (!stoppingToken.IsCancellationRequested)
    {
      try
      {
        await backup.MonitorOnceAsync(DateTime.UtcNow, stoppingToken);
      }
      catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
      {
        return;
      }
      catch (Exception ex)
      {
        logger.LogWarning(ex, "Backup barrier monitor tick failed");
      }
      try { await Task.Delay(PollInterval, stoppingToken); }
      catch (OperationCanceledException) { return; }
    }
  }
}
