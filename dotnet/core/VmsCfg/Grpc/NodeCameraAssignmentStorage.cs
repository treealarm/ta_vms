using Microsoft.EntityFrameworkCore;
using Vms.Cfg;

namespace VmsCfg;

public sealed record NodeCameraAssignmentExecutorStop(
  string ExecutorId, string Error, DateTime UpdatedAt);

public sealed record NodeCameraAssignmentStopView(
  Guid MoveId,
  string CameraId,
  long AssignmentRevision,
  string ServerId,
  bool Complete,
  IReadOnlyList<string> RequiredExecutors,
  IReadOnlyList<NodeCameraAssignmentExecutorStop> Executors);

public sealed record NodeCameraAssignmentTailView(Guid CameraId, long AssignmentRevision);

/// <summary>
/// Durable Node-local camera assignment fences and stop confirmations (plan 47d §3). The highest
/// assignment revision seen for a camera survives restarts and never decreases, so a reissued old
/// snapshot cannot revive an old owner. An active stop hides the camera from the read contract and
/// remains until every required executor has reported it stopped, or a newer declaration resumes
/// the camera at a newer revision.
/// </summary>
public sealed class NodeCameraAssignmentService(IDbContextFactory<VmsCfgDbContext> dbFactory)
{
  public async Task<IReadOnlyList<NodeCameraAssignmentStopView>> ListAsync(
    string? serverId, CancellationToken ct)
  {
    await using var db = await dbFactory.CreateDbContextAsync(ct);
    var state = await db.NodeConfigStates.AsNoTracking().SingleOrDefaultAsync(s => s.Id == 1, ct);
    if (state is null
        || state.Status != NodeConfigApplyStatuses.Applied
        || string.IsNullOrWhiteSpace(state.ActiveServerId))
      return [];
    var server = (serverId ?? string.Empty).Trim();
    if (server.Length > 0
        && !string.Equals(server, state.ActiveServerId, StringComparison.Ordinal))
      return [];
    return await NodeCameraAssignmentStorage.ListStopsAsync(db, state.ActiveServerId, ct);
  }

  public async Task<IReadOnlyList<NodeCameraAssignmentTailView>> ListTailsAsync(
    string? serverId, CancellationToken ct)
  {
    await using var db = await dbFactory.CreateDbContextAsync(ct);
    var state = await db.NodeConfigStates.AsNoTracking().SingleOrDefaultAsync(s => s.Id == 1, ct);
    if (state is null
        || state.Status != NodeConfigApplyStatuses.Applied
        || string.IsNullOrWhiteSpace(state.ActiveServerId))
      return [];
    var server = (serverId ?? string.Empty).Trim();
    if (server.Length > 0
        && !string.Equals(server, state.ActiveServerId, StringComparison.Ordinal))
      return [];
    return await NodeCameraAssignmentStorage.ListTailsAsync(db, ct);
  }

  public Task<(bool Allowed, string Reason)> AdmitFactAsync(
    string serverId, string cameraId, ulong assignmentRevision, CancellationToken ct) =>
    AdmitFactAsync(serverId, cameraId, assignmentRevision, isFinal: true, ct);

  public async Task<(bool Allowed, string Reason)> AdmitFactAsync(
    string serverId, string cameraId, ulong assignmentRevision, bool isFinal, CancellationToken ct)
  {
    await using var db = await dbFactory.CreateDbContextAsync(ct);
    return await NodeCameraAssignmentStorage.AdmitFactAsync(
      db, serverId, cameraId, assignmentRevision, isFinal, ct);
  }

  public Task<OperationStatus> ReportAsync(
    string serverId,
    Guid moveId,
    string cameraId,
    ulong assignmentRevision,
    string executorId,
    string error,
    CancellationToken ct) =>
    NodeCameraAssignmentStorage.ReportStopAsync(
      dbFactory, serverId, moveId, cameraId, assignmentRevision, executorId, error, ct);

  public Task<OperationStatus> ReportTailDrainedAsync(
    string serverId, string cameraId, ulong assignmentRevision, CancellationToken ct) =>
    NodeCameraAssignmentStorage.ReportTailDrainedAsync(
      dbFactory, serverId, cameraId, assignmentRevision, ct);
}

public static class NodeCameraAssignmentStorage
{
  private const int MaxErrorLength = 2000;

  public static async Task SyncAsync(
    VmsCfgDbContext db,
    NodeConfigArtifactContent content,
    string serverId,
    CancellationToken ct)
  {
    var existing = (await db.NodeCameraAssignmentFences.ToListAsync(ct))
      .ToDictionary(f => f.CameraId, StringComparer.Ordinal);
    var existingSetups = (await db.CameraSetups.AsNoTracking().ToListAsync(ct))
      .ToDictionary(c => c.CameraId, StringComparer.Ordinal);
    var existingTails = (await db.NodeCameraAssignmentTails.AsNoTracking().ToListAsync(ct))
      .Select(t => (t.CameraId, t.AssignmentRevision))
      .ToHashSet();
    var closedFenceRevisions = new Dictionary<string, long>(StringComparer.Ordinal);
    foreach (var closed in content.AssignmentFences ?? [])
    {
      if (Guid.TryParse(closed.CameraId, out var closedId) && closed.AssignmentRevision <= long.MaxValue)
        closedFenceRevisions[closedId.ToString("D")] = (long)closed.AssignmentRevision;
    }
    var cameras = (content.Cameras ?? [])
      .ToDictionary(c => Uuid(c.CameraId, "camera id"), StringComparer.Ordinal);
    var now = DateTime.UtcNow;

    foreach (var camera in content.Cameras ?? [])
    {
      var cameraId = Uuid(camera.CameraId, "camera id");
      if (camera.AssignmentRevision == 0 || camera.AssignmentRevision > long.MaxValue)
        throw new NodeConfigApplyRejectedException(
          $"camera '{camera.CameraId}' has an invalid assignment revision");
      if (!string.Equals(camera.ServerId, serverId, StringComparison.Ordinal))
        throw new NodeConfigApplyRejectedException(
          $"camera '{camera.CameraId}' belongs to node '{camera.ServerId}', not '{serverId}'");
      var revision = (long)camera.AssignmentRevision;
      if (existingSetups.TryGetValue(cameraId, out var previousSetup)
          && previousSetup.AssignmentRevision > 0
          && previousSetup.AssignmentRevision != revision
          && !(existing.TryGetValue(cameraId, out var previousFence)
               && previousFence.StopMoveId is not null
               && previousFence.StopRevision == previousSetup.AssignmentRevision))
      {
        AddTail(db, existingTails, cameraId, previousSetup.AssignmentRevision, now);
      }
      if (existing.TryGetValue(cameraId, out var fence))
      {
        if (revision < fence.Revision)
          throw new NodeConfigApplyRejectedException(
            $"camera '{camera.CameraId}' assignment revision {revision} is older than local fence {fence.Revision}");
        if (fence.StopMoveId is not null)
        {
          // A newer declaration (cancellation or re-assignment) clears the old stop; an artifact
          // carrying the same revision must still include the active stop and must not silently
          // release it here.
          if (revision > fence.Revision)
          {
            fence.StopMoveId = null;
            fence.StopRevision = null;
            fence.RequiredExecutors = [];
          }
        }
        fence.Revision = revision;
        fence.UpdatedAt = now;
      }
      else
      {
        db.NodeCameraAssignmentFences.Add(new DbNodeCameraAssignmentFence
        {
          CameraId = cameraId,
          Revision = revision,
          RequiredExecutors = [],
          UpdatedAt = now,
        });
      }
    }

    foreach (var (cameraId, previousSetup) in existingSetups)
    {
      if (cameras.ContainsKey(cameraId) || previousSetup.AssignmentRevision <= 0)
        continue;
      if (Guid.TryParse(cameraId, out var cameraGuid)
          && await NodeDevicePurgeStorage.IsTombstonedAsync(db, cameraGuid, ct))
        continue;
      if (existing.TryGetValue(cameraId, out var previousFence)
          && previousFence.StopMoveId is not null
          && previousFence.StopRevision == previousSetup.AssignmentRevision)
        continue;
      if (closedFenceRevisions.TryGetValue(cameraId, out var closedRevision)
          && closedRevision >= previousSetup.AssignmentRevision)
        continue;
      AddTail(db, existingTails, cameraId, previousSetup.AssignmentRevision, now);
    }

    // Stop requests arrive with the camera still declared on this node at the newly allocated
    // revision. They must match that camera and revision exactly.
    var stopsByCamera = new Dictionary<string, NodeConfigAssignmentStop>(StringComparer.Ordinal);
    foreach (var stop in content.AssignmentStops ?? [])
    {
      if (!Guid.TryParse(stop.MoveId, out _))
        throw new NodeConfigApplyRejectedException($"assignment stop '{stop.MoveId}' is not a UUID");
      var cameraId = Uuid(stop.CameraId, "assignment stop camera id");
      if (stop.AssignmentRevision == 0 || stop.AssignmentRevision > long.MaxValue)
        throw new NodeConfigApplyRejectedException(
          $"assignment stop for camera '{stop.CameraId}' has an invalid revision");
      if (stopsByCamera.ContainsKey(cameraId))
        throw new NodeConfigApplyRejectedException(
          $"assignment stop for camera '{stop.CameraId}' is listed twice");
      var required = (stop.RequiredExecutors ?? [])
        .Select(id => (id ?? string.Empty).Trim())
        .Where(id => id.Length > 0)
        .Distinct(StringComparer.Ordinal)
        .ToList();
      if (required.Count == 0)
        throw new NodeConfigApplyRejectedException(
          $"assignment stop for camera '{stop.CameraId}' has no required executors");
      if (!cameras.TryGetValue(cameraId, out var camera))
        throw new NodeConfigApplyRejectedException(
          $"assignment stop for camera '{stop.CameraId}' has no matching camera in this slice");
      if (camera.AssignmentRevision != stop.AssignmentRevision)
        throw new NodeConfigApplyRejectedException(
          $"assignment stop for camera '{stop.CameraId}' revision {stop.AssignmentRevision} " +
          $"does not match the camera revision {camera.AssignmentRevision}");
      stopsByCamera[cameraId] = stop with { RequiredExecutors = required };
    }

    // Process closed ownership fences for cameras that already left this node. They keep the
    // durable revision even when the camera is absent from this slice.
    foreach (var closed in content.AssignmentFences ?? [])
    {
      var cameraId = Uuid(closed.CameraId, "assignment fence camera id");
      if (closed.AssignmentRevision == 0 || closed.AssignmentRevision > long.MaxValue)
        throw new NodeConfigApplyRejectedException(
          $"assignment fence for camera '{closed.CameraId}' has an invalid revision");
      if (cameras.TryGetValue(cameraId, out var camera))
      {
        if (closed.AssignmentRevision > camera.AssignmentRevision)
          throw new NodeConfigApplyRejectedException(
            $"assignment fence for camera '{closed.CameraId}' revision {closed.AssignmentRevision} " +
            $"is newer than the slice camera revision {camera.AssignmentRevision}");
        continue;
      }
      var revision = (long)closed.AssignmentRevision;
      if (existing.TryGetValue(cameraId, out var fence))
      {
        if (revision < fence.Revision)
          continue;
        if (fence.StopMoveId is not null)
        {
          fence.StopMoveId = null;
          fence.StopRevision = null;
          fence.RequiredExecutors = [];
        }
        fence.Revision = Math.Max(fence.Revision, revision);
        fence.UpdatedAt = now;
      }
      else
      {
        db.NodeCameraAssignmentFences.Add(new DbNodeCameraAssignmentFence
        {
          CameraId = cameraId,
          Revision = revision,
          RequiredExecutors = [],
          UpdatedAt = now,
        });
      }
    }

    foreach (var (cameraId, stop) in stopsByCamera)
    {
      var fence = existing.TryGetValue(cameraId, out var existingFence)
        ? existingFence
        : db.NodeCameraAssignmentFences.Local.FirstOrDefault(f => f.CameraId == cameraId)
          ?? throw new NodeConfigApplyRejectedException(
            $"assignment stop for camera '{cameraId}' has no assignment fence");
      if ((long)stop.AssignmentRevision < fence.Revision
          && fence.StopRevision != (long)stop.AssignmentRevision)
        throw new NodeConfigApplyRejectedException(
          $"assignment stop for camera '{stop.CameraId}' revision {stop.AssignmentRevision} " +
          $"is behind local fence {fence.Revision}");
      if (fence.StopMoveId is { } existingMove && existingMove != Guid.Parse(stop.MoveId))
      {
        await db.NodeCameraAssignmentStops
          .Where(s => s.CameraId == cameraId && s.MoveId != Guid.Parse(stop.MoveId))
          .ExecuteDeleteAsync(ct);
      }
      fence.Revision = Math.Max(fence.Revision, (long)stop.AssignmentRevision);
      fence.StopMoveId = Guid.Parse(stop.MoveId);
      fence.StopRevision = (long)stop.AssignmentRevision;
      fence.RequiredExecutors = stop.RequiredExecutors.ToArray();
      fence.UpdatedAt = now;
    }

    await db.SaveChangesAsync(ct);
  }

  public static async Task<IReadOnlyList<NodeCameraAssignmentStopView>> ListStopsAsync(
    VmsCfgDbContext db, string serverId, CancellationToken ct)
  {
    var fences = await db.NodeCameraAssignmentFences.AsNoTracking()
      .Where(f => f.StopMoveId != null)
      .OrderBy(f => f.CameraId)
      .ToListAsync(ct);
    if (fences.Count == 0)
      return [];
    var moveIds = fences.Select(f => f.StopMoveId!.Value).Distinct().ToList();
    var confirmations = await db.NodeCameraAssignmentStops.AsNoTracking()
      .Where(s => moveIds.Contains(s.MoveId))
      .OrderBy(s => s.ExecutorId)
      .ToListAsync(ct);
    return fences.Select(fence =>
    {
      var required = fence.RequiredExecutors ?? [];
      var reported = confirmations
        .Where(c => c.MoveId == fence.StopMoveId && c.CameraId == fence.CameraId)
        .Select(c => new NodeCameraAssignmentExecutorStop(c.ExecutorId, c.Error, c.UpdatedAt))
        .ToList();
      var stopped = reported
        .Where(c => c.Error.Length == 0)
        .Select(c => c.ExecutorId)
        .ToHashSet(StringComparer.Ordinal);
      return new NodeCameraAssignmentStopView(
        fence.StopMoveId!.Value,
        fence.CameraId,
        fence.StopRevision ?? fence.Revision,
        serverId,
        required.All(stopped.Contains),
        required,
        reported);
    }).ToList();
  }

  public static async Task<IReadOnlyList<NodeCameraAssignmentTailView>> ListTailsAsync(
    VmsCfgDbContext db, CancellationToken ct)
  {
    var tails = await db.NodeCameraAssignmentTails.AsNoTracking()
      .OrderBy(t => t.CameraId).ThenBy(t => t.AssignmentRevision)
      .ToListAsync(ct);
    return tails
      .Select(t => new NodeCameraAssignmentTailView(Guid.Parse(t.CameraId), t.AssignmentRevision))
      .ToList();
  }

  public static Task<(bool Allowed, string Reason)> AdmitFactAsync(
    VmsCfgDbContext db,
    string serverId,
    string cameraId,
    ulong assignmentRevision,
    CancellationToken ct) =>
    AdmitFactAsync(db, serverId, cameraId, assignmentRevision, isFinal: true, ct);

  public static async Task<(bool Allowed, string Reason)> AdmitFactAsync(
    VmsCfgDbContext db,
    string serverId,
    string cameraId,
    ulong assignmentRevision,
    bool isFinal,
    CancellationToken ct)
  {
    var server = (serverId ?? string.Empty).Trim();
    if (assignmentRevision == 0 || assignmentRevision > long.MaxValue)
      return (false, "server_id and assignment_revision are required");
    if (!Guid.TryParse(cameraId, out var cameraGuid))
      return (false, "camera_id must be a UUID");
    var normalizedCamera = cameraGuid.ToString("D");
    var state = await db.NodeConfigStates.AsNoTracking().SingleOrDefaultAsync(s => s.Id == 1, ct);
    if (state is null
        || state.Status != NodeConfigApplyStatuses.Applied
        || string.IsNullOrWhiteSpace(state.ActiveServerId)
        || (server.Length > 0 && !string.Equals(state.ActiveServerId, server, StringComparison.Ordinal)))
      return (false, $"node configuration for '{server}' is not applied");
    server = state.ActiveServerId;

    var revision = (long)assignmentRevision;
    if (await NodeDevicePurgeStorage.IsTombstonedAsync(db, cameraGuid, ct))
      return (false, $"camera '{normalizedCamera}' is purged on this node");
    var fence = await db.NodeCameraAssignmentFences.AsNoTracking()
      .SingleOrDefaultAsync(f => f.CameraId == normalizedCamera, ct);
    var camera = await db.CameraSetups.AsNoTracking()
      .SingleOrDefaultAsync(c => c.CameraId == normalizedCamera, ct);
    var isTail = await db.NodeCameraAssignmentTails.AsNoTracking()
      .AnyAsync(t => t.CameraId == normalizedCamera && t.AssignmentRevision == revision, ct);
    if (isTail)
    {
      // A recorded previous local revision is admitted only for its final closed facts while it
      // drains; arbitrary old numbers are never admitted and a purge tombstone was checked first.
      if (!isFinal)
        return (false,
          $"camera '{normalizedCamera}' revision {revision} is a draining assignment tail; " +
          "only final facts are admitted");
      return (true, string.Empty);
    }
    if (fence is not null && fence.StopMoveId is not null)
    {
      // The new stop revision is not this node's; only its recorded previous local tail above is.
      if (revision < fence.Revision)
        return (false, $"camera '{normalizedCamera}' revision {revision} is older than local fence {fence.Revision}");
      return (false, $"camera '{normalizedCamera}' assignment is stopping");
    }
    if (fence is not null && revision < fence.Revision)
      return (false,
        $"camera '{normalizedCamera}' revision {revision} is older than durable fence {fence.Revision}");
    if (camera is null)
      return (false, $"camera '{normalizedCamera}' is not assigned to node '{server}'");
    if (revision != camera.AssignmentRevision)
      return (false,
        $"camera '{normalizedCamera}' revision {revision} does not match assignment revision {camera.AssignmentRevision}");
    return (true, string.Empty);
  }

  public static async Task<OperationStatus> ReportStopAsync(
    IDbContextFactory<VmsCfgDbContext> dbFactory,
    string serverId,
    Guid moveId,
    string cameraId,
    ulong assignmentRevision,
    string executorId,
    string error,
    CancellationToken ct)
  {
    var server = (serverId ?? string.Empty).Trim();
    var executor = (executorId ?? string.Empty).Trim();
    if (server.Length == 0 || executor.Length == 0)
      return Failure("server_id and executor_id are required");
    if (moveId == Guid.Empty || assignmentRevision == 0 || assignmentRevision > long.MaxValue)
      return Failure("move_id and assignment_revision are required");
    if (!Guid.TryParse(cameraId, out var cameraGuid))
      return Failure("camera_id must be a UUID");
    var normalizedCamera = cameraGuid.ToString("D");

    await using var db = await dbFactory.CreateDbContextAsync(ct);
    var state = await db.NodeConfigStates.AsNoTracking().SingleOrDefaultAsync(s => s.Id == 1, ct);
    if (state is null
        || state.Status != NodeConfigApplyStatuses.Applied
        || !string.Equals(state.ActiveServerId, server, StringComparison.Ordinal))
      return Failure($"node configuration for '{server}' is not applied");

    var fence = await db.NodeCameraAssignmentFences.AsNoTracking()
      .SingleOrDefaultAsync(f => f.CameraId == normalizedCamera, ct);
    if (fence is null || fence.StopMoveId != moveId
        || fence.StopRevision != (long)assignmentRevision)
      return Failure(
        $"camera '{normalizedCamera}' has no active stop for move '{moveId}' at revision {assignmentRevision}");
    if (!(fence.RequiredExecutors ?? []).Contains(executor, StringComparer.Ordinal))
      return Failure($"executor '{executor}' is not required for camera '{normalizedCamera}'");

    var detail = Truncate(error ?? string.Empty);
    var existing = await db.NodeCameraAssignmentStops.SingleOrDefaultAsync(
      s => s.MoveId == moveId && s.ExecutorId == executor, ct);
    if (existing is null)
    {
      db.NodeCameraAssignmentStops.Add(new DbNodeCameraAssignmentStop
      {
        MoveId = moveId,
        CameraId = normalizedCamera,
        AssignmentRevision = (long)assignmentRevision,
        ExecutorId = executor,
        Error = detail,
        UpdatedAt = DateTime.UtcNow,
      });
    }
    else
    {
      existing.CameraId = normalizedCamera;
      existing.AssignmentRevision = (long)assignmentRevision;
      existing.Error = detail;
      existing.UpdatedAt = DateTime.UtcNow;
    }
    await db.SaveChangesAsync(ct);

    var required = fence.RequiredExecutors ?? [];
    if (detail.Length == 0 && required.Length > 0)
    {
      var confirmed = await db.NodeCameraAssignmentStops.AsNoTracking()
        .Where(s => s.MoveId == moveId && s.CameraId == normalizedCamera && s.Error == string.Empty)
        .Select(s => s.ExecutorId)
        .ToListAsync(ct);
      if (required.All(id => confirmed.Contains(id, StringComparer.Ordinal)))
      {
        await db.NodeCameraAssignmentTails
          .Where(t => t.CameraId == normalizedCamera)
          .ExecuteDeleteAsync(ct);
      }
    }
    return new OperationStatus { Success = true };
  }

  public static async Task<OperationStatus> ReportTailDrainedAsync(
    IDbContextFactory<VmsCfgDbContext> dbFactory,
    string serverId,
    string cameraIdText,
    ulong assignmentRevision,
    CancellationToken ct)
  {
    var server = (serverId ?? string.Empty).Trim();
    if (server.Length == 0)
      return Failure("server_id is required");
    if (assignmentRevision == 0 || assignmentRevision > long.MaxValue)
      return Failure("assignment_revision is required");
    if (!Guid.TryParse(cameraIdText, out var cameraGuid))
      return Failure("camera_id must be a UUID");
    var normalizedCamera = cameraGuid.ToString("D");

    await using var db = await dbFactory.CreateDbContextAsync(ct);
    var state = await db.NodeConfigStates.AsNoTracking().SingleOrDefaultAsync(s => s.Id == 1, ct);
    if (state is null
        || state.Status != NodeConfigApplyStatuses.Applied
        || !string.Equals(state.ActiveServerId, server, StringComparison.Ordinal))
      return Failure($"node configuration for '{server}' is not applied");

    var revision = (long)assignmentRevision;
    var tail = await db.NodeCameraAssignmentTails.SingleOrDefaultAsync(
      t => t.CameraId == normalizedCamera && t.AssignmentRevision == revision, ct);
    if (tail is not null)
    {
      db.NodeCameraAssignmentTails.Remove(tail);
      await db.SaveChangesAsync(ct);
    }
    return new OperationStatus { Success = true };
  }

  /// <summary>
  /// Whether a camera is hidden by an active stop fence on this Node. Used by the local read
  /// contract so consumers reconcile the camera away before reporting it stopped.
  /// </summary>
  public static async Task<bool> IsStoppedAsync(
    VmsCfgDbContext db, string cameraId, CancellationToken ct)
  {
    if (!Guid.TryParse(cameraId, out var cameraGuid))
      return false;
    var normalized = cameraGuid.ToString("D");
    return await db.NodeCameraAssignmentFences.AsNoTracking().AnyAsync(
      f => f.CameraId == normalized && f.StopMoveId != null, ct);
  }

  private static void AddTail(
    VmsCfgDbContext db,
    HashSet<(string CameraId, long AssignmentRevision)> existingTails,
    string cameraId,
    long assignmentRevision,
    DateTime now)
  {
    if (assignmentRevision <= 0 || !existingTails.Add((cameraId, assignmentRevision)))
      return;
    db.NodeCameraAssignmentTails.Add(new DbNodeCameraAssignmentTail
    {
      CameraId = cameraId,
      AssignmentRevision = assignmentRevision,
      CreatedAt = now,
    });
  }

  private static string Uuid(string? value, string what) =>
    Guid.TryParse(value, out var id)
      ? id.ToString("D")
      : throw new NodeConfigApplyRejectedException($"{what} '{value}' is not a UUID");

  private static OperationStatus Failure(string message) =>
    new() { Success = false, Message = message };

  private static string Truncate(string value) =>
    value.Length <= MaxErrorLength ? value : value[..MaxErrorLength];
}
