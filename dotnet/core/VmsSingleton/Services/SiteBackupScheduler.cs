using System.Diagnostics;
using System.Text.Json;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using Vms.Cfg;

namespace VmsSingleton.Services;

public sealed record BackupTaskResult(bool Success, string BundlePath, string Error);

/// <summary>
/// Runs the local installer backup task. It is given only the installation root, installation id,
/// target directory and period key; it reads its own backup credentials, never through this
/// service or the web.
/// </summary>
public interface IBackupTaskRunner
{
  bool IsConfigured { get; }
  Task<BackupTaskResult> RunAsync(
    string targetPath, string periodKey, TimeSpan timeout, CancellationToken ct);
}

public sealed class ProcessBackupTaskRunner(ILogger<ProcessBackupTaskRunner> logger) : IBackupTaskRunner
{
  private static string? Command => Environment.GetEnvironmentVariable("TAVMS_BACKUP_COMMAND");
  private static string? Root => Environment.GetEnvironmentVariable("TAVMS_INSTALL_ROOT");
  private static string? InstallationId => Environment.GetEnvironmentVariable("TAVMS_INSTALLATION_ID");

  public bool IsConfigured =>
    !string.IsNullOrWhiteSpace(Command) &&
    !string.IsNullOrWhiteSpace(Root) &&
    !string.IsNullOrWhiteSpace(InstallationId);

  public async Task<BackupTaskResult> RunAsync(
    string targetPath, string periodKey, TimeSpan timeout, CancellationToken ct)
  {
    if (!IsConfigured)
      return new BackupTaskResult(false, "", "backup task is not configured (TAVMS_BACKUP_COMMAND/TAVMS_INSTALL_ROOT/TAVMS_INSTALLATION_ID)");

    var command = Command!.Trim();
    var psi = new ProcessStartInfo
    {
      RedirectStandardOutput = true,
      RedirectStandardError = true,
      UseShellExecute = false,
    };
    if (command.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
    {
      psi.FileName = "dotnet";
      psi.ArgumentList.Add(command);
    }
    else
    {
      psi.FileName = command;
    }
    foreach (var arg in new[]
             {
               "backup", "--root", Root!.Trim(), "--installation", InstallationId!.Trim(),
               "--target", targetPath, "--period", periodKey,
             })
      psi.ArgumentList.Add(arg);

    using var process = new Process { StartInfo = psi };
    try
    {
      process.Start();
    }
    catch (Exception ex)
    {
      logger.LogError(ex, "Starting backup task '{Command}' failed", command);
      return new BackupTaskResult(false, "", $"could not start backup task: {ex.Message}");
    }

    var stdoutTask = process.StandardOutput.ReadToEndAsync(ct);
    var stderrTask = process.StandardError.ReadToEndAsync(ct);
    using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
    timeoutCts.CancelAfter(timeout);
    try
    {
      await process.WaitForExitAsync(timeoutCts.Token);
    }
    catch (OperationCanceledException)
    {
      try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch (Exception) { }
      if (ct.IsCancellationRequested)
        return new BackupTaskResult(false, "", "backup task cancelled");
      return new BackupTaskResult(false, "", $"backup task did not finish within {timeout.TotalSeconds:0}s");
    }
    var stdout = (await stdoutTask).Trim();
    var stderr = (await stderrTask).Trim();
    if (process.ExitCode != 0)
    {
      var detail = string.IsNullOrWhiteSpace(stderr) ? stdout : stderr;
      return new BackupTaskResult(false, "", $"backup task exited with {process.ExitCode}: {Shorten(detail, 500)}");
    }
    try
    {
      using var doc = JsonDocument.Parse(stdout);
      var root = doc.RootElement;
      var ok = root.TryGetProperty("ok", out var okEl) && okEl.GetBoolean();
      var bundle = root.TryGetProperty("bundlePath", out var bundleEl) ? bundleEl.GetString() ?? "" : "";
      var error = root.TryGetProperty("error", out var errEl) ? errEl.GetString() ?? "" : "";
      return ok
        ? new BackupTaskResult(true, bundle, "")
        : new BackupTaskResult(false, "", string.IsNullOrWhiteSpace(error) ? "backup task reported failure" : error);
    }
    catch (JsonException)
    {
      return new BackupTaskResult(false, "", $"backup task output was not JSON: {Shorten(stdout, 200)}");
    }
  }

  private static string Shorten(string value, int max) =>
    value.Length <= max ? value : value[..max] + "…";
}

/// <summary>The VmsCfg control surface the scheduler uses; an interface so tests can drive it.</summary>
public interface IBackupControl
{
  Task<BackupSettingsState> GetSettingsAsync(CancellationToken ct);
  Task<BackupStatus> GetStatusAsync(CancellationToken ct);
  Task<BeginBackupPeriodResponse> BeginPeriodAsync(string periodKey, CancellationToken ct);
  Task<OperationStatus> CompletePeriodAsync(
    string periodKey, bool success, string bundlePath, string error, CancellationToken ct);
  Task<MaintenanceState> BeginMaintenanceAsync(uint timeoutSeconds, string reason, CancellationToken ct);
  Task<OperationStatus> EndMaintenanceAsync(string token, CancellationToken ct);
}

public sealed class CfgBackupControl(CfgService.CfgServiceClient cfg) : IBackupControl
{
  private static readonly TimeSpan CallTimeout = TimeSpan.FromSeconds(15);
  private static CallOptions Options(CancellationToken ct) =>
    new(deadline: DateTime.UtcNow.Add(CallTimeout), cancellationToken: ct);

  public async Task<BackupSettingsState> GetSettingsAsync(CancellationToken ct) =>
    await cfg.GetBackupSettingsAsync(new Empty(), Options(ct));
  public async Task<BackupStatus> GetStatusAsync(CancellationToken ct) =>
    await cfg.GetBackupStatusAsync(new Empty(), Options(ct));
  public async Task<BeginBackupPeriodResponse> BeginPeriodAsync(string periodKey, CancellationToken ct) =>
    await cfg.BeginBackupPeriodAsync(new BeginBackupPeriodRequest { PeriodKey = periodKey }, Options(ct));
  public async Task<OperationStatus> CompletePeriodAsync(
    string periodKey, bool success, string bundlePath, string error, CancellationToken ct) =>
    await cfg.CompleteBackupPeriodAsync(new CompleteBackupPeriodRequest
    {
      PeriodKey = periodKey, Success = success, BundlePath = bundlePath, Error = error,
    }, Options(ct));
  public async Task<MaintenanceState> BeginMaintenanceAsync(
    uint timeoutSeconds, string reason, CancellationToken ct) =>
    await cfg.BeginMaintenanceAsync(new BeginMaintenanceRequest
    {
      TimeoutSeconds = timeoutSeconds, Reason = reason,
    }, Options(ct));
  public async Task<OperationStatus> EndMaintenanceAsync(string token, CancellationToken ct) =>
    await cfg.EndMaintenanceAsync(new EndMaintenanceRequest { Token = token }, Options(ct));
}

/// <summary>
/// Drives scheduled Site backups once per period: claims the period in VmsCfg (so a retry or a
/// second process cannot make a second copy), pauses writes through the bounded maintenance
/// gate, runs the local backup task, lifts the pause in every outcome and records the result.
/// </summary>
public sealed class SiteBackupScheduler(
  IBackupControl control,
  IBackupTaskRunner runner,
  ILogger<SiteBackupScheduler> logger) : BackgroundService
{
  public const uint MaintenanceTimeoutSeconds = 300;
  private static readonly TimeSpan TaskReserve = TimeSpan.FromSeconds(20);
  private static readonly TimeSpan CallTimeout = TimeSpan.FromSeconds(15);

  internal static TimeSpan PollInterval =>
    TimeSpan.FromSeconds(int.TryParse(Environment.GetEnvironmentVariable("TAVMS_BACKUP_POLL_SECONDS"), out var s)
      ? Math.Clamp(s, 1, 3600)
      : 30);

  protected override async Task ExecuteAsync(CancellationToken stoppingToken)
  {
    var warned = false;
    while (!stoppingToken.IsCancellationRequested)
    {
      try
      {
        if (!runner.IsConfigured)
        {
          if (!warned)
          {
            logger.LogInformation("Scheduled Site backup is disabled: TAVMS_BACKUP_COMMAND is not configured");
            warned = true;
          }
        }
        else
        {
          await TickAsync(stoppingToken);
        }
      }
      catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
      {
        return;
      }
      catch (Exception ex)
      {
        logger.LogWarning(ex, "Site backup scheduler tick failed");
      }
      try { await Task.Delay(PollInterval, stoppingToken); }
      catch (OperationCanceledException) { return; }
    }
  }

  internal async Task TickAsync(CancellationToken ct)
  {
    using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
    cts.CancelAfter(CallTimeout);
    var settings = await control.GetSettingsAsync(cts.Token);
    if (!settings.Enabled || string.IsNullOrWhiteSpace(settings.TargetPath))
      return;

    cts.CancelAfter(CallTimeout);
    var status = await control.GetStatusAsync(cts.Token);
    var period = status.CurrentPeriodKey;
    if (period.Length == 0 || status.LastSuccessPeriodKey == period)
      return;

    cts.CancelAfter(CallTimeout);
    var claim = await control.BeginPeriodAsync(period, cts.Token);
    if (!claim.Claimed)
    {
      logger.LogDebug("Backup period {Period} not claimed: {Reason}", period, claim.Reason);
      return;
    }

    logger.LogInformation("Starting Site backup for period {Period} into {Target}", period, settings.TargetPath);
    string token;
    try
    {
      cts.CancelAfter(CallTimeout);
      var maintenance = await control.BeginMaintenanceAsync(
        MaintenanceTimeoutSeconds, $"site backup {period}", cts.Token);
      token = maintenance.Token;
    }
    catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
    {
      await CompleteAsync(period, false, "", $"maintenance pause could not be started: {ex.Message}", ct);
      return;
    }

    BackupTaskResult result;
    try
    {
      var taskTimeout = TimeSpan.FromSeconds(MaintenanceTimeoutSeconds) - TaskReserve;
      result = await runner.RunAsync(settings.TargetPath, period, taskTimeout, ct);
    }
    catch (OperationCanceledException) when (ct.IsCancellationRequested)
    {
      await TryEndMaintenanceAsync(token, CancellationToken.None);
      await CompleteAsync(period, false, "", "backup cancelled by shutdown", CancellationToken.None);
      return;
    }
    catch (Exception ex)
    {
      result = new BackupTaskResult(false, "", ex.Message);
    }

    await TryEndMaintenanceAsync(token, ct.IsCancellationRequested ? CancellationToken.None : ct);
    await CompleteAsync(period, result.Success, result.BundlePath, result.Error, ct);
  }

  private async Task TryEndMaintenanceAsync(string token, CancellationToken ct)
  {
    if (string.IsNullOrWhiteSpace(token))
      return;
    try
    {
      using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
      cts.CancelAfter(CallTimeout);
      var status = await control.EndMaintenanceAsync(token, cts.Token);
      if (!status.Success)
        logger.LogWarning("Ending maintenance pause returned: {Message}", status.Message);
    }
    catch (Exception ex)
    {
      // The pause is bounded and expires by itself; a missed end call must not hide the result.
      logger.LogWarning(ex, "Ending the maintenance pause failed; it will expire at its deadline");
    }
  }

  private async Task CompleteAsync(
    string period, bool success, string bundlePath, string error, CancellationToken ct)
  {
    try
    {
      using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
      cts.CancelAfter(CallTimeout);
      var status = await control.CompletePeriodAsync(period, success, bundlePath, error, cts.Token);
      if (!status.Success)
        logger.LogWarning("Recording backup result for {Period} failed: {Message}", period, status.Message);
    }
    catch (Exception ex)
    {
      logger.LogError(ex, "Recording backup result for period {Period} failed", period);
    }
  }
}
