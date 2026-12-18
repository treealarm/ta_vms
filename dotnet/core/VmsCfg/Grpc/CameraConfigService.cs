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
  ILogger<CameraConfigService> logger)
{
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
      await storage.SetupCameraAsync(
        normalized, Connection(db), Transaction(db), ct);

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
      await storage.SetupCameraAsync(
        normalized, Connection(db), Transaction(db), ct);
    }

    return new CameraWriteResult(
      existing, oldServer, normalized.ServerId ?? string.Empty,
      Created: false, Deleted: false, Camera: normalized);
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
      await EnsureCameraHasStorageAsync(result.Device.Id, ct);
  }

  /// <summary>
  /// Gives a camera with no storage assignment the first configured storage.
  /// </summary>
  /// <remarks>
  /// A camera without one silently records nothing and cannot receive an archive import — the
  /// failure only surfaces much later as "no writable storage", long after whoever added the
  /// camera has moved on. An explicit assignment is still respected: this only fills a gap, and
  /// only when a storage exists to fill it with.
  /// </remarks>
  internal async Task EnsureCameraHasStorageAsync(string cameraId, CancellationToken ct)
  {
    try
    {
      var assigned = await storageDb.GetCameraStoragesAsync(cameraId, ct);
      if (assigned.Count > 0)
        return;

      var storages = await storageDb.ListStoragesAsync(ct);
      if (storages.Count == 0)
      {
        logger.LogWarning(
          "Camera '{CameraId}' has no storage assigned and none is configured — it will record nothing",
          cameraId);
        return;
      }

      var fallback = storages[0];
      await storageDb.SetCameraStoragesAsync(
        cameraId,
        [new CameraStorageAssignment { StorageId = fallback.StorageId, Priority = 0 }],
        ct);
      logger.LogInformation(
        "Camera '{CameraId}' had no storage assigned; defaulted it to '{StorageId}'",
        cameraId, fallback.StorageId);
    }
    catch (Exception ex)
    {
      // Never fail camera setup over this — the camera is still usable, just without a place to
      // record until someone assigns one.
      logger.LogWarning(ex, "Could not assign a default storage to camera '{CameraId}'", cameraId);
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

  private async Task AnnounceCameraConfigAsync(string cameraId, CancellationToken ct)
  {
    try
    {
      await storage.BumpConfigRevisionAsync([cameraId], ct);
    }
    catch (Exception ex)
    {
      logger.LogWarning(ex, "Bumping camera config_revision failed for '{CameraId}'", cameraId);
    }

    try
    {
      await deviceNotifier.NotifyCameraConfigAsync([cameraId], null, ct);
    }
    catch (Exception ex)
    {
      logger.LogWarning(ex, "Announcing camera configuration failed for '{CameraId}'", cameraId);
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
