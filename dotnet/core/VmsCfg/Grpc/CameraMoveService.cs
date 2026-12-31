using Microsoft.EntityFrameworkCore;

namespace VmsCfg;

public static class CameraMovePhases
{
  public const string Preparing = "preparing";
  public const string StoppingOld = "stopping_old";
  public const string Completed = "completed";
  public const string Cancelled = "cancelled";
  public const string Failed = "failed";
}

public sealed record CameraMoveConfirmation(
  string ServerId,
  string ExecutorId,
  long AssignmentRevision,
  string Error,
  DateTime UpdatedAt);

public sealed record CameraMoveSnapshot(
  Guid MoveId,
  string CameraId,
  string FromServerId,
  string ToServerId,
  long AssignmentRevision,
  IReadOnlyList<string> TargetStorageIds,
  IReadOnlyList<string> RequiredExecutors,
  string Phase,
  string Detail,
  DateTime CreatedAt,
  DateTime UpdatedAt,
  DateTime? CompletedAt,
  DateTime? CancelledAt,
  IReadOnlyList<CameraMoveConfirmation> Confirmations);

public sealed record CameraAssignmentExecutorStopReport(
  string ExecutorId, string Error, DateTime? UpdatedAt);

public sealed record CameraAssignmentStopReport(
  Guid MoveId,
  string CameraId,
  long AssignmentRevision,
  bool Complete,
  IReadOnlyList<CameraAssignmentExecutorStopReport> Executors);

/// <summary>
/// Site-owned camera move operation (plan 47d §3). A move allocates the next monotonic camera
/// assignment revision and fences the old Node first; the new Node is allowed to execute the
/// camera only after every required old executor has durably confirmed it stopped. There is no
/// timer: heartbeat expiry never releases the barrier. A newer declaration (cancel or a new move)
/// cancels an unfinished operation by advancing the revision again after inspecting the phase.
/// </summary>
public sealed class CameraMoveService(
  IDbContextFactory<VmsCfgDbContext> dbFactory,
  IDeviceConfigNotifier notifier,
  ILogger<CameraMoveService> logger)
{
  private const string CameraKind = "camera";
  private const string ActiveDeviceStatus = "active";
  private const int MaxDetailLength = 2000;

  public async Task<CameraMoveSnapshot> BeginAsync(
    string cameraId,
    string toServerId,
    IReadOnlyList<string>? requestedStorageIds,
    CancellationToken ct)
  {
    if (!Guid.TryParse(cameraId, out var cameraGuid))
      throw new InvalidOperationException("camera_id must be a UUID");
    cameraId = cameraGuid.ToString("D");
    toServerId = (toServerId ?? string.Empty).Trim();
    if (toServerId.Length == 0)
      throw new InvalidOperationException("to_server_id must not be empty");

    await using var db = await dbFactory.CreateDbContextAsync(ct);
    await using var tx = await db.Database.BeginTransactionAsync(ct);
    await StorageLocks.AcquireCameraAsync(db, cameraId, ct);

    var camera = await db.CameraSetups.SingleOrDefaultAsync(c => c.CameraId == cameraId, ct)
      ?? throw new KeyNotFoundException($"camera '{cameraId}' is not known");
    _ = await RequireActiveCameraDeviceAsync(db, cameraId, ct);

    var fromServerId = camera.ServerId;
    if (string.Equals(fromServerId, toServerId, StringComparison.Ordinal))
      throw new InvalidOperationException($"camera '{cameraId}' already belongs to node '{toServerId}'");

    var fromNode = await db.MediaServerNodes.AsNoTracking()
      .SingleOrDefaultAsync(n => n.ServerId == fromServerId && n.Active, ct)
      ?? throw new InvalidOperationException($"source node '{fromServerId}' is not active");
    _ = await RequireActiveTargetNodeAsync(db, toServerId, ct);

    await RequireMediaMtxAllowedAsync(db, camera, toServerId, ct);
    await RequireMoveDependenciesCompatibleAsync(db, camera, toServerId, ct);

    var activeMoves = await db.CameraMoveOperations
      .Where(m => m.CameraId == cameraId &&
                  (m.Phase == CameraMovePhases.Preparing || m.Phase == CameraMovePhases.StoppingOld))
      .ToListAsync(ct);
    var now = DateTime.UtcNow;
    long baseRevision = camera.AssignmentRevision;
    foreach (var active in activeMoves)
    {
      active.Phase = CameraMovePhases.Cancelled;
      active.Detail = Truncate("cancelled by a newer move declaration");
      active.CancelledAt = now;
      active.UpdatedAt = now;
      baseRevision = Math.Max(baseRevision, active.AssignmentRevision);
    }
    if (activeMoves.Count > 0)
      baseRevision++;

    var targetStorageIds = await ChooseTargetStoragesAsync(
      db, cameraId, toServerId, requestedStorageIds, ct);
    var oldStorageIds = await db.CameraStorages.AsNoTracking()
      .Where(cs => cs.CameraId == cameraId)
      .Select(cs => cs.StorageId)
      .ToListAsync(ct);
    await StorageLocks.AcquireStoragesAsync(
      db, oldStorageIds.Concat(targetStorageIds.Select(id => id.ToString("D"))), ct);
    await ValidateMoveTargetAsync(db, cameraId, toServerId, targetStorageIds, ct);

    var newRevision = baseRevision + 1;
    camera.AssignmentRevision = newRevision;
    await CameraStorage.BumpConfigRevisionsAsync(db, [cameraId], ct);

    var operation = new DbCameraMoveOperation
    {
      MoveId = Guid.NewGuid(),
      CameraId = cameraId,
      FromServerId = fromServerId,
      ToServerId = toServerId,
      AssignmentRevision = newRevision,
      TargetStorageIds = targetStorageIds,
      RequiredExecutors = RequiredExecutors(fromNode),
      Phase = CameraMovePhases.StoppingOld,
      Detail = string.Empty,
      CreatedAt = now,
      UpdatedAt = now,
    };
    db.CameraMoveOperations.Add(operation);
    await db.SaveChangesAsync(ct);
    await tx.CommitAsync(ct);
    logger.LogInformation(
      "Camera {CameraId} move {MoveId} started: {From} -> {To} at assignment revision {Revision}; waiting for {Executors}",
      cameraId, operation.MoveId, fromServerId, toServerId, newRevision,
      string.Join(", ", operation.RequiredExecutors));
    return await LoadSnapshotAsync(operation.MoveId, ct)
      ?? throw new InvalidOperationException("camera move operation disappeared after commit");
  }

  public async Task<CameraMoveSnapshot?> GetAsync(
    Guid? moveId, string? cameraId, CancellationToken ct)
  {
    await using var db = await dbFactory.CreateDbContextAsync(ct);
    DbCameraMoveOperation? operation;
    if (moveId is { } id)
    {
      operation = await db.CameraMoveOperations.AsNoTracking()
        .SingleOrDefaultAsync(m => m.MoveId == id, ct);
    }
    else
    {
      if (!Guid.TryParse(cameraId, out var cameraGuid))
        return null;
      var normalized = cameraGuid.ToString("D");
      operation = await db.CameraMoveOperations.AsNoTracking()
        .Where(m => m.CameraId == normalized)
        .OrderByDescending(m => m.CreatedAt)
        .FirstOrDefaultAsync(ct);
    }
    if (operation is null)
      return null;
    var confirmations = await db.CameraMoveStopConfirmations.AsNoTracking()
      .Where(c => c.MoveId == operation.MoveId)
      .OrderBy(c => c.ServerId).ThenBy(c => c.ExecutorId)
      .ToListAsync(ct);
    return ToSnapshot(operation, confirmations);
  }

  public async Task<CameraMoveSnapshot> CancelAsync(Guid moveId, CancellationToken ct)
  {
    await using var db = await dbFactory.CreateDbContextAsync(ct);
    await using var tx = await db.Database.BeginTransactionAsync(ct);
    var initial = await db.CameraMoveOperations.AsNoTracking()
      .SingleOrDefaultAsync(m => m.MoveId == moveId, ct)
      ?? throw new KeyNotFoundException($"camera move '{moveId}' is not known");
    await StorageLocks.AcquireCameraAsync(db, initial.CameraId, ct);
    var operation = await db.CameraMoveOperations.SingleAsync(m => m.MoveId == moveId, ct);
    if (operation.Phase == CameraMovePhases.Completed)
      throw new InvalidOperationException("a completed camera move cannot be cancelled");
    if (operation.Phase == CameraMovePhases.Cancelled)
    {
      await tx.CommitAsync(ct);
      return (await LoadSnapshotAsync(moveId, ct))!;
    }
    if (operation.Phase == CameraMovePhases.Preparing
        || operation.Phase == CameraMovePhases.StoppingOld
        || operation.Phase == CameraMovePhases.Failed)
    {
      var camera = await db.CameraSetups.SingleOrDefaultAsync(c => c.CameraId == operation.CameraId, ct)
        ?? throw new InvalidOperationException("camera no longer exists");
      if (!string.Equals(camera.ServerId, operation.FromServerId, StringComparison.Ordinal))
        throw new InvalidOperationException(
          "camera is no longer on the move's source node; the move must be reconciled by its owner");
      if (camera.AssignmentRevision < operation.AssignmentRevision)
        camera.AssignmentRevision = operation.AssignmentRevision;
      camera.AssignmentRevision++;
      await CameraStorage.BumpConfigRevisionsAsync(db, [camera.CameraId], ct);
      var now = DateTime.UtcNow;
      operation.Phase = CameraMovePhases.Cancelled;
      operation.Detail = Truncate("cancelled by a new declaration");
      operation.CancelledAt = now;
      operation.UpdatedAt = now;
      await db.SaveChangesAsync(ct);
      await tx.CommitAsync(ct);
      logger.LogInformation(
        "Camera {CameraId} move {MoveId} cancelled; new assignment revision {Revision}",
        operation.CameraId, operation.MoveId, camera.AssignmentRevision);
      return (await LoadSnapshotAsync(moveId, ct))!;
    }
    await tx.CommitAsync(ct);
    return (await LoadSnapshotAsync(moveId, ct))!;
  }

  public async Task RecordNodeReportAsync(
    string serverId,
    IReadOnlyList<CameraAssignmentStopReport> stops,
    CancellationToken ct)
  {
    foreach (var stop in stops ?? [])
      await RecordStopAndAdvanceAsync(serverId, stop, ct);
  }

  private async Task RecordStopAndAdvanceAsync(
    string serverId,
    CameraAssignmentStopReport stop,
    CancellationToken ct)
  {
    if (stop.MoveId == Guid.Empty || !Guid.TryParse(stop.CameraId, out var cameraGuid)
        || stop.AssignmentRevision <= 0)
      return;
    var cameraId = cameraGuid.ToString("D");

    await using var db = await dbFactory.CreateDbContextAsync(ct);
    await using var tx = await db.Database.BeginTransactionAsync(ct);
    var probe = await db.CameraMoveOperations.AsNoTracking()
      .SingleOrDefaultAsync(m => m.MoveId == stop.MoveId, ct);
    if (probe is null)
    {
      await tx.CommitAsync(ct);
      return;
    }
    await StorageLocks.AcquireCameraAsync(db, probe.CameraId, ct);
    var operation = await db.CameraMoveOperations.SingleAsync(m => m.MoveId == stop.MoveId, ct);
    if (operation.Phase != CameraMovePhases.StoppingOld)
    {
      await tx.CommitAsync(ct);
      return;
    }
    if (!string.Equals(operation.FromServerId, serverId, StringComparison.Ordinal)
        || !string.Equals(operation.CameraId, cameraId, StringComparison.Ordinal)
        || operation.AssignmentRevision != stop.AssignmentRevision)
    {
      await tx.CommitAsync(ct);
      return;
    }

    var now = DateTime.UtcNow;
    foreach (var executor in stop.Executors ?? [])
    {
      var executorId = (executor.ExecutorId ?? string.Empty).Trim();
      if (executorId.Length == 0)
        continue;
      var error = Truncate(executor.Error ?? string.Empty);
      var updatedAt = executor.UpdatedAt ?? now;
      var existing = await db.CameraMoveStopConfirmations.SingleOrDefaultAsync(
        c => c.MoveId == operation.MoveId && c.ServerId == serverId && c.ExecutorId == executorId, ct);
      if (existing is null)
      {
        db.CameraMoveStopConfirmations.Add(new DbCameraMoveStopConfirmation
        {
          MoveId = operation.MoveId,
          ServerId = serverId,
          ExecutorId = executorId,
          AssignmentRevision = operation.AssignmentRevision,
          Error = error,
          UpdatedAt = updatedAt,
        });
      }
      else
      {
        existing.AssignmentRevision = operation.AssignmentRevision;
        existing.Error = error;
        existing.UpdatedAt = updatedAt;
      }
    }
    await db.SaveChangesAsync(ct);

    var confirmations = await db.CameraMoveStopConfirmations.AsNoTracking()
      .Where(c => c.MoveId == operation.MoveId && c.ServerId == serverId)
      .ToListAsync(ct);
    var confirmed = confirmations
      .Where(c => c.AssignmentRevision == operation.AssignmentRevision && c.Error.Length == 0)
      .Select(c => c.ExecutorId)
      .ToHashSet(StringComparer.Ordinal);
    var complete = (operation.RequiredExecutors ?? []).All(confirmed.Contains);
    if (!complete || !stop.Complete)
    {
      await tx.CommitAsync(ct);
      return;
    }

    await SwitchToTargetAsync(db, operation, now, ct);
    await tx.CommitAsync(ct);
    if (operation.Phase == CameraMovePhases.Completed)
    {
      logger.LogInformation(
        "Camera {CameraId} move {MoveId} completed: {From} -> {To} at assignment revision {Revision}",
        operation.CameraId, operation.MoveId, operation.FromServerId, operation.ToServerId,
        operation.AssignmentRevision);
      await NotifyMovedAsync(operation, ct);
    }
    else
    {
      logger.LogWarning(
        "Camera {CameraId} move {MoveId} could not switch: {Detail}",
        operation.CameraId, operation.MoveId, operation.Detail);
    }
  }

  private static async Task SwitchToTargetAsync(
    VmsCfgDbContext db,
    DbCameraMoveOperation operation,
    DateTime now,
    CancellationToken ct)
  {
    var targetIds = operation.TargetStorageIds ?? [];
    var targetIdTexts = targetIds.Select(id => id.ToString("D")).ToList();
    var camera = await db.CameraSetups.SingleOrDefaultAsync(c => c.CameraId == operation.CameraId, ct);
    if (camera is null)
    {
      Fail(operation, "camera no longer exists", now);
      await db.SaveChangesAsync(ct);
      return;
    }
    if (!string.Equals(camera.ServerId, operation.FromServerId, StringComparison.Ordinal)
        || camera.AssignmentRevision != operation.AssignmentRevision)
    {
      Fail(operation, "camera declaration changed while the move was draining", now);
      await db.SaveChangesAsync(ct);
      return;
    }
    var oldStorageIds = await db.CameraStorages.AsNoTracking()
      .Where(cs => cs.CameraId == operation.CameraId)
      .Select(cs => cs.StorageId)
      .ToListAsync(ct);
    await StorageLocks.AcquireStoragesAsync(
      db, oldStorageIds.Concat(targetIdTexts), ct);

    CameraMoveTarget target;
    try
    {
      target = await ValidateMoveTargetAsync(
        db, operation.CameraId, operation.ToServerId, targetIds, ct);
    }
    catch (InvalidOperationException ex)
    {
      Fail(operation, ex.Message, now);
      await db.SaveChangesAsync(ct);
      return;
    }
    if (!string.Equals(target.Camera.ServerId, operation.FromServerId, StringComparison.Ordinal)
        || target.Camera.AssignmentRevision != operation.AssignmentRevision)
    {
      Fail(operation, "camera declaration changed while the move was draining", now);
      await db.SaveChangesAsync(ct);
      return;
    }
    var device = await db.Devices.SingleOrDefaultAsync(d => d.Id == operation.CameraId, ct);
    if (device is null
        || !string.Equals(device.Kind, CameraKind, StringComparison.Ordinal)
        || !string.Equals(device.Status, ActiveDeviceStatus, StringComparison.Ordinal))
    {
      Fail(operation, $"camera '{operation.CameraId}' is not active", now);
      await db.SaveChangesAsync(ct);
      return;
    }
    if (target.InstanceAppId is null && !string.IsNullOrWhiteSpace(device.InstanceAppId))
    {
      Fail(operation,
        $"camera '{operation.CameraId}' is bound to integration instance '{device.InstanceAppId}' " +
        $"and target node '{operation.ToServerId}' has no '{device.Integration}' instance placed for it",
        now);
      await db.SaveChangesAsync(ct);
      return;
    }

    await db.CameraStorages.Where(cs => cs.CameraId == operation.CameraId)
      .ExecuteDeleteAsync(ct);
    await db.Database.ExecuteSqlInterpolatedAsync($"""
      DELETE FROM camera_storage_assignment_pending
      WHERE camera_id = {operation.CameraId}::uuid;
      """, ct);
    for (var index = 0; index < targetIds.Length; index++)
    {
      db.CameraStorages.Add(new DbCameraStorage
      {
        CameraId = operation.CameraId,
        StorageId = targetIds[index].ToString("D"),
        Priority = index,
      });
    }
    camera.ServerId = operation.ToServerId;
    // The target slice names only integration instances placed on the target node; the validated
    // assignment keeps the camera's existing placed instance or moves it to the node's own one.
    device.InstanceAppId = target.InstanceAppId;
    // The move already allocated this revision while fencing the old owner; the database guard
    // recognizes the matching stopping operation and keeps it.
    camera.AssignmentRevision = operation.AssignmentRevision;
    await db.SaveChangesAsync(ct);
    await CameraStorage.BumpConfigRevisionsAsync(db, [operation.CameraId], ct);
    operation.Phase = CameraMovePhases.Completed;
    operation.Detail = string.Empty;
    operation.CompletedAt = now;
    operation.UpdatedAt = now;
    await db.SaveChangesAsync(ct);
  }

  private static void Fail(DbCameraMoveOperation operation, string detail, DateTime now)
  {
    operation.Phase = CameraMovePhases.Failed;
    operation.Detail = Truncate(detail);
    operation.UpdatedAt = now;
  }

  private async Task NotifyMovedAsync(DbCameraMoveOperation operation, CancellationToken ct)
  {
    try
    {
      await notifier.NotifyCameraConfigAsync(
        [operation.CameraId],
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
          [operation.CameraId] = operation.FromServerId,
        }, ct);
    }
    catch (Exception ex)
    {
      logger.LogWarning(
        ex, "Announcing camera {CameraId} move {MoveId} failed; periodic resync will converge",
        operation.CameraId, operation.MoveId);
    }
  }

  private sealed record CameraMoveTarget(DbCameraSetup Camera, string? InstanceAppId);

  private static async Task<DbDevice> RequireActiveCameraDeviceAsync(
    VmsCfgDbContext db, string cameraId, CancellationToken ct)
  {
    var device = await db.Devices.AsNoTracking()
      .SingleOrDefaultAsync(d => d.Id == cameraId && d.Kind == CameraKind, ct);
    if (device is null || !string.Equals(device.Status, ActiveDeviceStatus, StringComparison.Ordinal))
      throw new InvalidOperationException($"camera '{cameraId}' is not active");
    return device;
  }

  private static async Task<DbMediaServerNode> RequireActiveTargetNodeAsync(
    VmsCfgDbContext db, string toServerId, CancellationToken ct)
  {
    return await db.MediaServerNodes.AsNoTracking()
      .SingleOrDefaultAsync(n => n.ServerId == toServerId && n.Active, ct)
      ?? throw new InvalidOperationException($"target node '{toServerId}' is not active");
  }

  private static async Task<CameraMoveTarget> ValidateMoveTargetAsync(
    VmsCfgDbContext db,
    string cameraId,
    string toServerId,
    IReadOnlyList<Guid> targetStorageIds,
    CancellationToken ct)
  {
    var camera = await db.CameraSetups.AsNoTracking()
      .SingleOrDefaultAsync(c => c.CameraId == cameraId, ct)
      ?? throw new InvalidOperationException($"camera '{cameraId}' is not known");
    var device = await RequireActiveCameraDeviceAsync(db, cameraId, ct);
    var targetNode = await RequireActiveTargetNodeAsync(db, toServerId, ct);
    await RecheckTargetStoragesAsync(db, targetStorageIds, toServerId, ct);
    await RequireMediaMtxAllowedAsync(db, camera, toServerId, ct);
    await RequireMoveDependenciesCompatibleAsync(db, camera, toServerId, ct);
    var instanceAppId = await ResolveTargetInstanceAsync(db, device, targetNode, toServerId, ct);
    return new CameraMoveTarget(camera, instanceAppId);
  }

  private static async Task<string?> ResolveTargetInstanceAsync(
    VmsCfgDbContext db,
    DbDevice device,
    DbMediaServerNode targetNode,
    string toServerId,
    CancellationToken ct)
  {
    var current = device.InstanceAppId;
    if (!string.IsNullOrWhiteSpace(current)
        && await IsInstancePlacedAsync(db, device.Integration, current, toServerId, ct))
      return current;

    var candidate = (targetNode.OnvifId ?? string.Empty).Trim();
    if (candidate.Length > 0
        && await IsInstancePlacedAsync(db, device.Integration, candidate, toServerId, ct))
      return candidate;

    if (!string.IsNullOrWhiteSpace(current))
    {
      throw new InvalidOperationException(
        $"camera '{device.Id}' is bound to integration instance '{current}' and target node " +
        $"'{toServerId}' has no '{device.Integration}' instance placed for it");
    }
    return null;
  }

  private static async Task<bool> IsInstancePlacedAsync(
    VmsCfgDbContext db,
    string integrationId,
    string appId,
    string deploymentNode,
    CancellationToken ct)
  {
    return await (
      from instance in db.IntegrationInstances.AsNoTracking()
      join placement in db.IntegrationInstancePlacements.AsNoTracking()
        on instance.AppId equals placement.AppId
      where instance.IntegrationId == integrationId
        && instance.AppId == appId
        && placement.DeploymentNode == deploymentNode
      select instance.AppId).AnyAsync(ct);
  }

  private static async Task<Guid[]> ChooseTargetStoragesAsync(
    VmsCfgDbContext db,
    string cameraId,
    string toServerId,
    IReadOnlyList<string>? requestedStorageIds,
    CancellationToken ct)
  {
    var requested = (requestedStorageIds ?? [])
      .Select(id => (id ?? string.Empty).Trim())
      .Where(id => id.Length > 0)
      .ToList();
    if (requested.Count > 0)
    {
      var parsed = new List<Guid>();
      foreach (var raw in requested)
      {
        if (!Guid.TryParse(raw, out var id))
          throw new InvalidOperationException($"storage id '{raw}' is not a UUID");
        if (!parsed.Contains(id))
          parsed.Add(id);
      }
      await RecheckTargetStoragesAsync(db, parsed, toServerId, ct);
      return parsed.ToArray();
    }
    var candidates = await db.Storages.AsNoTracking()
      .Where(s => s.OwnerServerId == toServerId && !s.Disabled)
      .OrderBy(s => s.StorageId)
      .Select(s => s.StorageId)
      .ToListAsync(ct);
    if (candidates.Count == 0)
      throw new InvalidOperationException(
        $"target node '{toServerId}' has no compatible enabled storage");
    var used = await (
      from a in db.CameraStorages.AsNoTracking()
      join c in db.CameraSetups.AsNoTracking() on a.CameraId equals c.CameraId
      where c.ServerId == toServerId && candidates.Contains(a.StorageId)
      select a.StorageId).Distinct().ToListAsync(ct);
    var usedSet = used.ToHashSet(StringComparer.Ordinal);
    var chosen = candidates.FirstOrDefault(usedSet.Contains) ?? candidates[0];
    return [Guid.Parse(chosen)];
  }

  private static async Task RecheckTargetStoragesAsync(
    VmsCfgDbContext db, IReadOnlyList<Guid> storageIds, string toServerId, CancellationToken ct)
  {
    if (storageIds.Count == 0)
      throw new InvalidOperationException("a move requires at least one target storage");
    var ids = storageIds.Select(id => id.ToString("D")).ToList();
    var rows = await db.Storages.AsNoTracking()
      .Where(s => ids.Contains(s.StorageId))
      .ToListAsync(ct);
    if (rows.Count != ids.Distinct(StringComparer.Ordinal).Count())
    {
      var found = rows.Select(s => s.StorageId).ToHashSet(StringComparer.Ordinal);
      var missing = ids.First(id => !found.Contains(id));
      throw new InvalidOperationException($"storage '{missing}' was not found");
    }
    foreach (var storage in rows)
    {
      if (storage.Disabled)
        throw new InvalidOperationException($"storage '{storage.StorageId}' is disabled");
      if (!string.Equals(storage.OwnerServerId, toServerId, StringComparison.Ordinal))
        throw new InvalidOperationException(
          $"storage '{storage.StorageId}' belongs to node '{storage.OwnerServerId}', not '{toServerId}'");
    }
  }

  private static async Task RequireMediaMtxAllowedAsync(
    VmsCfgDbContext db, DbCameraSetup camera, string targetServerId, CancellationToken ct)
  {
    if (string.IsNullOrWhiteSpace(camera.MediaMtxServerId))
      return;
    if (!Guid.TryParse(camera.MediaMtxServerId, out var mtxId))
      throw new InvalidOperationException(
        $"camera '{camera.CameraId}' has an invalid MediaMTX server id");
    var id = mtxId.ToString("D");
    var row = await db.MediaMtxServers.AsNoTracking()
      .SingleOrDefaultAsync(s => s.Id == id, ct);
    if (row is null)
      throw new InvalidOperationException(
        $"camera '{camera.CameraId}' MediaMTX server '{id}' does not exist");
    if (!MediaMtxDestination.IsAllowedForNode(row.ServerId, targetServerId))
      throw new InvalidOperationException(
        $"MediaMTX server '{id}' belongs to node '{row.ServerId}' and cannot serve camera " +
        $"'{camera.CameraId}' on node '{targetServerId}'");
  }

  private static async Task RequireMoveDependenciesCompatibleAsync(
    VmsCfgDbContext db, DbCameraSetup camera, string toServerId, CancellationToken ct)
  {
    var cameraId = camera.CameraId;
    var slaveMaster = await db.PtzSlaveBindings.AsNoTracking()
      .Where(b => b.SlaveCameraId == cameraId)
      .Select(b => b.MasterCameraId)
      .FirstOrDefaultAsync(ct);
    if (!string.IsNullOrEmpty(slaveMaster))
    {
      var masterServer = await db.CameraSetups.AsNoTracking()
        .Where(c => c.CameraId == slaveMaster)
        .Select(c => c.ServerId)
        .FirstOrDefaultAsync(ct);
      if (!string.Equals(masterServer, toServerId, StringComparison.Ordinal))
        throw new InvalidOperationException(
          $"camera '{cameraId}' is bound to PTZ master '{slaveMaster}' on node '{masterServer}'; " +
          $"move the master to '{toServerId}' first or clear the binding");
    }
    var policyMaster = await db.PtzTrackingPolicies.AsNoTracking()
      .Where(p => p.CameraId == cameraId)
      .Select(p => p.MasterCameraId)
      .FirstOrDefaultAsync(ct);
    if (!string.IsNullOrWhiteSpace(policyMaster))
    {
      var masterServer = await db.CameraSetups.AsNoTracking()
        .Where(c => c.CameraId == policyMaster)
        .Select(c => c.ServerId)
        .FirstOrDefaultAsync(ct);
      if (!string.Equals(masterServer, toServerId, StringComparison.Ordinal))
        throw new InvalidOperationException(
          $"camera '{cameraId}' follows PTZ master '{policyMaster}' on node '{masterServer}'; " +
          $"move the master to '{toServerId}' first or change the policy");
    }
    var slaveOfThisMaster = await (
      from b in db.PtzSlaveBindings.AsNoTracking()
      join c in db.CameraSetups.AsNoTracking() on b.SlaveCameraId equals c.CameraId
      where b.MasterCameraId == cameraId && c.ServerId != toServerId
      select new { c.CameraId, c.ServerId }).FirstOrDefaultAsync(ct);
    if (slaveOfThisMaster is not null)
      throw new InvalidOperationException(
        $"camera '{cameraId}' is the PTZ master of '{slaveOfThisMaster.CameraId}' on node " +
        $"'{slaveOfThisMaster.ServerId}'; move the dependent camera too or clear the binding");
    var policyOfThisMaster = await (
      from p in db.PtzTrackingPolicies.AsNoTracking()
      join c in db.CameraSetups.AsNoTracking() on p.CameraId equals c.CameraId
      where p.MasterCameraId == cameraId && c.ServerId != toServerId
      select new { c.CameraId, c.ServerId }).FirstOrDefaultAsync(ct);
    if (policyOfThisMaster is not null)
      throw new InvalidOperationException(
        $"camera '{cameraId}' is the PTZ master of '{policyOfThisMaster.CameraId}' on node " +
        $"'{policyOfThisMaster.ServerId}'; move the dependent camera too or change its policy");
  }

  private static string[] RequiredExecutors(DbMediaServerNode node)
  {
    var result = new List<string>();
    void Add(string? id)
    {
      var value = (id ?? string.Empty).Trim();
      if (value.Length > 0 && !result.Contains(value, StringComparer.Ordinal))
        result.Add(value);
    }
    Add(node.ServerId);
    Add(node.FsId);
    Add(node.OnvifId);
    Add(node.AnalyticsId);
    return result.ToArray();
  }

  private async Task<CameraMoveSnapshot?> LoadSnapshotAsync(Guid moveId, CancellationToken ct)
  {
    await using var db = await dbFactory.CreateDbContextAsync(ct);
    var operation = await db.CameraMoveOperations.AsNoTracking()
      .SingleOrDefaultAsync(m => m.MoveId == moveId, ct);
    if (operation is null)
      return null;
    var confirmations = await db.CameraMoveStopConfirmations.AsNoTracking()
      .Where(c => c.MoveId == moveId)
      .OrderBy(c => c.ServerId).ThenBy(c => c.ExecutorId)
      .ToListAsync(ct);
    return ToSnapshot(operation, confirmations);
  }

  private static CameraMoveSnapshot ToSnapshot(
    DbCameraMoveOperation operation,
    IReadOnlyList<DbCameraMoveStopConfirmation> confirmations) =>
    new(
      operation.MoveId,
      operation.CameraId,
      operation.FromServerId,
      operation.ToServerId,
      operation.AssignmentRevision,
      (operation.TargetStorageIds ?? []).Select(id => id.ToString("D")).ToList(),
      operation.RequiredExecutors ?? [],
      operation.Phase,
      operation.Detail,
      operation.CreatedAt,
      operation.UpdatedAt,
      operation.CompletedAt,
      operation.CancelledAt,
      confirmations.Select(c => new CameraMoveConfirmation(
        c.ServerId, c.ExecutorId, c.AssignmentRevision, c.Error, c.UpdatedAt)).ToList());

  private static string Truncate(string value) =>
    value.Length <= MaxDetailLength ? value : value[..MaxDetailLength];
}
