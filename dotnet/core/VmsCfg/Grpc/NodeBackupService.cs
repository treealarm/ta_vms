using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using Microsoft.EntityFrameworkCore;
using Vms.Cfg;

namespace VmsCfg;

/// <summary>
/// Site-owned Node backup settings and the Link observation of the Node's local backup state
/// (plan 47d §3). The Site stores only the desired period/target per node and the last report;
/// the local task verification, period claim and execution stay on the Node's own VmsCfg. A
/// schedule may be enabled only for a target the Node has verified; the write-admission state is
/// local and keeps a restored Node read-only until the installer CLI admits it.
/// </summary>
public sealed class NodeBackupService(
  IDbContextFactory<VmsCfgDbContext> dbFactory,
  ILogger<NodeBackupService> logger,
  DeploymentProfile? profile = null)
{
  private bool RequiresExplicitAdmission => profile is { NodeProfile: true };

  public async Task<NodeBackupSettingsState> GetSettingsAsync(string serverId, CancellationToken ct)
  {
    var id = RequireServerId(serverId);
    await using var db = await dbFactory.CreateDbContextAsync(ct);
    var settings = await db.NodeBackupSettings.AsNoTracking().SingleOrDefaultAsync(s => s.ServerId == id, ct);
    var report = await db.NodeBackupReports.AsNoTracking().SingleOrDefaultAsync(r => r.ServerId == id, ct);
    var proto = new NodeBackupSettingsState
    {
      ServerId = id,
      Enabled = settings?.Enabled ?? false,
      PeriodDays = settings?.PeriodDays ?? 7,
      TargetPath = settings?.TargetPath ?? string.Empty,
    };
    if (report is not null) proto.Report = ToProto(report);
    return proto;
  }

  public async Task<NodeBackupSettingsState> UpdateSettingsAsync(
    string serverId, bool enabled, int periodDays, string? targetPath, CancellationToken ct)
  {
    var id = RequireServerId(serverId);
    if (periodDays is < 1 or > 365)
      throw new RpcException(new Status(StatusCode.InvalidArgument, "period_days must be between 1 and 365"));
    var path = (targetPath ?? string.Empty).Trim();
    if (path.Length > 0 && !Path.IsPathFullyQualified(path))
      throw new RpcException(new Status(StatusCode.InvalidArgument,
        "a Node backup target must be an absolute path on the node"));
    await using var db = await dbFactory.CreateDbContextAsync(ct);
    if (!await db.MediaServerNodes.AsNoTracking().AnyAsync(n => n.ServerId == id, ct))
      throw new RpcException(new Status(StatusCode.NotFound, $"node '{id}' is not registered"));
    if (enabled)
    {
      if (path.Length == 0)
        throw new RpcException(new Status(StatusCode.InvalidArgument,
          "a backup target storage path is required when backups are enabled"));
      var report = await db.NodeBackupReports.AsNoTracking()
        .SingleOrDefaultAsync(r => r.ServerId == id, ct);
      var verified = report is not null &&
        report.TargetState == BackupStates.TargetVerified &&
        report.TargetVerifiedAt is not null &&
        string.Equals(report.TargetVerifiedPath, path, StringComparison.Ordinal);
      if (!verified)
        throw new RpcException(new Status(StatusCode.FailedPrecondition,
          $"Node backup target '{path}' is not verified by the node's backup task yet; " +
          "wait for the node to report it verified before enabling the schedule"));
    }
    var row = await db.NodeBackupSettings.SingleOrDefaultAsync(s => s.ServerId == id, ct);
    if (row is null)
    {
      row = new DbNodeBackupSettings { ServerId = id };
      db.NodeBackupSettings.Add(row);
    }
    row.Enabled = enabled;
    row.PeriodDays = periodDays;
    row.TargetPath = path;
    row.UpdatedAt = DateTime.UtcNow;
    // The generation trigger bumps this node's config generation in the same transaction.
    await db.SaveChangesAsync(ct);
    logger.LogInformation(
      "Node backup settings saved for '{ServerId}': enabled={Enabled}, periodDays={PeriodDays}, target={Target}",
      id, enabled, periodDays, path);
    return await GetSettingsAsync(id, ct);
  }

  public async Task<OperationStatus> ReportStatusAsync(
    string serverId, NodeBackupExecutionState state, CancellationToken ct)
  {
    var id = RequireServerId(serverId);
    if (state is null)
      throw new RpcException(new Status(StatusCode.InvalidArgument, "node backup state is required"));
    await using var db = await dbFactory.CreateDbContextAsync(ct);
    if (!await db.MediaServerNodes.AsNoTracking().AnyAsync(n => n.ServerId == id, ct))
      return new OperationStatus { Success = false, Message = $"node '{id}' is not registered" };
    var observed = state.ObservedAt is { } ts
      ? DateTime.SpecifyKind(ts.ToDateTime(), DateTimeKind.Utc)
      : DateTime.UtcNow;
    var row = await db.NodeBackupReports.SingleOrDefaultAsync(r => r.ServerId == id, ct);
    if (row is null)
    {
      row = new DbNodeBackupReport { ServerId = id };
      db.NodeBackupReports.Add(row);
    }
    row.Enabled = state.Enabled;
    row.PeriodDays = state.PeriodDays is >= 1 and <= 365 ? state.PeriodDays : 7;
    row.TargetPath = (state.TargetPath ?? string.Empty).Trim();
    row.TargetVerifiedPath = (state.TargetVerifiedPath ?? string.Empty).Trim();
    row.TargetVerifiedAt = state.TargetVerifiedAt is { } verified
      ? DateTime.SpecifyKind(verified.ToDateTime(), DateTimeKind.Utc)
      : null;
    row.ExecutorState = SiteBackupService.NormalizeExecutorStateForReport(state.ExecutorState);
    row.ExecutorDetail = Shorten(state.ExecutorDetail, 500);
    row.TargetState = SiteBackupService.NormalizeTargetStateForReport(state.TargetState);
    row.TargetDetail = Shorten(state.TargetDetail, 500);
    row.LastPeriodKey = Shorten(state.LastPeriodKey, 128);
    row.LastRunState = Shorten(state.LastRunState, 32);
    row.LastRunAt = state.LastRunAt is { } ranAt
      ? DateTime.SpecifyKind(ranAt.ToDateTime(), DateTimeKind.Utc)
      : null;
    row.LastBundlePath = Shorten(state.LastBundlePath, 1024);
    row.LastError = Shorten(state.LastError, 500);
    row.ObservedAt = observed;
    await db.SaveChangesAsync(ct);
    return new OperationStatus { Success = true };
  }

  public async Task<NodeWriteAdmissionState> GetWriteAdmissionAsync(CancellationToken ct)
  {
    await using var db = await dbFactory.CreateDbContextAsync(ct);
    var row = await db.NodeWriteAdmissions.AsNoTracking().SingleOrDefaultAsync(a => a.Id == 1, ct);
    // The admission row is mandatory on a Node. A missing row is not a permission to write:
    // fail closed with a diagnostic rather than silently treating it as admitted.
    var missingState = RequiresExplicitAdmission ? "read_only" : "admitted";
    var missingDetail = RequiresExplicitAdmission
      ? "node write admission row is missing; writes require explicit admission"
      : string.Empty;
    var state = new NodeWriteAdmissionState
    {
      State = row?.State ?? missingState,
      Detail = row?.Detail ?? missingDetail,
      RestoreAttemptId = row?.RestoreAttemptId ?? string.Empty,
      BundleOwnerId = row?.BundleOwnerId ?? string.Empty,
      BundlePeriodKey = row?.BundlePeriodKey ?? string.Empty,
      ActiveGeneration = row?.ActiveGeneration is > 0 ? (ulong)row.ActiveGeneration.Value : 0,
      ActiveSha256 = row?.ActiveSha256 ?? string.Empty,
    };
    if (row?.UpdatedAt is { } updated)
      state.UpdatedAt = Timestamp.FromDateTime(DateTime.SpecifyKind(updated, DateTimeKind.Utc));
    return state;
  }

  public async Task<string> GetWriteAdmissionStateStringAsync(CancellationToken ct)
  {
    await using var db = await dbFactory.CreateDbContextAsync(ct);
    var state = await db.NodeWriteAdmissions.AsNoTracking()
      .Where(a => a.Id == 1).Select(a => a.State).SingleOrDefaultAsync(ct);
    return state ?? (RequiresExplicitAdmission ? "read_only" : "admitted");
  }

  private static string RequireServerId(string serverId)
  {
    var id = (serverId ?? string.Empty).Trim();
    if (id.Length == 0)
      throw new RpcException(new Status(StatusCode.InvalidArgument, "server_id is required"));
    return id;
  }

  private static string Shorten(string? value, int max)
  {
    var text = (value ?? string.Empty).Trim();
    return text.Length <= max ? text : text[..max] + "…";
  }

  internal static NodeBackupExecutionState ToProto(DbNodeBackupReport report)
  {
    var verified = report.TargetPath.Length > 0 &&
      report.TargetState == BackupStates.TargetVerified &&
      report.TargetVerifiedAt is not null &&
      string.Equals(report.TargetVerifiedPath, report.TargetPath, StringComparison.Ordinal);
    var state = new NodeBackupExecutionState
    {
      Enabled = report.Enabled,
      PeriodDays = report.PeriodDays,
      TargetPath = report.TargetPath,
      TargetVerifiedPath = report.TargetVerifiedPath,
      ExecutorState = report.ExecutorState,
      ExecutorDetail = report.ExecutorDetail,
      TargetState = report.TargetPath.Length == 0
        ? BackupStates.TargetNotConfigured
        : report.TargetState,
      TargetDetail = report.TargetDetail,
      LastPeriodKey = report.LastPeriodKey,
      LastRunState = report.LastRunState,
      LastBundlePath = report.LastBundlePath,
      LastError = report.LastError,
      Ready = report.ExecutorState == BackupStates.ExecutorReady && verified,
      ObservedAt = Timestamp.FromDateTime(DateTime.SpecifyKind(report.ObservedAt, DateTimeKind.Utc)),
    };
    if (report.TargetVerifiedAt is { } verifiedAt)
      state.TargetVerifiedAt = Timestamp.FromDateTime(
        DateTime.SpecifyKind(verifiedAt, DateTimeKind.Utc));
    if (report.LastRunAt is { } ranAt)
      state.LastRunAt = Timestamp.FromDateTime(DateTime.SpecifyKind(ranAt, DateTimeKind.Utc));
    return state;
  }
}
