using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Vms.Cfg;
using Vms.Singleton;
using web_srv.Controllers;

namespace web_srv.Tests;

public sealed class SiteBackupApiTests
{
  private const string TargetPath = "/srv/treealarm/backups";
  private const string PeriodKey = "p7-100";
  private const string Failure = "backup executor is 'unsupported'";
  private static readonly DateTime CheckedAt = new(2026, 12, 29, 10, 0, 0, DateTimeKind.Utc);

  private static AsyncUnaryCall<T> Unary<T>(Task<T> response) => new(
    response,
    Task.FromResult(new Metadata()),
    () => Status.DefaultSuccess,
    () => [],
    () => { });

  private sealed class ScriptedCfg : CfgService.CfgServiceClient
  {
    public BackupSettingsState Settings { get; set; } = new()
    {
      Enabled = true,
      PeriodDays = 7,
      TargetPath = TargetPath,
      TargetVerified = true,
      TargetVerifiedAt = Timestamp.FromDateTime(CheckedAt),
      Ready = true,
      ExecutorState = "ready",
      ExecutorDetail = "",
      ExecutorCheckedAt = Timestamp.FromDateTime(CheckedAt),
      TargetState = "verified",
      TargetDetail = "",
      TargetCheckedAt = Timestamp.FromDateTime(CheckedAt),
    };
    public List<string> Calls { get; } = [];
    public Exception? UpdateError { get; set; }
    public UpdateBackupSettingsRequest? LastUpdate { get; private set; }

    public override AsyncUnaryCall<BackupSettingsState> GetBackupSettingsAsync(
      Empty request, CallOptions options)
    {
      Calls.Add("get-settings");
      return Unary(Task.FromResult(Settings));
    }

    public override AsyncUnaryCall<BackupSettingsState> UpdateBackupSettingsAsync(
      UpdateBackupSettingsRequest request, CallOptions options)
    {
      Calls.Add($"update:{request.Enabled}:{request.PeriodDays}:{request.TargetPath}");
      LastUpdate = request;
      if (UpdateError is not null)
        return Unary<BackupSettingsState>(Task.FromException<BackupSettingsState>(UpdateError));
      return Unary(Task.FromResult(Settings));
    }

    public override AsyncUnaryCall<BackupStatus> GetBackupStatusAsync(
      Empty request, CallOptions options)
    {
      Calls.Add("get-status");
      var status = new BackupStatus
      {
        CurrentPeriodKey = PeriodKey,
        LastSuccessPeriodKey = "p7-99",
        LastSuccessAt = Timestamp.FromDateTime(CheckedAt),
        LastSuccessBundlePath = "/store/previous.tvmb",
        LastAttempt = new BackupRun
        {
          PeriodKey = PeriodKey,
          State = "failed",
          StartedAt = Timestamp.FromDateTime(CheckedAt),
          Error = "disk full",
          AttemptId = "11111111-1111-1111-1111-111111111111",
          BarrierConfirmed = false,
        },
      };
      return Unary(Task.FromResult(status));
    }
  }

  private sealed class ScriptedSingleton : SingletonService.SingletonServiceClient
  {
    public List<string> Calls { get; } = [];
    public List<string> VerifiedPaths { get; } = [];
    public BackupExecutorStatus Status { get; set; } = new()
    {
      State = "ready",
      TargetPath = TargetPath,
      TargetState = "verified",
      CheckedAt = Timestamp.FromDateTime(CheckedAt),
    };
    public Exception? VerifyError { get; set; }

    public override AsyncUnaryCall<BackupExecutorStatus> VerifyBackupTargetAsync(
      VerifyBackupTargetRequest request, CallOptions options)
    {
      Calls.Add($"verify:{request.TargetPath}");
      VerifiedPaths.Add(request.TargetPath);
      if (VerifyError is not null)
        return Unary<BackupExecutorStatus>(Task.FromException<BackupExecutorStatus>(VerifyError));
      return Unary(Task.FromResult(Status));
    }
  }

  private static (SiteBackupController Controller, ScriptedCfg Cfg, ScriptedSingleton Singleton) Create()
  {
    var cfg = new ScriptedCfg();
    var singleton = new ScriptedSingleton();
    var controller = new SiteBackupController(cfg, singleton, NullLogger<SiteBackupController>.Instance)
    {
      ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() },
    };
    return (controller, cfg, singleton);
  }

  [Fact]
  public async Task Get_reports_executor_target_readiness_and_last_attempt_barrier_state()
  {
    var (controller, _, _) = Create();

    var result = await controller.Get(CancellationToken.None);

    var ok = Assert.IsType<OkObjectResult>(result);
    var dto = Assert.IsType<BackupStateDto>(ok.Value);
    Assert.Equal("ready", dto.ExecutorState);
    Assert.Equal("verified", dto.TargetState);
    Assert.True(dto.Ready);
    Assert.Equal(CheckedAt, dto.ExecutorCheckedAt);
    Assert.Equal(CheckedAt, dto.TargetCheckedAt);
    Assert.Equal(PeriodKey, dto.LastAttemptPeriodKey);
    Assert.False(dto.LastAttemptBarrierConfirmed);
    Assert.Equal("disk full", dto.LastAttemptError);
  }

  [Fact]
  public async Task Update_verifies_the_target_with_the_task_before_saving_the_schedule()
  {
    var (controller, cfg, singleton) = Create();

    var result = await controller.Update(
      new BackupSettingsRequestDto(true, 7, $"  {TargetPath}  "), CancellationToken.None);

    Assert.IsType<OkObjectResult>(result);
    Assert.Equal([TargetPath], singleton.VerifiedPaths);
    Assert.NotNull(cfg.LastUpdate);
    Assert.Equal(TargetPath, cfg.LastUpdate!.TargetPath);
    Assert.True(cfg.LastUpdate.Enabled);
  }

  [Fact]
  public async Task Update_without_a_path_does_not_invoke_the_executor()
  {
    var (controller, cfg, singleton) = Create();

    await controller.Update(new BackupSettingsRequestDto(false, 7, "   "), CancellationToken.None);

    Assert.Empty(singleton.Calls);
    Assert.Equal("", cfg.LastUpdate!.TargetPath);
    Assert.False(cfg.LastUpdate.Enabled);
  }

  [Fact]
  public async Task Update_refusal_from_vmscfg_is_not_swallowed()
  {
    var (controller, cfg, _) = Create();
    cfg.UpdateError = new RpcException(new Status(StatusCode.FailedPrecondition, Failure));

    var ex = await Assert.ThrowsAsync<RpcException>(() =>
      controller.Update(new BackupSettingsRequestDto(true, 7, TargetPath), CancellationToken.None));
    Assert.Equal(StatusCode.FailedPrecondition, ex.StatusCode);
    Assert.Equal(Failure, ex.Status.Detail);
  }

  [Fact]
  public async Task An_unavailable_singleton_does_not_turn_into_a_silent_success()
  {
    var (controller, cfg, singleton) = Create();
    singleton.VerifyError = new RpcException(new Status(StatusCode.Unavailable, "vmssingleton down"));
    cfg.UpdateError = new RpcException(new Status(StatusCode.FailedPrecondition, Failure));

    var ex = await Assert.ThrowsAsync<RpcException>(() =>
      controller.Update(new BackupSettingsRequestDto(true, 7, TargetPath), CancellationToken.None));
    Assert.Equal(StatusCode.FailedPrecondition, ex.StatusCode);
    Assert.Single(singleton.Calls);
  }
}
