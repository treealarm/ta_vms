using Microsoft.Extensions.Logging.Abstractions;
using Vms.Cfg;
using VmsSingleton.Services;

namespace VmsSingleton.Tests;

public sealed class SiteBackupSchedulerTests
{
  private const string Period = "p7-100";
  private const string Target = "/backup/store";

  private sealed class FakeControl : IBackupControl
  {
    public BackupSettingsState Settings { get; set; } = new()
    {
      Enabled = true, PeriodDays = 7, TargetPath = Target, TargetVerified = true,
    };
    public BackupStatus Status { get; set; } = new() { CurrentPeriodKey = Period };
    public bool Claim { get; set; } = true;
    public bool FailMaintenanceBegin { get; set; }
    public List<string> Calls { get; } = [];
    public List<(string Period, bool Success, string Bundle, string Error)> Completed { get; } = [];
    public string ActiveToken { get; private set; } = "";

    public Task<BackupSettingsState> GetSettingsAsync(CancellationToken ct) =>
      Task.FromResult(Settings);
    public Task<BackupStatus> GetStatusAsync(CancellationToken ct) => Task.FromResult(Status);
    public Task<BeginBackupPeriodResponse> BeginPeriodAsync(string periodKey, CancellationToken ct)
    {
      Calls.Add($"claim:{periodKey}");
      return Task.FromResult(new BeginBackupPeriodResponse { Claimed = Claim, Reason = Claim ? "" : "already done" });
    }
    public Task<OperationStatus> CompletePeriodAsync(
      string periodKey, bool success, string bundlePath, string error, CancellationToken ct)
    {
      Calls.Add($"complete:{periodKey}");
      Completed.Add((periodKey, success, bundlePath, error));
      if (success)
        Status.LastSuccessPeriodKey = periodKey;
      return Task.FromResult(new OperationStatus { Success = true });
    }
    public Task<MaintenanceState> BeginMaintenanceAsync(uint timeout, string reason, CancellationToken ct)
    {
      Calls.Add("begin-maintenance");
      if (FailMaintenanceBegin)
        throw new InvalidOperationException("vmscfg unavailable");
      ActiveToken = "token-1";
      return Task.FromResult(new MaintenanceState { Active = true, Token = ActiveToken, Reason = reason });
    }
    public Task<OperationStatus> EndMaintenanceAsync(string token, CancellationToken ct)
    {
      Calls.Add("end-maintenance");
      var ok = token == ActiveToken;
      if (ok) ActiveToken = "";
      return Task.FromResult(new OperationStatus { Success = ok, Message = ok ? "" : "token mismatch" });
    }
  }

  private sealed class FakeRunner : IBackupTaskRunner
  {
    public bool IsConfigured { get; set; } = true;
    public BackupTaskResult Result { get; set; } = new(true, "/backup/store/site.tvmb", "");
    public Exception? Throw { get; set; }
    public int Calls { get; private set; }
    public string? LastTarget { get; private set; }
    public string? LastPeriod { get; private set; }

    public Task<BackupTaskResult> RunAsync(
      string targetPath, string periodKey, TimeSpan timeout, CancellationToken ct)
    {
      Calls++;
      LastTarget = targetPath;
      LastPeriod = periodKey;
      if (Throw is not null)
        throw Throw;
      return Task.FromResult(Result);
    }
  }

  private static SiteBackupScheduler Scheduler(FakeControl control, FakeRunner runner) =>
    new(control, runner, NullLogger<SiteBackupScheduler>.Instance);

  [Fact]
  public async Task A_due_period_is_claimed_paused_exported_released_and_recorded()
  {
    var control = new FakeControl();
    var runner = new FakeRunner();

    await Scheduler(control, runner).TickAsync(CancellationToken.None);

    Assert.Equal(1, runner.Calls);
    Assert.Equal(Target, runner.LastTarget);
    Assert.Equal(Period, runner.LastPeriod);
    Assert.Equal(["claim:p7-100", "begin-maintenance", "end-maintenance", "complete:p7-100"], control.Calls);
    var done = Assert.Single(control.Completed);
    Assert.Equal((Period, true, "/backup/store/site.tvmb", ""), done);
  }

  [Fact]
  public async Task A_period_with_a_successful_copy_is_not_exported_again()
  {
    var control = new FakeControl();
    control.Status.LastSuccessPeriodKey = Period;
    var runner = new FakeRunner();

    await Scheduler(control, runner).TickAsync(CancellationToken.None);

    Assert.Equal(0, runner.Calls);
    Assert.Empty(control.Calls);
  }

  [Fact]
  public async Task A_period_that_another_run_already_claimed_is_not_exported()
  {
    var control = new FakeControl { Claim = false };
    var runner = new FakeRunner();

    await Scheduler(control, runner).TickAsync(CancellationToken.None);

    Assert.Equal(0, runner.Calls);
    Assert.Equal(["claim:p7-100"], control.Calls);
    Assert.Empty(control.Completed);
  }

  [Fact]
  public async Task Disabled_or_unverified_backup_does_nothing()
  {
    var control = new FakeControl();
    control.Settings.Enabled = false;
    var runner = new FakeRunner();

    await Scheduler(control, runner).TickAsync(CancellationToken.None);

    Assert.Equal(0, runner.Calls);
    Assert.Empty(control.Calls);
  }

  [Fact]
  public async Task A_failed_export_lifts_the_pause_and_records_failure_without_a_new_success()
  {
    var control = new FakeControl();
    control.Status.LastSuccessPeriodKey = "p7-99";
    control.Status.LastSuccessBundlePath = "/backup/store/previous.tvmb";
    var runner = new FakeRunner { Result = new(false, "", "disk full") };

    await Scheduler(control, runner).TickAsync(CancellationToken.None);

    Assert.Equal(["claim:p7-100", "begin-maintenance", "end-maintenance", "complete:p7-100"], control.Calls);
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
}
