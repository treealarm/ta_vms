using Grpc.Core;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;
using Vms.Cfg;

namespace VmsCfg;

/// <summary>
/// Camera configuration writes that announce themselves the way an administrator's save does: the
/// camera itself with its storage default, and the PTZ binding and policy that aim one camera with
/// another.
/// </summary>
/// <remarks>
/// A service of its own rather than methods of <see cref="CfgServiceImpl"/> because the demo
/// installer writes through it, and the gRPC service depends on the installer (its demo button
/// calls it) — so the installer cannot depend on the service back.
/// </remarks>
public sealed class CameraConfigService(
  CameraStorage storage,
  NodeRegistry nodes,
  StorageDb storageDb,
  IDbContextFactory<VmsCfgDbContext> dbFactory,
  IDeviceConfigNotifier deviceNotifier,
  ILogger<CameraConfigService> logger,
  DeploymentProfile? profile = null)
{
  private readonly DeploymentProfile _profile = profile ?? DeploymentProfile.FromEnvironment();

  /// <summary>
  /// Writes a camera the way an administrator's save does — the registry row, the camera detail,
  /// the default storage and the announcements — for a caller with no call context: the demo
  /// installer provisioning the demo's cameras.
  /// </summary>
  public async Task<OperationStatus> ConfigureCameraAsync(CameraSetup request, CancellationToken ct)
  {
    var validation = await ValidateAsync(request, ct);
    if (validation is not null)
      return new OperationStatus { Success = false, Message = validation };

    var enabled = true;

    await using var db = await dbFactory.CreateDbContextAsync(ct);
    await using var tx = await db.Database.BeginTransactionAsync(ct);
    var existing = await db.Devices.FirstOrDefaultAsync(d => d.Id == request.CameraId, ct);
    var result = await WriteAsync(
      db, request, enabled, existing?.InstanceAppId, ct);
    await tx.CommitAsync(ct);

    await AfterCommitAsync(result, ct);
    await deviceNotifier.NotifyAsync(
      DeviceKinds.Camera,
      DeviceKinds.Onvif,
      [request.CameraId],
      DeviceConfigNotifier.Containers(result.OldServer, result.ContainerId),
      ct);

    return new OperationStatus { Success = true };
  }

  /// <summary>
  /// The in-transaction write: the device row and the camera detail commit together. The caller
  /// owns the transaction and has already resolved the instance assignment.
  /// </summary>
  internal async Task<CameraWriteResult> WriteAsync(
    VmsCfgDbContext db,
    CameraSetup request,
    bool enabled,
    string? instanceAppId,
    CancellationToken ct)
  {
    var existing = await db.Devices.FirstOrDefaultAsync(d => d.Id == request.CameraId, ct);
    var oldServer = await db.CameraSetups.AsNoTracking()
      .Where(c => c.CameraId == request.CameraId)
      .Select(c => c.ServerId)
      .FirstOrDefaultAsync(ct);
    // The new Site fences every server change through its move operation; the shared-configuration
    // contours (dev, legacy standalone) keep the baseline update path until 47i.
    if (_profile.NewSiteProfile
        && existing is not null
        && !string.Equals(oldServer, request.ServerId, StringComparison.Ordinal))
      throw new RpcException(new Status(
        StatusCode.FailedPrecondition,
        "moving a camera between nodes is a Site move operation; use BeginCameraMove"));

    var stored = existing is null
      ? null
      : (await storage.GetCameraConfigAsync(request.CameraId, ct)).Setup;
    var normalized = CameraConfigFingerprint.Normalize(request, stored);

    var configChanged = stored is null
      || !string.Equals(
        CameraConfigFingerprint.Of(stored),
        CameraConfigFingerprint.Of(normalized),
        StringComparison.Ordinal);
    var toggled = existing is not null && existing.Enabled != enabled;

    if (existing is null)
    {
      existing = new DbDevice
      {
        Id = request.CameraId,
        Kind = DeviceKinds.Camera,
        Integration = DeviceKinds.Onvif,
        Name = normalized.Name ?? string.Empty,
        Enabled = enabled,
        Generation = Guid.NewGuid(),
        ConfigRevision = 1,
        CreatedAt = DateTime.UtcNow,
        InstanceAppId = instanceAppId,
      };
      db.Devices.Add(existing);
      await db.SaveChangesAsync(ct);

      // The FK from camera_setup to device needs the registry row before the raw upsert.
      await SetupCameraAsync(storage, normalized, Connection(db), Transaction(db), ct);

      // The default storage commits together with the camera when a volume is ready; otherwise
      // the durable request stays and the repeatable completion finishes it later. MediaMTX is
      // not required for recording and is not part of this decision.
      var assigned = await storageDb.AssignDefaultStorageInCreateAsync(db, request.CameraId, ct);
      if (assigned is null)
      {
        await storageDb.MarkDefaultStoragePendingAsync(
          request.CameraId, Connection(db), Transaction(db), ct);
        logger.LogWarning(
          "Camera '{CameraId}' has no compatible enabled storage yet; default storage assignment stays pending",
          request.CameraId);
      }

      return new CameraWriteResult(
        existing, oldServer, normalized.ServerId ?? string.Empty,
        Created: true, Deleted: false, Camera: normalized);
    }

    existing.Name = normalized.Name ?? string.Empty;
    existing.Enabled = enabled;
    existing.InstanceAppId = instanceAppId;

    if (configChanged || toggled)
      existing.ConfigRevision++;

    await db.SaveChangesAsync(ct);

    if (configChanged)
    {
      await SetupCameraAsync(storage, normalized, Connection(db), Transaction(db), ct);
    }

    return new CameraWriteResult(
      existing, oldServer, normalized.ServerId ?? string.Empty,
      Created: false, Deleted: false, Camera: normalized);
  }

  // Storage and destination invariants (storage owner, explicit MediaMTX allowed on the camera's
  // node) are checked by CameraStorage inside the caller's transaction; surface their refusal as a
  // stated FailedPrecondition to gRPC callers instead of an unknown server error.
  private static async Task SetupCameraAsync(
    CameraStorage storage, CameraSetup camera, NpgsqlConnection connection, NpgsqlTransaction tx,
    CancellationToken ct)
  {
    try
    {
      await storage.SetupCameraAsync(camera, connection, tx, ct);
    }
    catch (InvalidOperationException ex)
    {
      throw new RpcException(new Status(StatusCode.FailedPrecondition, ex.Message));
    }
  }

  internal async Task<CameraWriteResult> SetEnabledAsync(
    VmsCfgDbContext db,
    DbDevice row,
    bool enabled,
    CancellationToken ct)
  {
    var serverId = await db.CameraSetups.AsNoTracking()
      .Where(c => c.CameraId == row.Id)
      .Select(c => c.ServerId)
      .FirstOrDefaultAsync(ct) ?? string.Empty;

    if (row.Enabled != enabled)
    {
      row.Enabled = enabled;
      row.ConfigRevision++;
      await db.SaveChangesAsync(ct);
    }

    return new CameraWriteResult(
      row, serverId, serverId, Created: false, Deleted: false, Camera: null);
  }

  internal async Task<CameraWriteResult> DeleteAsync(
    VmsCfgDbContext db,
    DbDevice row,
    CancellationToken ct)
  {
    var serverId = await db.CameraSetups.AsNoTracking()
      .Where(c => c.CameraId == row.Id)
      .Select(c => c.ServerId)
      .FirstOrDefaultAsync(ct) ?? string.Empty;

    // The camera_setup foreign key cascades, taking the streams, states, schedules, settings and
    // observations with it.
    db.Devices.Remove(row);
    await db.SaveChangesAsync(ct);

    return new CameraWriteResult(
      row, serverId, serverId, Created: false, Deleted: true, Camera: null);
  }

  internal async Task AfterCommitAsync(CameraWriteResult result, CancellationToken ct)
  {
    if (result.Created)
      await CompletePendingStorageAssignmentsAsync([result.Device.Id], ct);
  }

  /// <summary>
  /// Completes the default storage assignment requested when a camera was created without a
  /// compatible volume. Repeatable and safe after a restart: the assignment, the camera's new
  /// configuration revision and the removal of the durable request commit in one transaction;
  /// the announcement is best-effort and a lost signal is recovered by the periodic resync.
  /// </summary>
  /// <remarks>
  /// A camera without a storage records nothing and cannot receive an archive import — the failure
  /// only surfaces much later as "no writable storage". An explicit assignment is still respected:
  /// this only fills a gap, and only when a compatible enabled storage exists. A storage belongs to
  /// one node, so the compatible selection and the ownership check share one transaction.
  /// </remarks>
  public async Task<IReadOnlyList<string>> CompletePendingStorageAssignmentsAsync(
    IReadOnlyList<string>? cameraIds,
    CancellationToken ct)
  {
    try
    {
      var completed = await storageDb.CompletePendingStorageAssignmentsAsync(cameraIds, ct);
      if (completed.Count > 0)
      {
        logger.LogInformation(
          "Completed default storage assignment for camera(s) [{CameraIds}]",
          string.Join(", ", completed));
        await AnnounceCameraConfigAsync(completed, null, ct);
      }
      return completed;
    }
    catch (Exception ex)
    {
      // Never fail a camera write over the post-commit completion — the durable request stays and
      // the next sweep or restart retries it.
      logger.LogWarning(ex, "Could not complete pending default storage assignments");
      return [];
    }
  }

  private async Task<string?> ValidateAsync(CameraSetup request, CancellationToken ct)
  {
    if (!Guid.TryParse(request.CameraId, out _))
      return "camera_id must be a UUID";

    if (string.IsNullOrWhiteSpace(request.ServerId))
      return "server_id must not be empty";

    if (!await nodes.IsKnownServerAsync(request.ServerId, ct))
      return $"server_id '{request.ServerId}' is not a known media server";

    return null;
  }

  private static NpgsqlConnection Connection(VmsCfgDbContext db) =>
    (NpgsqlConnection)db.Database.GetDbConnection();

  private static NpgsqlTransaction Transaction(VmsCfgDbContext db) =>
    (NpgsqlTransaction)db.Database.CurrentTransaction!.GetDbTransaction();

  /// <summary>The policy write, for the demo installer: it has no call context.</summary>
  public async Task<OperationStatus> ConfigurePtzTrackingAsync(PtzTrackingPolicy? policy, CancellationToken ct)
  {
    if (string.IsNullOrWhiteSpace(policy?.CameraId))
      return new OperationStatus { Success = false, Message = "camera_id must not be empty" };

    var result = await storage.UpsertPtzTrackingPolicyAsync(policy, ct);
    logger.LogInformation(
      "Self-guidance for camera '{CameraId}' is now {State}",
      result.CameraId, result.Enabled ? "on" : "off");
    // The same declarative signal every other camera write sends. VmsPtzTrackingSingleton is
    // subscribed to it and reconciles its sessions against the new configuration -- which is what
    // makes switching the mode on start a camera tracking without anything else being pressed.
    await AnnounceCameraConfigAsync(result.CameraId, ct);
    return new OperationStatus { Success = true };
  }

  /// <summary>The binding write, for the demo installer: it has no call context.</summary>
  public async Task<OperationStatus> ConfigurePtzSlaveBindingAsync(PtzSlaveBinding? binding, CancellationToken ct)
  {
    if (string.IsNullOrWhiteSpace(binding?.SlaveCameraId))
      return new OperationStatus { Success = false, Message = "slave_camera_id must not be empty" };
    if (string.IsNullOrWhiteSpace(binding.MasterCameraId))
      return new OperationStatus { Success = false, Message = "master_camera_id must not be empty" };
    if (binding.MasterCameraId == binding.SlaveCameraId)
      return new OperationStatus
      {
        Success = false,
        // Not merely useless: it would have the open-loop aiming law fight the closed-loop one
        // over the same motor, each moving the picture the other is measuring.
        Message = "A camera cannot be its own master -- switch self-guidance on instead",
      };

    var result = await storage.UpsertPtzSlaveBindingAsync(binding, ct);
    logger.LogInformation(
      "Slave binding for camera '{Slave}' -> master '{Master}' upserted: {Points} point(s), method {Method}",
      result.SlaveCameraId, result.MasterCameraId, result.Points.Count, result.Method);
    await AnnounceCameraConfigAsync(result.SlaveCameraId, ct);
    return new OperationStatus { Success = true };
  }

  /// <summary>Takes a slave's binding away, for the demo's removal.</summary>
  public async Task<OperationStatus> RemovePtzSlaveBindingAsync(string slaveCameraId, CancellationToken ct)
  {
    if (string.IsNullOrWhiteSpace(slaveCameraId))
      return new OperationStatus { Success = false, Message = "slave_camera_id must not be empty" };

    var removed = await storage.RemovePtzSlaveBindingAsync(slaveCameraId, ct);
    if (removed)
    {
      logger.LogInformation("Slave binding for camera '{Slave}' removed", slaveCameraId);
      await AnnounceCameraConfigAsync(slaveCameraId, ct);
    }
    return new OperationStatus { Success = removed };
  }

  internal Task AnnounceCameraConfigAsync(string cameraId, CancellationToken ct) =>
    AnnounceCameraConfigAsync([cameraId], null, ct);

  internal async Task AnnounceCameraConfigAsync(
    IReadOnlyList<string> cameraIds,
    IReadOnlyDictionary<string, string>? oldServerIdsByCamera,
    CancellationToken ct)
  {
    if (cameraIds.Count == 0)
      return;

    try
    {
      await deviceNotifier.NotifyCameraConfigAsync(cameraIds, oldServerIdsByCamera, ct);
    }
    catch (Exception ex)
    {
      logger.LogWarning(
        ex, "Announcing camera configuration failed for [{CameraIds}]",
        string.Join(", ", cameraIds));
    }
  }
}

public sealed record CameraWriteResult(
  DbDevice Device,
  string? OldServer,
  string ContainerId,
  bool Created,
  bool Deleted,
  CameraSetup? Camera);
