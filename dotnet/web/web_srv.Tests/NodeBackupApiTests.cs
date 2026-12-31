using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Vms.Cfg;
using web_srv.Controllers;

namespace web_srv.Tests;

public sealed class NodeBackupApiTests
{
  private const string ServerId = "vms-east";
  private const string TargetPath = "/mnt/node-backups";
  private static readonly DateTime ObservedAt = new(2026, 12, 31, 10, 0, 0, DateTimeKind.Utc);

  private static AsyncUnaryCall<T> Unary<T>(Task<T> response) => new(
    response, Task.FromResult(new Metadata()), () => Status.DefaultSuccess, () => [], () => { });

  private sealed class ScriptedCfg : CfgService.CfgServiceClient
  {
    public NodeBackupSettingsState State { get; set; } = new()
    {
      ServerId = ServerId,
      Enabled = true,
      PeriodDays = 3,
      TargetPath = TargetPath,
      Report = new NodeBackupExecutionState
      {
        Enabled = true,
        PeriodDays = 3,
        TargetPath = TargetPath,
        TargetVerifiedPath = TargetPath,
        TargetVerifiedAt = Timestamp.FromDateTime(ObservedAt),
        ExecutorState = "ready",
        TargetState = "verified",
        LastPeriodKey = "p3-100",
        LastRunState = "succeeded",
        LastRunAt = Timestamp.FromDateTime(ObservedAt),
        LastBundlePath = "/mnt/node-backups/node-vms-p3-100.tvmb",
        ObservedAt = Timestamp.FromDateTime(ObservedAt),
        Ready = true,
      },
    };
    public UpdateNodeBackupSettingsRequest? LastUpdate { get; private set; }
    public Exception? UpdateError { get; set; }

    public ScriptedCfg() : base(Dapr.Client.DaprClient.CreateInvocationInvoker("fake-cfg")) { }

    public override AsyncUnaryCall<NodeBackupSettingsState> GetNodeBackupSettingsAsync(
      NodeBackupSettingsRequest request, CallOptions options) =>
      Unary(Task.FromResult(State));

    public override AsyncUnaryCall<NodeBackupSettingsState> UpdateNodeBackupSettingsAsync(
      UpdateNodeBackupSettingsRequest request, CallOptions options)
    {
      LastUpdate = request;
      if (UpdateError is not null)
        return Unary<NodeBackupSettingsState>(Task.FromException<NodeBackupSettingsState>(UpdateError));
      return Unary(Task.FromResult(State));
    }
  }

  private static (DeploymentController Controller, ScriptedCfg Cfg) Create()
  {
    var cfg = new ScriptedCfg();
    var controller = new DeploymentController(cfg, NullLogger<DeploymentController>.Instance)
    {
      ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() },
    };
    return (controller, cfg);
  }

  [Fact]
  public async Task Get_returns_desired_settings_and_the_reported_backup_state()
  {
    var (controller, _) = Create();
    var result = await controller.GetNodeBackup(ServerId, CancellationToken.None);
    var ok = Assert.IsType<OkObjectResult>(result);
    var dto = Assert.IsType<NodeBackupStateDto>(ok.Value);
    Assert.True(dto.Enabled);
    Assert.Equal(3, dto.PeriodDays);
    Assert.Equal(TargetPath, dto.TargetPath);
    Assert.True(dto.TargetVerified);
    Assert.Equal(TargetPath, dto.TargetVerifiedPath);
    Assert.True(dto.Ready);
    Assert.Equal("p3-100", dto.LastPeriodKey);
    Assert.Equal("succeeded", dto.LastRunState);
    Assert.Equal("/mnt/node-backups/node-vms-p3-100.tvmb", dto.LastBundlePath);
    Assert.Equal(ObservedAt, dto.ObservedAt);
  }

  [Fact]
  public async Task Update_trims_the_target_and_maps_vmscfg_refusals_to_clear_statuses()
  {
    var (controller, cfg) = Create();
    var ok = await controller.UpdateNodeBackup(
      ServerId, new BackupSettingsRequestDto(true, 3, $"  {TargetPath}  "), CancellationToken.None);
    Assert.IsType<OkObjectResult>(ok);
    Assert.Equal(TargetPath, cfg.LastUpdate!.TargetPath);
    Assert.Equal(ServerId, cfg.LastUpdate.ServerId);

    cfg.UpdateError = new RpcException(new Status(StatusCode.FailedPrecondition, "target not verified"));
    var conflict = await controller.UpdateNodeBackup(
      ServerId, new BackupSettingsRequestDto(true, 3, TargetPath), CancellationToken.None);
    var conflictResult = Assert.IsType<ConflictObjectResult>(conflict);
    Assert.Contains("not verified", conflictResult.Value!.ToString());

    cfg.UpdateError = new RpcException(new Status(StatusCode.NotFound, "node is not registered"));
    var missing = await controller.UpdateNodeBackup(
      ServerId, new BackupSettingsRequestDto(false, 3, ""), CancellationToken.None);
    Assert.IsType<NotFoundObjectResult>(missing);
  }
}
