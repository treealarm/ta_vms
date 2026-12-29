using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Vms.Cfg;
using Vms.Singleton;
using web_srv.Authentication;

namespace web_srv.Controllers;

public record BackupSettingsRequestDto(bool Enabled, int PeriodDays, string? TargetPath);

public record BackupStateDto(
  bool Enabled,
  int PeriodDays,
  string TargetPath,
  bool TargetVerified,
  DateTime? TargetVerifiedAt,
  bool Ready,
  string ExecutorState,
  string ExecutorDetail,
  DateTime? ExecutorCheckedAt,
  string TargetState,
  string TargetDetail,
  DateTime? TargetCheckedAt,
  string CurrentPeriodKey,
  string? LastSuccessPeriodKey,
  DateTime? LastSuccessAt,
  string? LastSuccessBundlePath,
  string? LastAttemptPeriodKey,
  string? LastAttemptState,
  DateTime? LastAttemptStartedAt,
  string? LastAttemptError,
  bool LastAttemptBarrierConfirmed);

/// <summary>
/// Site backup schedule and status. The settings and durable per-period status live in VmsCfg; the
/// export itself is the local installer task (VmsSingleton drives it), so neither this web nor the
/// singleton ever receives database credentials. A target is verified by that task with its own
/// rights before the schedule can be enabled.
/// </summary>
[ApiController]
[Route("api/deployment/backup")]
[Authorize(Policy = AuthPolicies.AdminOnly)]
public class SiteBackupController(
  CfgService.CfgServiceClient cfg,
  SingletonService.SingletonServiceClient singleton,
  ILogger<SiteBackupController> logger) : ControllerBase
{
  private static CallOptions Options(CancellationToken ct, int seconds = 15) =>
    new(deadline: DateTime.UtcNow.AddSeconds(seconds), cancellationToken: ct);

  [HttpGet]
  public async Task<IActionResult> Get(CancellationToken ct)
  {
    var settings = await cfg.GetBackupSettingsAsync(new Empty(), Options(ct));
    var status = await cfg.GetBackupStatusAsync(new Empty(), Options(ct));
    return Ok(ToDto(settings, status));
  }

  [HttpPut]
  public async Task<IActionResult> Update([FromBody] BackupSettingsRequestDto body, CancellationToken ct)
  {
    var path = (body.TargetPath ?? string.Empty).Trim();
    if (path.Length > 0)
    {
      // The verification runs in the local installer task, with its rights and its view of the
      // platform; the result is reported to VmsCfg by VmsSingleton. An unavailable singleton is
      // not silently treated as verified: VmsCfg refuses enabling an unverified target.
      try
      {
        var check = await singleton.VerifyBackupTargetAsync(
          new VerifyBackupTargetRequest { TargetPath = path }, Options(ct, 30));
        logger.LogInformation(
          "Backup target '{Target}' verification by '{User}': executor={Executor}, target={TargetState} {Detail}",
          path, User.Identity?.Name, check.State, check.TargetState, check.TargetDetail);
      }
      catch (RpcException ex) when (ex.StatusCode is Grpc.Core.StatusCode.Unavailable or Grpc.Core.StatusCode.DeadlineExceeded
                                    or Grpc.Core.StatusCode.Cancelled)
      {
        logger.LogWarning(ex, "Backup executor is unavailable while verifying target '{Target}'", path);
      }
    }
    var settings = await cfg.UpdateBackupSettingsAsync(new UpdateBackupSettingsRequest
    {
      Enabled = body.Enabled,
      PeriodDays = body.PeriodDays,
      TargetPath = path,
    }, Options(ct));
    logger.LogInformation("Site backup settings updated by '{User}': enabled={Enabled}, periodDays={PeriodDays}",
      User.Identity?.Name, settings.Enabled, settings.PeriodDays);
    var status = await cfg.GetBackupStatusAsync(new Empty(), Options(ct));
    return Ok(ToDto(settings, status));
  }

  private static BackupStateDto ToDto(BackupSettingsState settings, BackupStatus status) => new(
    settings.Enabled,
    settings.PeriodDays,
    settings.TargetPath,
    settings.TargetVerified,
    settings.TargetVerifiedAt?.ToDateTime(),
    settings.Ready,
    settings.ExecutorState,
    settings.ExecutorDetail,
    settings.ExecutorCheckedAt?.ToDateTime(),
    settings.TargetState,
    settings.TargetDetail,
    settings.TargetCheckedAt?.ToDateTime(),
    status.CurrentPeriodKey,
    status.LastSuccessPeriodKey,
    status.LastSuccessAt?.ToDateTime(),
    status.LastSuccessBundlePath,
    status.LastAttempt?.PeriodKey,
    status.LastAttempt?.State,
    status.LastAttempt?.StartedAt?.ToDateTime(),
    string.IsNullOrEmpty(status.LastAttempt?.Error) ? null : status.LastAttempt.Error,
    status.LastAttempt?.BarrierConfirmed ?? false);
}
