using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using Vms.Cfg;

namespace VmsSingleton.Services;

public sealed record BackupTaskResult(bool Success, string BundlePath, string Error);

/// <summary>Executor states reported to VmsCfg/UI; the strings match the backup protocol.</summary>
public static class BackupExecutorStates
{
  public const string Unknown = "unknown";
  public const string Unsupported = "unsupported";
  public const string NotConfigured = "not_configured";
  public const string Ready = "ready";
  public const string Error = "error";

  public const string TargetNotConfigured = "not_configured";
  public const string TargetUnverified = "unverified";
  public const string TargetVerified = "verified";
  public const string TargetError = "error";
}

public sealed record BackupExecutorProbe(string State, string Detail);
public sealed record BackupTargetCheck(bool Ok, string Error);

/// <summary>
/// Runs the local installer backup task. It is given only the installation root, installation id,
/// target directory and period key; it reads its own backup credentials, never through this
/// service or the web.
/// </summary>
public interface IBackupTaskRunner
{
  BackupExecutorProbe Describe();
  Task<BackupTargetCheck> VerifyTargetAsync(string targetPath, CancellationToken ct);
  Task<BackupTaskResult> RunAsync(
    string targetPath, string periodKey, string attemptId, ulong barrierVersion,
    TimeSpan timeout, CancellationToken ct);
}

/// <summary>Node-side runner: the same local task command with --role node and no Site barrier
/// argument; the Node task proves consistency through its own owners' marks.</summary>
public interface INodeBackupTaskRunner : IBackupTaskRunner
{
  Task<BackupTargetCheck> VerifyNodeTargetAsync(string targetPath, CancellationToken ct);
  Task<BackupTaskResult> RunNodeAsync(
    string targetPath, string periodKey, string attemptId, TimeSpan timeout, CancellationToken ct);
}

public sealed class ProcessBackupTaskRunner(ILogger<ProcessBackupTaskRunner> logger) : IBackupTaskRunner, INodeBackupTaskRunner
{
  private static readonly TimeSpan VerifyTimeout = TimeSpan.FromSeconds(15);

  private static string? Command => Environment.GetEnvironmentVariable("TAVMS_BACKUP_COMMAND")?.Trim();
  private static string? Root => Environment.GetEnvironmentVariable("TAVMS_INSTALL_ROOT")?.Trim();
  private static string? InstallationId => Environment.GetEnvironmentVariable("TAVMS_INSTALLATION_ID")?.Trim();

  public BackupExecutorProbe Describe()
  {
    var command = Command;
    var root = Root;
    var installation = InstallationId;
    if (string.IsNullOrWhiteSpace(command) && string.IsNullOrWhiteSpace(root) && string.IsNullOrWhiteSpace(installation))
      return new BackupExecutorProbe(BackupExecutorStates.Unsupported,
        "this installation does not provide the local backup task (TAVMS_BACKUP_COMMAND, TAVMS_INSTALL_ROOT and TAVMS_INSTALLATION_ID are not set)");
    var missing = new List<string>();
    if (string.IsNullOrWhiteSpace(command)) missing.Add("TAVMS_BACKUP_COMMAND");
    if (string.IsNullOrWhiteSpace(root)) missing.Add("TAVMS_INSTALL_ROOT");
    if (string.IsNullOrWhiteSpace(installation)) missing.Add("TAVMS_INSTALLATION_ID");
    if (missing.Count > 0)
      return new BackupExecutorProbe(BackupExecutorStates.NotConfigured,
        $"missing {string.Join(", ", missing)}");
    if (Path.IsPathRooted(command!) && !File.Exists(command))
      return new BackupExecutorProbe(BackupExecutorStates.Error,
        $"backup command '{command}' does not exist");
    if (command!.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) && !File.Exists(command))
      return new BackupExecutorProbe(BackupExecutorStates.Error,
        $"backup task assembly '{command}' does not exist");
    return new BackupExecutorProbe(BackupExecutorStates.Ready, "");
  }

  public Task<BackupTargetCheck> VerifyTargetAsync(string targetPath, CancellationToken ct) =>
    VerifyTargetCoreAsync(targetPath, "site", ct);

  public Task<BackupTargetCheck> VerifyNodeTargetAsync(string targetPath, CancellationToken ct) =>
    VerifyTargetCoreAsync(targetPath, "node", ct);

  private async Task<BackupTargetCheck> VerifyTargetCoreAsync(
    string targetPath, string role, CancellationToken ct)
  {
    var probe = Describe();
    if (probe.State != BackupExecutorStates.Ready)
      return new BackupTargetCheck(false, probe.Detail);
    string[] arguments = role == "node"
      ? [ "verify-target", "--root", Root!, "--installation", InstallationId!, "--target", targetPath, "--role", "node" ]
      : [ "verify-target", "--root", Root!, "--installation", InstallationId!, "--target", targetPath ];
    var outcome = await RunProcessAsync(arguments, VerifyTimeout, ct);
    if (outcome.StartError is not null)
      return new BackupTargetCheck(false, outcome.StartError);
    if (outcome.TimedOut)
      return new BackupTargetCheck(false, $"verify-target did not finish within {VerifyTimeout.TotalSeconds:0}s");
    if (outcome.Cancelled)
      return new BackupTargetCheck(false, "verify-target cancelled");
    var parsed = TryParseResult(outcome.Stdout, out var ok, out var error);
    if (parsed && !ok)
      return new BackupTargetCheck(false, string.IsNullOrWhiteSpace(error) ? "backup target verification failed" : error);
    if (outcome.ExitCode != 0 || !parsed)
    {
      var detail = string.IsNullOrWhiteSpace(outcome.Stderr) ? outcome.Stdout : outcome.Stderr;
      return new BackupTargetCheck(false,
        $"verify-target exited with {outcome.ExitCode}: {Shorten(detail.Trim(), 500)}");
    }
    return new BackupTargetCheck(true, "");
  }

  public Task<BackupTaskResult> RunAsync(
    string targetPath, string periodKey, string attemptId, ulong barrierVersion,
    TimeSpan timeout, CancellationToken ct) =>
    RunCoreAsync(
      [ "backup", "--root", Root!, "--installation", InstallationId!, "--target", targetPath,
        "--period", periodKey, "--attempt", attemptId, "--barrier-version",
        barrierVersion.ToString(System.Globalization.CultureInfo.InvariantCulture) ],
      timeout, ct);

  public Task<BackupTaskResult> RunNodeAsync(
    string targetPath, string periodKey, string attemptId, TimeSpan timeout, CancellationToken ct) =>
    RunCoreAsync(
      [ "backup", "--root", Root!, "--installation", InstallationId!, "--target", targetPath,
        "--period", periodKey, "--attempt", attemptId, "--role", "node" ],
      timeout, ct);

  private async Task<BackupTaskResult> RunCoreAsync(
    IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken ct)
  {
    var probe = Describe();
    if (probe.State != BackupExecutorStates.Ready)
      return new BackupTaskResult(false, "", $"backup task is not configured: {probe.Detail}");

    var outcome = await RunProcessAsync(arguments, timeout, ct);
    if (outcome.StartError is not null)
    {
      logger.LogError("Starting backup task failed: {Error}", outcome.StartError);
      return new BackupTaskResult(false, "", $"could not start backup task: {outcome.StartError}");
    }
    if (outcome.TimedOut)
      return new BackupTaskResult(false, "", $"backup task did not finish within {timeout.TotalSeconds:0}s");
    if (outcome.Cancelled)
      return new BackupTaskResult(false, "", "backup task cancelled");
    if (outcome.ExitCode != 0)
    {
      // A task that reports its refusal as the one JSON result line still carries the clear
      // reason; only a process that died without JSON falls back to its raw stderr/stdout.
      if (TryParseResult(outcome.Stdout, out _, out var reportedError, out _) &&
          !string.IsNullOrWhiteSpace(reportedError))
        return new BackupTaskResult(false, "", reportedError);
      var detail = string.IsNullOrWhiteSpace(outcome.Stderr) ? outcome.Stdout : outcome.Stderr;
      return new BackupTaskResult(false, "", $"backup task exited with {outcome.ExitCode}: {Shorten(detail.Trim(), 500)}");
    }
    if (!TryParseResult(outcome.Stdout, out var ok, out var error, out var bundle))
      return new BackupTaskResult(false, "", $"backup task output was not JSON: {Shorten(outcome.Stdout.Trim(), 200)}");
    return ok
      ? new BackupTaskResult(true, bundle ?? "", "")
      : new BackupTaskResult(false, "", string.IsNullOrWhiteSpace(error) ? "backup task reported failure" : error);
  }

  private static bool TryParseResult(string stdout, out bool ok, out string error, out string? bundle)
  {
    ok = false;
    error = "";
    bundle = null;
    try
    {
      using var doc = JsonDocument.Parse(stdout.Trim());
      var root = doc.RootElement;
      ok = root.TryGetProperty("ok", out var okEl) && okEl.GetBoolean();
      bundle = root.TryGetProperty("bundlePath", out var bundleEl) ? bundleEl.GetString() ?? "" : "";
      error = root.TryGetProperty("error", out var errEl) ? errEl.GetString() ?? "" : "";
      return true;
    }
    catch (JsonException)
    {
      return false;
    }
  }

  private static bool TryParseResult(string stdout, out bool ok, out string error) =>
    TryParseResult(stdout, out ok, out error, out _);

  private sealed record ProcessOutcome(
    int ExitCode, string Stdout, string Stderr, string? StartError, bool TimedOut, bool Cancelled);

  private static async Task<ProcessOutcome> RunProcessAsync(
    IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken ct)
  {
    var command = Command!;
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
    foreach (var arg in arguments)
      psi.ArgumentList.Add(arg);

    using var process = new Process { StartInfo = psi };
    try
    {
      process.Start();
    }
    catch (Exception ex)
    {
      return new ProcessOutcome(-1, "", "", ex.Message, false, false);
    }

    var stdoutTask = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
    var stderrTask = process.StandardError.ReadToEndAsync(CancellationToken.None);
    using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
    timeoutCts.CancelAfter(timeout);
    try
    {
      await process.WaitForExitAsync(timeoutCts.Token);
    }
    catch (OperationCanceledException)
    {
      try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch (Exception) { }
      return new ProcessOutcome(-1, "", "", null, !ct.IsCancellationRequested, ct.IsCancellationRequested);
    }
    var stdout = await stdoutTask;
    var stderr = await stderrTask;
    return new ProcessOutcome(process.ExitCode, stdout, stderr, null, false, false);
  }

  private static string Shorten(string value, int max) =>
    value.Length <= max ? value : value[..max] + "…";
}

/// <summary>The VmsCfg control surface the scheduler uses; an interface so tests can drive it.</summary>
public interface IBackupControl
{
  Task<BackupSettingsState> GetSettingsAsync(CancellationToken ct);
  Task<BackupStatus> GetStatusAsync(CancellationToken ct);
  Task<BeginBackupPeriodResponse> BeginPeriodAsync(string periodKey, string attemptId, CancellationToken ct);
  Task<OperationStatus> CompletePeriodAsync(
    string periodKey, string attemptId, bool success, string bundlePath, string error, CancellationToken ct);
  Task<MaintenanceState> BeginMaintenanceAsync(
    uint timeoutSeconds, string reason, string attemptId, CancellationToken ct);
  Task<OperationStatus> EndMaintenanceAsync(string token, ulong version, CancellationToken ct);
  Task<MaintenanceState> GetMaintenanceAsync(CancellationToken ct);
  Task<OperationStatus> ReportExecutorAsync(BackupExecutorReport report, CancellationToken ct);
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
  public async Task<BeginBackupPeriodResponse> BeginPeriodAsync(
    string periodKey, string attemptId, CancellationToken ct) =>
    await cfg.BeginBackupPeriodAsync(new BeginBackupPeriodRequest
    {
      PeriodKey = periodKey, AttemptId = attemptId,
    }, Options(ct));
  public async Task<OperationStatus> CompletePeriodAsync(
    string periodKey, string attemptId, bool success, string bundlePath, string error, CancellationToken ct) =>
    await cfg.CompleteBackupPeriodAsync(new CompleteBackupPeriodRequest
    {
      PeriodKey = periodKey, AttemptId = attemptId, Success = success,
      BundlePath = bundlePath, Error = error,
    }, Options(ct));
  public async Task<MaintenanceState> BeginMaintenanceAsync(
    uint timeoutSeconds, string reason, string attemptId, CancellationToken ct) =>
    await cfg.BeginMaintenanceAsync(new BeginMaintenanceRequest
    {
      TimeoutSeconds = timeoutSeconds, Reason = reason, AttemptId = attemptId,
    }, Options(ct));
  public async Task<OperationStatus> EndMaintenanceAsync(string token, ulong version, CancellationToken ct) =>
    await cfg.EndMaintenanceAsync(new EndMaintenanceRequest
    {
      Token = token, Version = version,
    }, Options(ct));
  public async Task<MaintenanceState> GetMaintenanceAsync(CancellationToken ct) =>
    await cfg.GetMaintenanceAsync(new Empty(), Options(ct));
  public async Task<OperationStatus> ReportExecutorAsync(BackupExecutorReport report, CancellationToken ct) =>
    await cfg.ReportBackupExecutorAsync(report, Options(ct));
}

/// <summary>
/// Drives scheduled Site backups once per period: reports the real executor/target readiness,
/// verifies the target through the local task, claims the period under a client-generated attempt
/// id, pauses writes through the confirmed maintenance barrier, runs the local backup task under
/// the barrier monitor, lifts the pause with an independent cleanup token and records the result
/// tied to the attempt.
/// </summary>
public sealed class SiteBackupScheduler(
  IBackupControl control,
  IBackupTaskRunner runner,
  ILogger<SiteBackupScheduler> logger) : BackgroundService
{
  public const uint MaintenanceTimeoutSeconds = 300;
  private static readonly TimeSpan TaskReserve = TimeSpan.FromSeconds(20);
  private static readonly TimeSpan CallTimeout = TimeSpan.FromSeconds(15);
  private static readonly TimeSpan CleanupTimeout = TimeSpan.FromSeconds(20);

  internal TimeSpan BarrierPollInterval { get; set; } = TimeSpan.FromSeconds(1);
  internal TimeSpan FailureBackoffBase { get; set; } = TimeSpan.FromMinutes(5);
  internal TimeSpan FailureBackoffMax { get; set; } = TimeSpan.FromHours(1);
  internal Func<DateTime> UtcNow { get; set; } = () => DateTime.UtcNow;

  private sealed class BackoffState
  {
    public int Failures { get; init; }
    public DateTime RetryAfter { get; init; }
  }

  private readonly ConcurrentDictionary<string, BackoffState> _backoff = new(StringComparer.Ordinal);

  private sealed class AttemptState
  {
    public required string AttemptId { get; init; }
    public bool TaskCompleted;
    public bool Success;
    public string BundlePath = "";
    public string Error = "";
  }

  private readonly ConcurrentDictionary<string, AttemptState> _attempts = new(StringComparer.Ordinal);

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
        var probe = runner.Describe();
        await ReportExecutorAsync(probe, null, CancellationToken.None);
        if (probe.State != BackupExecutorStates.Ready)
        {
          if (!warned)
          {
            logger.LogInformation("Scheduled Site backup is not available ({State}): {Detail}",
              probe.State, probe.Detail);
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
    var probe = runner.Describe();
    await ReportExecutorAsync(probe, null, ct);

    using var callCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
    callCts.CancelAfter(CallTimeout);
    var settings = await control.GetSettingsAsync(callCts.Token);
    if (!settings.Enabled || string.IsNullOrWhiteSpace(settings.TargetPath))
      return;
    var targetPath = settings.TargetPath;

    callCts.CancelAfter(CallTimeout);
    var status = await control.GetStatusAsync(callCts.Token);
    var period = status.CurrentPeriodKey;
    if (period.Length == 0 || status.LastSuccessPeriodKey == period)
    {
      _attempts.TryRemove(period, out _);
      ClearBackoff(period);
      return;
    }

    // A finished attempt whose result could not be recorded yet is only recorded again.
    if (_attempts.TryGetValue(period, out var pending) && pending.TaskCompleted)
    {
      await RecordResultAsync(period, pending, CancellationToken.None);
      return;
    }

    // A prolonged failure must not open a new maintenance pause every tick: the next attempt
    // waits for an exponential backoff that is capped at FailureBackoffMax.
    if (_backoff.TryGetValue(period, out var backoff) && UtcNow() < backoff.RetryAfter)
    {
      logger.LogDebug("Backup period {Period} is in failure backoff until {RetryAfter:O}",
        period, backoff.RetryAfter);
      return;
    }

    // Real availability of the target, checked by the task itself before claiming or running.
    BackupTargetCheck check;
    try
    {
      using var verifyCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
      verifyCts.CancelAfter(CallTimeout);
      check = await runner.VerifyTargetAsync(targetPath, verifyCts.Token);
    }
    catch (OperationCanceledException) when (ct.IsCancellationRequested)
    {
      throw;
    }
    catch (Exception ex)
    {
      check = new BackupTargetCheck(false, ex.Message);
    }
    await ReportExecutorAsync(probe, new TargetReport(targetPath, check), ct);
    if (probe.State != BackupExecutorStates.Ready || !check.Ok)
    {
      logger.LogWarning(
        "Site backup for period {Period} is not started: executor is {State}, target '{Target}' check failed: {Error}",
        period, probe.State, targetPath, check.Error);
      return;
    }

    if (!_attempts.TryGetValue(period, out var attempt))
    {
      attempt = new AttemptState { AttemptId = Guid.NewGuid().ToString() };
      _attempts[period] = attempt;
    }

    BeginBackupPeriodResponse claim;
    try
    {
      using var claimCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
      claimCts.CancelAfter(CallTimeout);
      claim = await control.BeginPeriodAsync(period, attempt.AttemptId, claimCts.Token);
    }
    catch (OperationCanceledException) when (ct.IsCancellationRequested)
    {
      throw;
    }
    catch (Exception ex)
    {
      // Keep the attempt id: the next tick retries the claim idempotently.
      logger.LogWarning(ex, "Claiming backup period {Period} attempt {Attempt} failed", period, attempt.AttemptId);
      return;
    }
    if (!claim.Claimed)
    {
      _attempts.TryRemove(period, out _);
      logger.LogDebug("Backup period {Period} not claimed: {Reason}", period, claim.Reason);
      return;
    }

    logger.LogInformation(
      "Starting Site backup for period {Period} attempt {Attempt} into {Target}",
      period, attempt.AttemptId, targetPath);

    MaintenanceState maintenance;
    try
    {
      using var beginCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
      beginCts.CancelAfter(CallTimeout);
      maintenance = await control.BeginMaintenanceAsync(
        MaintenanceTimeoutSeconds, $"site backup {period}", attempt.AttemptId, beginCts.Token);
    }
    catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
    {
      attempt.TaskCompleted = true;
      attempt.Success = false;
      attempt.Error = $"maintenance pause could not be started: {ex.Message}";
      await RecordResultAsync(period, attempt, CancellationToken.None);
      return;
    }
    catch (OperationCanceledException)
    {
      attempt.TaskCompleted = true;
      attempt.Success = false;
      attempt.Error = "backup cancelled by shutdown while preparing the barrier";
      await RecordResultAsync(period, attempt, CancellationToken.None);
      return;
    }
    if (!maintenance.Active || !maintenance.Confirmed)
    {
      attempt.TaskCompleted = true;
      attempt.Success = false;
      attempt.Error = "maintenance barrier was not confirmed";
      await RecordResultAsync(period, attempt, CancellationToken.None);
      return;
    }

    var expiresAtUtc = maintenance.ExpiresAt.ToDateTime();
    var remaining = expiresAtUtc - DateTime.UtcNow;
    var taskTimeout = remaining - TaskReserve;
    if (taskTimeout <= TimeSpan.Zero)
    {
      attempt.TaskCompleted = true;
      attempt.Success = false;
      attempt.Error = "maintenance pause is too short for the backup task";
      await FinishAttemptAsync(period, attempt, maintenance, CancellationToken.None);
      return;
    }

    var confirmationLost = false;
    string? targetProblem = null;
    BackupTaskResult result;
    using (var runCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
    using (var monitorCts = CancellationTokenSource.CreateLinkedTokenSource(runCts.Token))
    {
      var monitorTask = MonitorBarrierAsync(maintenance, attempt.AttemptId, runCts, monitorCts.Token,
        () => confirmationLost = true);
      try
      {
        result = await runner.RunAsync(
          targetPath, period, attempt.AttemptId, maintenance.Version, taskTimeout, runCts.Token);
      }
      catch (OperationCanceledException) when (ct.IsCancellationRequested)
      {
        result = new BackupTaskResult(false, "", "backup cancelled by shutdown");
      }
      catch (OperationCanceledException) when (runCts.IsCancellationRequested)
      {
        result = new BackupTaskResult(false, "", "backup task was aborted");
      }
      catch (Exception ex)
      {
        result = new BackupTaskResult(false, "", ex.Message);
      }
      finally
      {
        monitorCts.Cancel();
        try { await monitorTask; } catch (Exception) { }
      }
    }

    if (!confirmationLost && result.Success)
    {
      // Final barrier check before claiming success: the pause must still be active, confirmed
      // and tied to this attempt.
      try
      {
        using var checkCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        checkCts.CancelAfter(CallTimeout);
        var state = await control.GetMaintenanceAsync(checkCts.Token);
        if (!state.Active || state.ConfirmationLost || !state.Confirmed
            || state.Version != maintenance.Version
            || !string.Equals(state.AttemptId, attempt.AttemptId, StringComparison.OrdinalIgnoreCase))
        {
          confirmationLost = true;
        }
      }
      catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
      {
        confirmationLost = true;
        logger.LogWarning(ex, "Final barrier verification for period {Period} failed", period);
      }
      catch (OperationCanceledException)
      {
        confirmationLost = true;
      }
      // The target path must still be the one the export was verified for and run into.
      if (!confirmationLost)
      {
        try
        {
          using var settingsCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
          settingsCts.CancelAfter(CallTimeout);
          var current = await control.GetSettingsAsync(settingsCts.Token);
          if (!string.Equals(current.TargetPath, targetPath, StringComparison.Ordinal))
          {
            targetProblem =
              $"backup target changed from '{targetPath}' to '{current.TargetPath}' during the run; the export is not accepted";
            logger.LogWarning(
              "Backup target for period {Period} changed during the run; refusing success", period);
          }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
          targetProblem = $"backup target could not be re-verified after the run: {ex.Message}";
          logger.LogWarning(ex, "Re-checking the backup target for period {Period} failed", period);
        }
        catch (OperationCanceledException)
        {
          targetProblem = "backup target could not be re-verified after the run: cancelled";
        }
      }
    }

    attempt.TaskCompleted = true;
    if (confirmationLost)
    {
      attempt.Success = false;
      attempt.Error = result.Success
        ? "maintenance barrier confirmation was lost during export; the export is not accepted"
        : $"{result.Error}; maintenance barrier confirmation was lost during export";
    }
    else if (targetProblem is not null)
    {
      attempt.Success = false;
      attempt.Error = result.Success ? targetProblem : $"{result.Error}; {targetProblem}";
    }
    else
    {
      attempt.Success = result.Success;
      attempt.BundlePath = result.BundlePath;
      attempt.Error = result.Error;
    }

    await FinishAttemptAsync(period, attempt, maintenance, ct);
  }

  private async Task MonitorBarrierAsync(
    MaintenanceState maintenance, string attemptId,
    CancellationTokenSource runCts, CancellationToken monitorToken, Action onLost)
  {
    while (!monitorToken.IsCancellationRequested)
    {
      try
      {
        await Task.Delay(BarrierPollInterval, monitorToken);
      }
      catch (OperationCanceledException)
      {
        return;
      }
      try
      {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(monitorToken);
        cts.CancelAfter(CallTimeout);
        var state = await control.GetMaintenanceAsync(cts.Token);
        var intact = state.Active && state.Confirmed && !state.ConfirmationLost
          && state.Version == maintenance.Version
          && string.Equals(state.AttemptId, attemptId, StringComparison.OrdinalIgnoreCase);
        if (!intact)
        {
          logger.LogError(
            "Backup barrier for attempt {Attempt} was lost during export; aborting the task", attemptId);
          onLost();
          runCts.Cancel();
          return;
        }
      }
      catch (OperationCanceledException) when (monitorToken.IsCancellationRequested)
      {
        return;
      }
      catch (Exception ex)
      {
        // A transient read failure is retried; the pause holds a bounded deadline and VmsCfg's own
        // monitor records a lost confirmation.
        logger.LogDebug(ex, "Polling the backup barrier failed");
      }
    }
  }

  private async Task FinishAttemptAsync(
    string period, AttemptState attempt, MaintenanceState maintenance, CancellationToken ct)
  {
    // Lifting the pause uses an independent bounded token: a shutdown or a caller cancellation
    // must not leave the pause behind, and a failure to lift it after a confirmed slice does not
    // turn a valid export into a lost confirmation.
    try
    {
      using var endCts = new CancellationTokenSource(CleanupTimeout);
      var ended = await control.EndMaintenanceAsync(maintenance.Token, maintenance.Version, endCts.Token);
      if (!ended.Success)
        logger.LogWarning("Ending maintenance pause returned: {Message}", ended.Message);
    }
    catch (Exception ex)
    {
      logger.LogWarning(ex, "Ending the maintenance pause failed; it will expire at its deadline");
    }
    await RecordResultAsync(period, attempt, CancellationToken.None);
  }

  private async Task RecordResultAsync(string period, AttemptState attempt, CancellationToken ct)
  {
    try
    {
      using var cts = new CancellationTokenSource(CleanupTimeout);
      var status = await control.CompletePeriodAsync(
        period, attempt.AttemptId, attempt.Success, attempt.BundlePath, attempt.Error, cts.Token);
      if (status.Success)
      {
        if (attempt.Success) ClearBackoff(period);
        else NoteFailure(period);
        _attempts.TryRemove(period, out _);
        return;
      }
      // A definitive refusal is not retried forever; a lost response is retried next tick.
      logger.LogWarning("Recording backup result for {Period} attempt {Attempt} failed: {Message}",
        period, attempt.AttemptId, status.Message);
      if (!attempt.Success) NoteFailure(period);
      _attempts.TryRemove(period, out _);
    }
    catch (Exception ex)
    {
      logger.LogError(ex, "Recording backup result for period {Period} attempt {Attempt} failed",
        period, attempt.AttemptId);
    }
  }

  private void NoteFailure(string period)
  {
    var now = UtcNow();
    var state = _backoff.AddOrUpdate(period,
      _ => new BackoffState { Failures = 1, RetryAfter = now + FailureBackoffBase },
      (_, previous) =>
      {
        var failures = previous.Failures + 1;
        var multiplier = Math.Pow(2, Math.Min(failures - 1, 20));
        var ticks = Math.Min(FailureBackoffMax.Ticks, (long)(FailureBackoffBase.Ticks * multiplier));
        return new BackoffState { Failures = failures, RetryAfter = now + TimeSpan.FromTicks(ticks) };
      });
    logger.LogWarning(
      "Site backup for period {Period} failed; next attempt is delayed until {RetryAfter:O} (failure {Failures})",
      period, state.RetryAfter, state.Failures);
  }

  private void ClearBackoff(string period) => _backoff.TryRemove(period, out _);

  private sealed record TargetReport(string Path, BackupTargetCheck Check);

  private async Task ReportExecutorAsync(
    BackupExecutorProbe probe, TargetReport? target, CancellationToken ct)
  {
    try
    {
      using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
      cts.CancelAfter(CallTimeout);
      var report = new BackupExecutorReport
      {
        State = probe.State,
        Detail = probe.Detail,
        CheckedAt = Timestamp.FromDateTime(DateTime.UtcNow),
      };
      if (target is not null)
      {
        report.TargetPath = target.Path;
        report.TargetState = probe.State == BackupExecutorStates.Ready
          ? target.Check.Ok ? BackupExecutorStates.TargetVerified : BackupExecutorStates.TargetError
          : BackupExecutorStates.TargetUnverified;
        report.TargetDetail = probe.State == BackupExecutorStates.Ready
          ? target.Check.Error
          : probe.Detail;
      }
      await control.ReportExecutorAsync(report, cts.Token);
    }
    catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
    {
      logger.LogDebug(ex, "Reporting backup executor status failed");
    }
  }
}
