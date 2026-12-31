using VmsLog;
using Dapr.Client;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using Microsoft.Extensions.Logging.Abstractions;
using Vms.Cfg;
using VmsSingleton.Services;

namespace VmsSingleton.Tests;

/// <summary>
/// Node local backup scheduling (plan 47d §3): verified local target, period claim and completion
/// through the local VmsCfg without any Site maintenance pause, plus failure backoff.
/// </summary>
public sealed class NodeBackupSchedulerTests
{
  private const string Target = "/mnt/node-backups";
  private const string BundlePath = "/mnt/node-backups/node-vms-p7-100.tvmb";
  private const long PeriodDays = 7;
  private const string Period = "p7-2974";

  private sealed class FakeCfgClient : CfgService.CfgServiceClient
  {
    public BackupSettingsState Settings { get; set; } = new()
    {
      Enabled = true, PeriodDays = (int)PeriodDays, TargetPath = Target,
      TargetVerified = true, ExecutorState = BackupExecutorStates.Ready,
      TargetState = BackupExecutorStates.TargetVerified, Ready = true,
    };
    public bool Claim { get; set; } = true;
    public List<string> Calls { get; } = [];
    public List<BackupExecutorReport> Reports { get; } = [];
    public List<BeginBackupPeriodRequest> Claims { get; } = [];
    public List<CompleteBackupPeriodRequest> Completions { get; } = [];
    public bool NodeCompleteSuccess { get; set; } = true;

    public FakeCfgClient() : base(DaprInvocation.CreateInvoker("fake-node-cfg")) { }

    private static AsyncUnaryCall<T> Unary<T>(T value) => new(
      Task.FromResult(value), Task.FromResult(new Metadata()),
      () => Status.DefaultSuccess, () => [], () => { });

    public override AsyncUnaryCall<BackupSettingsState> GetBackupSettingsAsync(
      Empty request, CallOptions options) =>
      Unary(Settings);

    public override AsyncUnaryCall<BackupStatus> GetBackupStatusAsync(
      Empty request, CallOptions options) =>
      Unary(new BackupStatus());

    public override AsyncUnaryCall<OperationStatus> ReportBackupExecutorAsync(
      BackupExecutorReport request, CallOptions options)
    {
      Calls.Add("report-executor");
      Reports.Add(request.Clone());
      return Unary(new OperationStatus { Success = true });
    }

    public override AsyncUnaryCall<BeginBackupPeriodResponse> BeginBackupPeriodAsync(
      BeginBackupPeriodRequest request, CallOptions options)
    {
      Calls.Add("claim");
      Claims.Add(request.Clone());
      return Unary(new BeginBackupPeriodResponse
      {
        Claimed = Claim, Reason = Claim ? "" : "already done", AttemptId = request.AttemptId,
      });
    }

    public override AsyncUnaryCall<OperationStatus> CompleteNodeBackupPeriodAsync(
      CompleteBackupPeriodRequest request, CallOptions options)
    {
      Calls.Add("complete-node");
      Completions.Add(request.Clone());
      return Unary(new OperationStatus { Success = NodeCompleteSuccess });
    }

    public override AsyncUnaryCall<OperationStatus> CompleteBackupPeriodAsync(
      CompleteBackupPeriodRequest request, CallOptions options) =>
      throw new InvalidOperationException("a Node must never use the Site barrier completion");
  }

  private sealed class FakeRunner : INodeBackupTaskRunner
  {
    public BackupExecutorProbe Probe { get; set; } = new(BackupExecutorStates.Ready, "");
    public BackupTargetCheck Verify { get; set; } = new(true, "");
    public BackupTaskResult Result { get; set; } = new(true, BundlePath, "");
    public int NodeRunCalls { get; private set; }
    public int SiteRunCalls { get; private set; }
    public int VerifyCalls { get; private set; }
    public string? LastTarget { get; private set; }

    public BackupExecutorProbe Describe() => Probe;

    public Task<BackupTargetCheck> VerifyTargetAsync(string targetPath, CancellationToken ct)
    {
      SiteRunCalls++;
      return Task.FromResult(new BackupTargetCheck(false, "Site verification must not be used on a Node"));
    }

    public Task<BackupTaskResult> RunAsync(
      string targetPath, string periodKey, string attemptId, ulong barrierVersion,
      TimeSpan timeout, CancellationToken ct)
    {
      SiteRunCalls++;
      return Task.FromResult(new BackupTaskResult(false, "", "Site run must not be used on a Node"));
    }

    public Task<BackupTargetCheck> VerifyNodeTargetAsync(string targetPath, CancellationToken ct)
    {
      VerifyCalls++;
      LastTarget = targetPath;
      return Task.FromResult(Verify);
    }

    public Task<BackupTaskResult> RunNodeAsync(
      string targetPath, string periodKey, string attemptId, TimeSpan timeout, CancellationToken ct)
    {
      NodeRunCalls++;
      LastTarget = targetPath;
      return Task.FromResult(Result);
    }
  }

  private static NodeBackupScheduler Scheduler(FakeCfgClient cfg, FakeRunner runner) =>
    new(cfg, runner, NullLogger<NodeBackupScheduler>.Instance)
    {
      UtcNow = () => new DateTime(2026, 12, 31, 12, 0, 0, DateTimeKind.Utc),
    };

  [Fact]
  public async Task A_verified_target_is_claimed_backed_up_and_completed_without_a_site_barrier()
  {
    var cfg = new FakeCfgClient();
    var runner = new FakeRunner();
    await Scheduler(cfg, runner).TickAsync(CancellationToken.None);

    Assert.Equal(1, runner.VerifyCalls);
    Assert.Equal(Target, runner.LastTarget);
    Assert.Equal(1, runner.NodeRunCalls);
    Assert.Equal(0, runner.SiteRunCalls);
    var report = cfg.Reports.Last();
    Assert.Equal(BackupExecutorStates.Ready, report.State);
    Assert.Equal(Target, report.TargetPath);
    Assert.Equal(BackupExecutorStates.TargetVerified, report.TargetState);
    var claim = Assert.Single(cfg.Claims);
    Assert.Equal(Period, claim.PeriodKey);
    var done = Assert.Single(cfg.Completions);
    Assert.True(done.Success);
    Assert.Equal(claim.AttemptId, done.AttemptId);
    Assert.Equal(Period, done.PeriodKey);
    Assert.Equal(BundlePath, done.BundlePath);
    Assert.DoesNotContain("complete", cfg.Calls);
  }

  [Fact]
  public async Task An_unverified_target_or_disabled_schedule_reports_state_without_running()
  {
    var cfg = new FakeCfgClient();
    var runner = new FakeRunner { Verify = new BackupTargetCheck(false, "target is not writable") };
    await Scheduler(cfg, runner).TickAsync(CancellationToken.None);
    Assert.Equal(0, runner.NodeRunCalls);
    Assert.Empty(cfg.Claims);
    var failed = cfg.Reports.Last();
    Assert.Equal(BackupExecutorStates.TargetError, failed.TargetState);
    Assert.Contains("not writable", failed.TargetDetail);

    cfg = new FakeCfgClient();
    cfg.Settings.Enabled = false;
    runner = new FakeRunner();
    await Scheduler(cfg, runner).TickAsync(CancellationToken.None);
    Assert.Equal(1, runner.VerifyCalls);
    Assert.Equal(0, runner.NodeRunCalls);
    Assert.Empty(cfg.Claims);
  }

  [Fact]
  public async Task A_failed_period_backs_off_before_another_attempt()
  {
    var cfg = new FakeCfgClient();
    var runner = new FakeRunner { Result = new BackupTaskResult(false, "", "journal tail incomplete") };
    var now = new DateTime(2026, 12, 31, 12, 0, 0, DateTimeKind.Utc);
    var scheduler = new NodeBackupScheduler(cfg, runner, NullLogger<NodeBackupScheduler>.Instance)
    {
      UtcNow = () => now,
    };

    await scheduler.TickAsync(CancellationToken.None);
    Assert.Equal(1, runner.NodeRunCalls);
    Assert.False(cfg.Completions.Single().Success);
    Assert.Contains("journal tail incomplete", cfg.Completions.Single().Error);

    now = now.AddMinutes(1);
    await scheduler.TickAsync(CancellationToken.None);
    Assert.Equal(1, runner.NodeRunCalls);
    Assert.Single(cfg.Claims);

    now = now.AddMinutes(6);
    await scheduler.TickAsync(CancellationToken.None);
    Assert.Equal(2, runner.NodeRunCalls);
    Assert.Equal(2, cfg.Claims.Count);
  }

  [Fact]
  public async Task A_period_that_is_already_claimed_or_succeeded_is_not_run_again()
  {
    var cfg = new FakeCfgClient { Claim = false };
    var runner = new FakeRunner();
    await Scheduler(cfg, runner).TickAsync(CancellationToken.None);
    Assert.Equal(0, runner.NodeRunCalls);
    Assert.Empty(cfg.Completions);
  }

  [Fact]
  public void Period_keys_are_utc_aligned_and_length_specific()
  {
    var day = new DateTime(2026, 12, 31, 23, 59, 0, DateTimeKind.Utc);
    Assert.Equal("p7-2974", NodeBackupScheduler.PeriodKeyFor(day, 7));
    Assert.Equal("p1-20818", NodeBackupScheduler.PeriodKeyFor(day, 1));
  }
}
