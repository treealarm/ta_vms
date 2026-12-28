using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Vms.Cfg;
using web_srv.Authentication;

namespace web_srv.Controllers;

public record BackupSettingsRequestDto(bool Enabled, int PeriodDays, string? TargetPath);

public record BackupStateDto(
  bool Enabled,
  int PeriodDays,
  string TargetPath,
  bool TargetVerified,
  DateTime? TargetVerifiedAt,
  string CurrentPeriodKey,
  string? LastSuccessPeriodKey,
  DateTime? LastSuccessAt,
  string? LastSuccessBundlePath,
  string? LastAttemptPeriodKey,
  string? LastAttemptState,
  DateTime? LastAttemptStartedAt,
  string? LastAttemptError);

/// <summary>
/// Site backup schedule and status. The settings and durable per-period status live in VmsCfg; the
/// export itself is the local installer task (VmsSingleton drives it), so neither this web nor the
/// singleton ever receives database credentials.
/// </summary>
[ApiController]
[Route("api/deployment/backup")]
[Authorize(Policy = AuthPolicies.AdminOnly)]
public class SiteBackupController(
  CfgService.CfgServiceClient cfg,
  ILogger<SiteBackupController> logger) : ControllerBase
{
  private static CallOptions Options(CancellationToken ct) =>
    new(deadline: DateTime.UtcNow.AddSeconds(15), cancellationToken: ct);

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
    var settings = await cfg.UpdateBackupSettingsAsync(new UpdateBackupSettingsRequest
    {
      Enabled = body.Enabled,
      PeriodDays = body.PeriodDays,
      TargetPath = body.TargetPath ?? string.Empty,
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
    status.CurrentPeriodKey,
    status.LastSuccessPeriodKey,
    status.LastSuccessAt?.ToDateTime(),
    status.LastSuccessBundlePath,
    status.LastAttempt?.PeriodKey,
    status.LastAttempt?.State,
    status.LastAttempt?.StartedAt?.ToDateTime(),
    string.IsNullOrEmpty(status.LastAttempt?.Error) ? null : status.LastAttempt.Error);
}
