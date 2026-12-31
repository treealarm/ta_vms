using System.Collections.Concurrent;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using Vms.Cfg;

namespace VmsSingleton.Services;

/// <summary>
/// Drives scheduled backups on a Node without waiting for Site (plan 47d §3). The schedule and
/// target come from the local VmsCfg's backup_settings, materialized from the applied Site
/// artifact; this service verifies the target with the local installer task, reports executor and
/// target state to that local VmsCfg, claims the UTC-aligned period under a client-generated
/// attempt id, runs the local task with --role node (owner-mark consistency, no Site pause) and
/// records the result. A failure backs off exponentially before opening another attempt.
/// </summary>
public sealed class NodeBackupScheduler(
  CfgService.CfgServiceClient cfg,
  INodeBackupTaskRunner runner,
  ILogger<NodeBackupScheduler> logger) : BackgroundService
{
  private static readonly TimeSpan CallTimeout = TimeSpan.FromSeconds(15);
  internal TimeSpan RunTimeout { get; set; } = TimeSpan.FromMinutes(10);
  internal TimeSpan FailureBackoffBase { get; set; } = TimeSpan.FromMinutes(5);
  internal TimeSpan FailureBackoffMax { get; set; } = TimeSpan.FromHours(1);
  internal Func<DateTime> UtcNow { get; set; } = () => DateTime.UtcNow;

  private sealed class BackoffState
  {
    public int Failures { get; init; }
    public DateTime RetryAfter { get; init; }
  }

  private readonly ConcurrentDictionary<string, BackoffState> _backoff = new(StringComparer.Ordinal);
  private readonly SemaphoreSlim _tickGate = new(1, 1);

  internal static TimeSpan PollInterval =>
    TimeSpan.FromSeconds(int.TryParse(Environment.GetEnvironmentVariable("TAVMS_BACKUP_POLL_SECONDS"), out var s)
      ? Math.Clamp(s, 1, 3600)
      : 30);

  internal static string PeriodKeyFor(DateTime utcNow, int periodDays)
  {
    var days = (int)Math.Floor(
      (DateTime.SpecifyKind(utcNow, DateTimeKind.Utc).Date - DateTime.UnixEpoch).TotalDays);
    return $"p{periodDays}-{days / Math.Max(1, periodDays)}";
  }

  private static CallOptions Options(CancellationToken ct) => new(
    cancellationToken: ct,
    deadline: DateTime.UtcNow.Add(CallTimeout));

  protected override async Task ExecuteAsync(CancellationToken stoppingToken)
  {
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
        logger.LogWarning(ex, "Node backup scheduler tick failed");
      }
      try
      {
        await Task.Delay(PollInterval, stoppingToken);
      }
      catch (OperationCanceledException)
      {
        return;
      }
    }
  }

  internal async Task TickAsync(CancellationToken ct)
  {
    if (!await _tickGate.WaitAsync(0, ct))
      return;
    try
    {
      var probe = runner.Describe();
      var settings = await cfg.GetBackupSettingsAsync(new Empty(), Options(ct));
      var target = (settings.TargetPath ?? string.Empty).Trim();
      var targetState = target.Length == 0
        ? BackupExecutorStates.TargetNotConfigured
        : BackupExecutorStates.TargetUnverified;
      var targetDetail = string.Empty;
      if (probe.State == BackupExecutorStates.Ready && target.Length > 0)
      {
        var check = await runner.VerifyNodeTargetAsync(target, ct);
        targetState = check.Ok
          ? BackupExecutorStates.TargetVerified
          : BackupExecutorStates.TargetError;
        targetDetail = check.Ok ? string.Empty : check.Error;
      }
      await ReportExecutorAsync(probe, target, targetState, targetDetail, ct);

      if (probe.State != BackupExecutorStates.Ready || !settings.Enabled ||
          target.Length == 0 || targetState != BackupExecutorStates.TargetVerified)
      {
        return;
      }

      var periodKey = PeriodKeyFor(UtcNow(), settings.PeriodDays);
      if (_backoff.TryGetValue(periodKey, out var backoff) && UtcNow() < backoff.RetryAfter)
        return;

      var attemptId = Guid.NewGuid().ToString();
      var claim = await cfg.BeginBackupPeriodAsync(new BeginBackupPeriodRequest
      {
        PeriodKey = periodKey,
        AttemptId = attemptId,
      }, Options(ct));
      if (!claim.Claimed)
      {
        logger.LogDebug("Node backup period '{Period}' not claimed: {Reason}", periodKey, claim.Reason);
        return;
      }

      var result = await runner.RunNodeAsync(target, periodKey, attemptId, RunTimeout, ct);
      var complete = await cfg.CompleteNodeBackupPeriodAsync(new CompleteBackupPeriodRequest
      {
        PeriodKey = periodKey,
        AttemptId = attemptId,
        Success = result.Success,
        BundlePath = result.BundlePath,
        Error = result.Error,
      }, Options(ct));
      if (!complete.Success)
      {
        logger.LogWarning(
          "Node backup result for period '{Period}' attempt '{Attempt}' was not recorded: {Message}",
          periodKey, attemptId, complete.Message);
      }
      if (result.Success)
      {
        _backoff.TryRemove(periodKey, out _);
        logger.LogInformation(
          "Node backup period '{Period}' succeeded: {Bundle}", periodKey, result.BundlePath);
      }
      else
      {
        NoteFailure(periodKey);
        logger.LogWarning(
          "Node backup period '{Period}' failed: {Error}", periodKey, result.Error);
      }
    }
    finally
    {
      _tickGate.Release();
    }
  }

  private async Task ReportExecutorAsync(
    BackupExecutorProbe probe, string targetPath, string targetState, string targetDetail,
    CancellationToken ct)
  {
    try
    {
      await cfg.ReportBackupExecutorAsync(new BackupExecutorReport
      {
        State = probe.State,
        Detail = probe.Detail,
        TargetPath = targetPath,
        TargetState = targetState,
        TargetDetail = targetDetail,
        CheckedAt = Timestamp.FromDateTime(DateTime.SpecifyKind(UtcNow(), DateTimeKind.Utc)),
      }, Options(ct));
    }
    catch (RpcException ex)
    {
      logger.LogDebug("Reporting Node backup executor state failed: {Error}", ex.Message);
    }
  }

  private void NoteFailure(string periodKey)
  {
    var failures = _backoff.TryGetValue(periodKey, out var current) ? current.Failures + 1 : 1;
    var exponent = Math.Min(failures - 1, 10);
    var delay = TimeSpan.FromMilliseconds(Math.Min(
      FailureBackoffMax.TotalMilliseconds,
      FailureBackoffBase.TotalMilliseconds * Math.Pow(2, exponent)));
    _backoff[periodKey] = new BackoffState
    {
      Failures = failures,
      RetryAfter = UtcNow() + delay,
    };
  }
}
