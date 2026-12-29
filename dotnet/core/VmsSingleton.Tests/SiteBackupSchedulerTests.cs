using Google.Protobuf.WellKnownTypes;
using Microsoft.Extensions.Logging.Abstractions;
using Vms.Cfg;
using VmsSingleton.Services;

namespace VmsSingleton.Tests;

public sealed class SiteBackupSchedulerTests
{
  private const string Period = "p7-100";
  private const string Target = "/backup/store";
  private const string BundlePath = "/backup/store/site.tvmb";

  private sealed class FakeControl : IBackupControl
  {
    public BackupSettingsState Settings { get; set; } = new()
    {
      Enabled = true, PeriodDays = 7, TargetPath = Target, TargetVerified = true,
      ExecutorState = BackupExecutorStates.Ready, TargetState = BackupExecutorStates.TargetVerified,
      Ready = true,
    };
    public BackupStatus Status { get; set; } = new() { CurrentPeriodKey = Period };
    public bool Claim { get; set; } = true;
    public bool FailMaintenanceBegin { get; set; }
    public bool FailBeginPeriodOnce { get; set; }
    public bool EndThrows { get; set; }
    public bool CompleteThrowsOnce { get; set; }
    public bool LostConfirmation { get; set; }
    public TimeSpan PauseLifetime { get; set; } = TimeSpan.FromSeconds(300);
    public List<string> Calls { get; } = [];
    public List<(string Period, string Attempt, bool Success, string Bundle, string Error)> Completed { get; } = [];
    public List<BackupExecutorReport> Reports { get; } = [];
    public string ActiveToken { get; private set; } = "";
    public ulong ActiveVersion { get; private set; }
    public string ActiveAttempt { get; private set; } = "";
    public List<string> ClaimAttempts { get; } = [];
    public bool EndTokenWasCancelled { get; private set; }

    public Task<BackupSettingsState> GetSettingsAsync(CancellationToken ct) =>
      Task.FromResult(Settings);
    public Task<BackupStatus> GetStatusAsync(CancellationToken ct) => Task.FromResult(Status);
    public Task<BeginBackupPeriodResponse> BeginPeriodAsync(string periodKey, string attemptId, CancellationToken ct)
    {
      Calls.Add($"claim:{periodKey}");
      ClaimAttempts.Add(attemptId);
      if (FailBeginPeriodOnce)
      {
        FailBeginPeriodOnce = false;
        throw new InvalidOperationException("claim response lost");
      }
      return Task.FromResult(new BeginBackupPeriodResponse
      {
        Claimed = Claim,
        Reason = Claim ? "" : "already done",
        AttemptId = attemptId,
      });
    }
    public Task<OperationStatus> CompletePeriodAsync(
      string periodKey, string attemptId, bool success, string bundlePath, string error, CancellationToken ct)
    {
      Calls.Add($"complete:{periodKey}");
      if (CompleteThrowsOnce)
      {
        CompleteThrowsOnce = false;
        throw new InvalidOperationException("complete response lost");
      }
      Completed.Add((periodKey, attemptId, success, bundlePath, error));
      if (success)
        Status.LastSuccessPeriodKey = periodKey;
      return Task.FromResult(new OperationStatus { Success = true });
    }
    public Task<MaintenanceState> BeginMaintenanceAsync(
      uint timeoutSeconds, string reason, string attemptId, CancellationToken ct)
    {
      Calls.Add("begin-maintenance");
      if (FailMaintenanceBegin)
        throw new InvalidOperationException("vmscfg unavailable");
      ActiveToken = Guid.NewGuid().ToString();
      ActiveVersion++;
      ActiveAttempt = attemptId;
      var now = DateTime.UtcNow;
      return Task.FromResult(new MaintenanceState
      {
        Active = true,
        Token = ActiveToken,
        Version = ActiveVersion,
        AttemptId = attemptId,
        Reason = reason,
        Confirmed = true,
        Phase = "active",
        StartedAt = Timestamp.FromDateTime(now),
        ExpiresAt = Timestamp.FromDateTime(now + PauseLifetime),
      });
    }
    public Task<OperationStatus> EndMaintenanceAsync(string token, ulong version, CancellationToken ct)
    {
      Calls.Add("end-maintenance");
      if (ct.IsCancellationRequested) EndTokenWasCancelled = true;
      if (EndThrows) throw new InvalidOperationException("end failed");
      var ok = token == ActiveToken && version == ActiveVersion;
      if (ok)
      {
        ActiveToken = "";
        ActiveAttempt = "";
      }
      return Task.FromResult(new OperationStatus { Success = ok, Message = ok ? "" : "token mismatch" });
    }
    public Task<MaintenanceState> GetMaintenanceAsync(CancellationToken ct)
    {
      if (string.IsNullOrEmpty(ActiveToken))
        return Task.FromResult(new MaintenanceState { Active = false });
      return Task.FromResult(new MaintenanceState
      {
        Active = true,
        Token = ActiveToken,
        Version = ActiveVersion,
        AttemptId = ActiveAttempt,
        Confirmed = !LostConfirmation,
        ConfirmationLost = LostConfirmation,
        Phase = "active",
        ExpiresAt = Timestamp.FromDateTime(DateTime.UtcNow + TimeSpan.FromMinutes(1)),
      });
    }
    public Task<OperationStatus> ReportExecutorAsync(BackupExecutorReport report, CancellationToken ct)
    {
      Calls.Add("report-executor");
      Reports.Add(report);
      return Task.FromResult(new OperationStatus { Success = true });
    }
  }

  private sealed class FakeRunner : IBackupTaskRunner
  {
    public BackupExecutorProbe Probe { get; set; } = new(BackupExecutorStates.Ready, "");
    public BackupTargetCheck Verify { get; set; } = new(true, "");
    public BackupTaskResult Result { get; set; } = new(true, BundlePath, "");
    public Exception? Throw { get; set; }
    public Func<TimeSpan, CancellationToken, Task<BackupTaskResult>>? RunImpl { get; set; }
    public int Calls { get; private set; }
    public int VerifyCalls { get; private set; }
    public string? LastTarget { get; private set; }
    public string? LastPeriod { get; private set; }
    public string? LastAttempt { get; private set; }
    public ulong LastBarrierVersion { get; private set; }
    public TimeSpan? LastTimeout { get; private set; }
    public string? LastVerifiedPath { get; private set; }

    public BackupExecutorProbe Describe() => Probe;

    public Task<BackupTargetCheck> VerifyTargetAsync(string targetPath, CancellationToken ct)
    {
      VerifyCalls++;
      LastVerifiedPath = targetPath;
      return Task.FromResult(Verify);
    }

    public Task<BackupTaskResult> RunAsync(
      string targetPath, string periodKey, string attemptId, ulong barrierVersion,
      TimeSpan timeout, CancellationToken ct)
    {
      Calls++;
      LastTarget = targetPath;
      LastPeriod = periodKey;
      LastAttempt = attemptId;
      LastBarrierVersion = barrierVersion;
      LastTimeout = timeout;
      if (RunImpl is not null) return RunImpl(timeout, ct);
      if (Throw is not null) throw Throw;
      return Task.FromResult(Result);
    }
  }

  private static SiteBackupScheduler Scheduler(FakeControl control, FakeRunner runner) =>
    new(control, runner, NullLogger<SiteBackupScheduler>.Instance);

  [Fact]
  public async Task A_due_period_is_verified_claimed_paused_exported_released_and_recorded()
  {
    var control = new FakeControl();
    var runner = new FakeRunner();

    await Scheduler(control, runner).TickAsync(CancellationToken.None);

    Assert.Equal(1, runner.VerifyCalls);
    Assert.Equal(Target, runner.LastVerifiedPath);
    Assert.Equal(1, runner.Calls);
    Assert.Equal(Target, runner.LastTarget);
    Assert.Equal(Period, runner.LastPeriod);
    Assert.Equal(control.ClaimAttempts[0], runner.LastAttempt);
    Assert.Equal(1UL, runner.LastBarrierVersion);
    Assert.Equal(["report-executor", "report-executor", "claim:p7-100", "begin-maintenance", "end-maintenance", "complete:p7-100"],
      control.Calls);
    var done = Assert.Single(control.Completed);
    Assert.Equal(Period, done.Period);
    Assert.Equal(control.ClaimAttempts[0], done.Attempt);
    Assert.True(control.EndTokenWasCancelled == false);
    var verifiedReport = control.Reports.Last();
    Assert.Equal(BackupExecutorStates.Ready, verifiedReport.State);
    Assert.Equal(Target, verifiedReport.TargetPath);
    Assert.Equal(BackupExecutorStates.TargetVerified, verifiedReport.TargetState);
  }

  [Fact]
  public async Task A_period_with_a_successful_copy_is_not_verified_exported_or_claimed()
  {
    var control = new FakeControl();
    control.Status.LastSuccessPeriodKey = Period;
    var runner = new FakeRunner();

    await Scheduler(control, runner).TickAsync(CancellationToken.None);

    Assert.Equal(0, runner.Calls);
    Assert.Equal(0, runner.VerifyCalls);
    Assert.Empty(control.Completed);
    Assert.Equal(["report-executor"], control.Calls);
  }

  [Fact]
  public async Task A_period_that_another_run_already_claimed_is_not_exported()
  {
    var control = new FakeControl { Claim = false };
    var runner = new FakeRunner();

    await Scheduler(control, runner).TickAsync(CancellationToken.None);

    Assert.Equal(0, runner.Calls);
    Assert.DoesNotContain("begin-maintenance", control.Calls);
    Assert.Empty(control.Completed);
  }

  [Fact]
  public async Task Disabled_backup_does_nothing_but_reports_the_executor()
  {
    var control = new FakeControl();
    control.Settings.Enabled = false;
    var runner = new FakeRunner();

    await Scheduler(control, runner).TickAsync(CancellationToken.None);

    Assert.Equal(0, runner.Calls);
    Assert.Equal(0, runner.VerifyCalls);
    Assert.Equal(["report-executor"], control.Calls);
  }

  [Fact]
  public async Task Without_a_ready_executor_or_verified_target_the_schedule_does_not_run()
  {
    var control = new FakeControl();
    var runner = new FakeRunner { Probe = new(BackupExecutorStates.Unsupported, "no task") };
    await Scheduler(control, runner).TickAsync(CancellationToken.None);
    Assert.Equal(0, runner.Calls);
    Assert.DoesNotContain("claim:p7-100", control.Calls);
    Assert.Equal(BackupExecutorStates.Unsupported, control.Reports.Last().State);
    Assert.Equal(BackupExecutorStates.TargetUnverified, control.Reports.Last().TargetState);

    control = new FakeControl();
    runner = new FakeRunner { Verify = new BackupTargetCheck(false, "volume missing") };
    await Scheduler(control, runner).TickAsync(CancellationToken.None);
    Assert.Equal(1, runner.VerifyCalls);
    Assert.Equal(0, runner.Calls);
    Assert.DoesNotContain("claim:p7-100", control.Calls);
    var report = control.Reports.Last();
    Assert.Equal(BackupExecutorStates.TargetError, report.TargetState);
    Assert.Equal("volume missing", report.TargetDetail);
  }

  [Fact]
  public async Task A_failed_export_lifts_the_pause_and_records_failure_without_a_new_success()
  {
    var control = new FakeControl();
    control.Status.LastSuccessPeriodKey = "p7-99";
    control.Status.LastSuccessBundlePath = "/backup/store/previous.tvmb";
    var runner = new FakeRunner { Result = new(false, "", "disk full") };

    await Scheduler(control, runner).TickAsync(CancellationToken.None);

    Assert.Equal(["report-executor", "report-executor", "claim:p7-100", "begin-maintenance", "end-maintenance", "complete:p7-100"],
      control.Calls);
    Assert.Equal("", control.ActiveToken);
    var done = Assert.Single(control.Completed);
    Assert.False(done.Success);
    Assert.Equal("disk full", done.Error);
    Assert.Equal("p7-99", control.Status.LastSuccessPeriodKey);
  }

  [Fact]
  public async Task A_throwing_task_is_reported_as_failed_and_the_pause_is_released()
  {
    var control = new FakeControl();
    var runner = new FakeRunner { Throw = new InvalidOperationException("task crashed") };

    await Scheduler(control, runner).TickAsync(CancellationToken.None);

    Assert.Contains("end-maintenance", control.Calls);
    var done = Assert.Single(control.Completed);
    Assert.False(done.Success);
    Assert.Contains("task crashed", done.Error);
  }

  [Fact]
  public async Task A_pause_that_cannot_start_fails_the_period_without_running_the_task()
  {
    var control = new FakeControl { FailMaintenanceBegin = true };
    var runner = new FakeRunner();

    await Scheduler(control, runner).TickAsync(CancellationToken.None);

    Assert.Equal(0, runner.Calls);
    Assert.DoesNotContain("end-maintenance", control.Calls);
    var done = Assert.Single(control.Completed);
    Assert.False(done.Success);
    Assert.Contains("maintenance pause", done.Error);
  }

  [Fact]
  public async Task A_lost_claim_response_is_retried_with_the_same_attempt_id()
  {
    var control = new FakeControl { FailBeginPeriodOnce = true };
    var runner = new FakeRunner();
    var scheduler = Scheduler(control, runner);

    await scheduler.TickAsync(CancellationToken.None);
    Assert.Equal(0, runner.Calls);
    Assert.Single(control.ClaimAttempts);

    await scheduler.TickAsync(CancellationToken.None);
    Assert.Equal(1, runner.Calls);
    Assert.Equal(2, control.ClaimAttempts.Count);
    Assert.Equal(control.ClaimAttempts[0], control.ClaimAttempts[1]);
    var done = Assert.Single(control.Completed);
    Assert.Equal(control.ClaimAttempts[0], done.Attempt);
  }

  [Fact]
  public async Task A_lost_complete_response_is_retried_without_exporting_again()
  {
    var control = new FakeControl { CompleteThrowsOnce = true };
    var runner = new FakeRunner();
    var scheduler = Scheduler(control, runner);

    await scheduler.TickAsync(CancellationToken.None);
    Assert.Equal(1, runner.Calls);
    Assert.Empty(control.Completed);
    var endsAfterFirst = control.Calls.Count(c => c == "end-maintenance");

    await scheduler.TickAsync(CancellationToken.None);
    Assert.Equal(1, runner.Calls);
    Assert.Equal(endsAfterFirst, control.Calls.Count(c => c == "end-maintenance"));
    var done = Assert.Single(control.Completed);
    Assert.True(done.Success);
    Assert.Equal(BundlePath, done.Bundle);
  }

  [Fact]
  public async Task The_task_timeout_is_calculated_from_the_actual_pause_expiry()
  {
    var control = new FakeControl { PauseLifetime = TimeSpan.FromSeconds(120) };
    var runner = new FakeRunner();

    await Scheduler(control, runner).TickAsync(CancellationToken.None);

    Assert.NotNull(runner.LastTimeout);
    Assert.InRange(runner.LastTimeout!.Value.TotalSeconds, 90, 100);
  }

  [Fact]
  public async Task Shutdown_cancels_the_task_but_lifts_the_pause_with_an_independent_token()
  {
    var control = new FakeControl { PauseLifetime = TimeSpan.FromSeconds(120) };
    using var cts = new CancellationTokenSource();
    var runner = new FakeRunner
    {
      RunImpl = async (_, ct) =>
      {
        cts.Cancel();
        await Task.Delay(Timeout.InfiniteTimeSpan, ct);
        return new BackupTaskResult(true, BundlePath, "");
      },
    };

    await Scheduler(control, runner).TickAsync(cts.Token);

    Assert.Equal("", control.ActiveToken);
    Assert.False(control.EndTokenWasCancelled);
    var done = Assert.Single(control.Completed);
    Assert.False(done.Success);
    Assert.Contains("shutdown", done.Error);
  }

  [Fact]
  public async Task A_lost_confirmation_cancels_the_export_and_refuses_success()
  {
    var control = new FakeControl { PauseLifetime = TimeSpan.FromSeconds(120) };
    var runner = new FakeRunner
    {
      RunImpl = async (_, ct) =>
      {
        control.LostConfirmation = true;
        await Task.Delay(TimeSpan.FromMilliseconds(120), ct);
        control.LostConfirmation = false;
        return new BackupTaskResult(true, BundlePath, "");
      },
    };
    var scheduler = Scheduler(control, runner);
    scheduler.BarrierPollInterval = TimeSpan.FromMilliseconds(20);

    await scheduler.TickAsync(CancellationToken.None);

    var done = Assert.Single(control.Completed);
    Assert.False(done.Success);
    Assert.Contains("barrier", done.Error);
    Assert.Equal("", control.ActiveToken);

    // Even a task that finished successfully before the monitor polled is refused by the final check.
    control = new FakeControl();
    runner = new FakeRunner { Result = new(true, BundlePath, "") };
    control.LostConfirmation = false;
    var scheduler2 = Scheduler(control, runner);
    // The control reports the confirmation lost on every GetMaintenance after the task.
    runner.RunImpl = (_, _) =>
    {
      control.LostConfirmation = true;
      return Task.FromResult(new BackupTaskResult(true, BundlePath, ""));
    };
    await scheduler2.TickAsync(CancellationToken.None);
    var done2 = Assert.Single(control.Completed);
    Assert.False(done2.Success);
    Assert.Contains("barrier", done2.Error);
  }

  [Fact]
  public async Task A_failed_end_after_a_confirmed_slice_still_records_success()
  {
    var control = new FakeControl { EndThrows = true };
    var runner = new FakeRunner { Result = new(true, BundlePath, "") };

    await Scheduler(control, runner).TickAsync(CancellationToken.None);

    var done = Assert.Single(control.Completed);
    Assert.True(done.Success);
    Assert.Equal(BundlePath, done.Bundle);
  }

  [Fact]
  public async Task A_target_path_change_during_the_run_refuses_success()
  {
    var control = new FakeControl();
    var runner = new FakeRunner
    {
      RunImpl = (_, _) =>
      {
        control.Settings.TargetPath = "/backup/other";
        return Task.FromResult(new BackupTaskResult(true, BundlePath, ""));
      },
    };

    await Scheduler(control, runner).TickAsync(CancellationToken.None);

    var done = Assert.Single(control.Completed);
    Assert.False(done.Success);
    Assert.Contains("target changed", done.Error);
    Assert.Equal("", control.ActiveToken);
  }

  [Fact]
  public async Task Repeated_failures_of_a_period_back_off_before_the_next_pause()
  {
    var control = new FakeControl();
    var runner = new FakeRunner { Result = new(false, "", "disk full") };
    var now = new DateTime(2026, 12, 29, 10, 0, 0, DateTimeKind.Utc);
    var scheduler = Scheduler(control, runner);
    scheduler.UtcNow = () => now;
    scheduler.FailureBackoffBase = TimeSpan.FromMinutes(10);
    scheduler.FailureBackoffMax = TimeSpan.FromHours(1);

    await scheduler.TickAsync(CancellationToken.None);
    Assert.Equal(1, runner.Calls);
    var claimsAfterFirst = control.ClaimAttempts.Count;
    var completeAfterFirst = control.Completed.Count;
    var verifyAfterFirst = runner.VerifyCalls;

    now = now.AddMinutes(5);
    await scheduler.TickAsync(CancellationToken.None);
    Assert.Equal(1, runner.Calls);
    Assert.Equal(claimsAfterFirst, control.ClaimAttempts.Count);
    Assert.Equal(completeAfterFirst, control.Completed.Count);
    Assert.Equal(verifyAfterFirst, runner.VerifyCalls);

    now = now.AddMinutes(6);
    await scheduler.TickAsync(CancellationToken.None);
    Assert.Equal(2, runner.Calls);
    Assert.False(control.Completed.Last().Success);

    // The second consecutive failure doubles the delay to 20 minutes.
    now = now.AddMinutes(15);
    await scheduler.TickAsync(CancellationToken.None);
    Assert.Equal(2, runner.Calls);

    now = now.AddMinutes(6);
    runner.Result = new(true, BundlePath, "");
    await scheduler.TickAsync(CancellationToken.None);
    Assert.Equal(3, runner.Calls);
    Assert.True(control.Completed.Last().Success);
  }
}
