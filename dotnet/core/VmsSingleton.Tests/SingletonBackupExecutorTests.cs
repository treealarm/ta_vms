using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using Vms.Cfg;
using Vms.Singleton;
using VmsSingleton;
using VmsSingleton.Services;

namespace VmsSingleton.Tests;

public sealed class SingletonBackupExecutorTests
{
  private const string TargetPath = "/srv/treealarm/backups";

  private sealed class Provider(params object[] services) : IServiceProvider
  {
    public object? GetService(System.Type serviceType) =>
      services.FirstOrDefault(service => serviceType.IsInstanceOfType(service));
  }

  private sealed class StubRunner : IBackupTaskRunner
  {
    public BackupExecutorProbe Probe { get; set; } = new(BackupExecutorStates.Ready, "");
    public BackupTargetCheck Check { get; set; } = new(true, "");
    public int VerifyCalls { get; private set; }
    public string? LastPath { get; private set; }

    public BackupExecutorProbe Describe() => Probe;
    public Task<BackupTargetCheck> VerifyTargetAsync(string targetPath, CancellationToken ct)
    {
      VerifyCalls++;
      LastPath = targetPath;
      return Task.FromResult(Check);
    }
    public Task<BackupTaskResult> RunAsync(
      string targetPath, string periodKey, string attemptId, ulong barrierVersion,
      TimeSpan timeout, CancellationToken ct) => throw new NotSupportedException();
  }

  private sealed class StubControl : IBackupControl
  {
    public List<BackupExecutorReport> Reports { get; } = [];
    public Task<OperationStatus> ReportExecutorAsync(BackupExecutorReport report, CancellationToken ct)
    {
      Reports.Add(report);
      return Task.FromResult(new OperationStatus { Success = true });
    }
    public Task<BackupSettingsState> GetSettingsAsync(CancellationToken ct) => throw new NotSupportedException();
    public Task<BackupStatus> GetStatusAsync(CancellationToken ct) => throw new NotSupportedException();
    public Task<BeginBackupPeriodResponse> BeginPeriodAsync(string periodKey, string attemptId, CancellationToken ct) =>
      throw new NotSupportedException();
    public Task<OperationStatus> CompletePeriodAsync(
      string periodKey, string attemptId, bool success, string bundlePath, string error, CancellationToken ct) =>
      throw new NotSupportedException();
    public Task<MaintenanceState> BeginMaintenanceAsync(
      uint timeoutSeconds, string reason, string attemptId, CancellationToken ct) => throw new NotSupportedException();
    public Task<OperationStatus> EndMaintenanceAsync(string token, ulong version, CancellationToken ct) =>
      throw new NotSupportedException();
    public Task<MaintenanceState> GetMaintenanceAsync(CancellationToken ct) => throw new NotSupportedException();
  }

  private static ServerCallContext Context() =>
    new FakeCallContext();

  private sealed class FakeCallContext : ServerCallContext
  {
    protected override string MethodCore => "";
    protected override string HostCore => "";
    protected override string PeerCore => "";
    protected override DateTime DeadlineCore => DateTime.MaxValue;
    protected override Metadata RequestHeadersCore => [];
    protected override CancellationToken CancellationTokenCore => CancellationToken.None;
    protected override Metadata ResponseTrailersCore => [];
    protected override Status StatusCore { get; set; }
    protected override WriteOptions? WriteOptionsCore { get; set; }
    protected override AuthContext AuthContextCore => new("", new Dictionary<string, List<AuthProperty>>());
    protected override ContextPropagationToken CreatePropagationTokenCore(ContextPropagationOptions? options) =>
      throw new NotSupportedException();
    protected override Task WriteResponseHeadersAsyncCore(Metadata responseHeaders) => Task.CompletedTask;
  }

  [Fact]
  public async Task Executor_status_is_unsupported_without_a_site_runner()
  {
    var service = new SingletonServiceImpl(new EntityStateRegistry(), new Provider());

    var status = await service.GetBackupExecutorStatus(new Empty(), Context());

    Assert.Equal(BackupExecutorStates.Unsupported, status.State);
    Assert.Equal(BackupExecutorStates.TargetNotConfigured, status.TargetState);
  }

  [Fact]
  public async Task Verify_target_runs_the_runner_and_reports_the_result_to_vmscfg()
  {
    var runner = new StubRunner
    {
      Check = new BackupTargetCheck(false, "target is read-only"),
    };
    var control = new StubControl();
    var service = new SingletonServiceImpl(
      new EntityStateRegistry(), new Provider(runner, control));

    var status = await service.VerifyBackupTarget(
      new VerifyBackupTargetRequest { TargetPath = TargetPath }, Context());

    Assert.Equal(1, runner.VerifyCalls);
    Assert.Equal(TargetPath, runner.LastPath);
    Assert.Equal(BackupExecutorStates.Ready, status.State);
    Assert.Equal(TargetPath, status.TargetPath);
    Assert.Equal(BackupExecutorStates.TargetError, status.TargetState);
    Assert.Equal("target is read-only", status.TargetDetail);
    var report = Assert.Single(control.Reports);
    Assert.Equal(BackupExecutorStates.Ready, report.State);
    Assert.Equal(TargetPath, report.TargetPath);
    Assert.Equal(BackupExecutorStates.TargetError, report.TargetState);
    Assert.Equal("target is read-only", report.TargetDetail);
  }

  [Fact]
  public async Task Verify_target_without_a_ready_executor_does_not_run_the_task()
  {
    var runner = new StubRunner
    {
      Probe = new BackupExecutorProbe(BackupExecutorStates.NotConfigured, "missing TAVMS_BACKUP_COMMAND"),
    };
    var control = new StubControl();
    var service = new SingletonServiceImpl(
      new EntityStateRegistry(), new Provider(runner, control));

    var status = await service.VerifyBackupTarget(
      new VerifyBackupTargetRequest { TargetPath = TargetPath }, Context());

    Assert.Equal(0, runner.VerifyCalls);
    Assert.Equal(BackupExecutorStates.NotConfigured, status.State);
    Assert.Equal(BackupExecutorStates.TargetUnverified, status.TargetState);
    Assert.Contains("TAVMS_BACKUP_COMMAND", status.TargetDetail);
    Assert.Single(control.Reports);
  }
}
