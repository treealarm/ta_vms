using Grpc.Core;
using Microsoft.EntityFrameworkCore;
using Vms.Cfg;

namespace VmsCfg;

/// <summary>One required owner of a deleting device's history intervals or queues.</summary>
public sealed record DevicePurgeOwnerSnapshot(
  string ServerId,
  string ExecutorId,
  bool Confirmed,
  string Error,
  bool Retired,
  string Disposition,
  string ConfirmedBy);

/// <summary>Durable purge barrier of one device: every known owner of intervals and queues.</summary>
public sealed record DevicePurgeBarrierSnapshot(
  string DeviceId,
  string Kind,
  string DeviceGeneration,
  bool Ready,
  IReadOnlyList<DevicePurgeOwnerSnapshot> Owners);

/// <summary>An executor stop confirmation reported by a Node over the link heartbeat.</summary>
public sealed record DevicePurgeStopReport(
  string DeviceId, string ExecutorId, string Error);

/// <summary>
/// Site-side purge barrier for permanent device deletion (plan 47d §3). A device stays in
/// <c>deleting</c> until every server that owned one of its assignment intervals (its queues and
/// history writers) has confirmed that history writing stopped, or, for a server that permanently
/// left the deployment (no active node row), an administrator recorded the fate of its storage.
/// An unavailable active node is never treated as cleaned. The barrier is created in the same
/// transaction as the transition to <c>deleting</c>; moving, trashing or detaching a node never
/// creates one.
/// </summary>
public static class DevicePurgeBarrierStorage
{
  public const int MaxErrorLength = 2000;

  public static readonly HashSet<string> CarrierDispositions = new(StringComparer.Ordinal)
  {
    "archive_deleted",
    "archive_retained",
    "archive_transferred",
  };

  /// <summary>
  /// Records the barrier and its required owners for a device entering <c>deleting</c>. Idempotent:
  /// an existing barrier is left untouched. Runs inside the caller's transaction.
  /// </summary>
  public static async Task EnsureAsync(
    VmsCfgDbContext db, DbDevice device, CancellationToken ct)
  {
    if (!Guid.TryParse(device.Id, out var deviceId))
      return;
    if (await db.DevicePurgeBarriers.AnyAsync(b => b.DeviceId == deviceId, ct))
      return;

    db.DevicePurgeBarriers.Add(new DbDevicePurgeBarrier
    {
      DeviceId = deviceId,
      Kind = device.Kind,
      DeviceGeneration = device.Generation,
      CreatedAt = DateTime.UtcNow,
    });

    if (!string.Equals(device.Kind, DeviceKinds.Camera, StringComparison.Ordinal))
      return;

    var touchedServers = new HashSet<string>(StringComparer.Ordinal);
    var cameraId = device.Id;
    var setup = await db.CameraSetups.AsNoTracking()
      .SingleOrDefaultAsync(c => c.CameraId == cameraId, ct);
    var intervals = await db.CameraAssignmentIntervals.AsNoTracking()
      .Where(i => i.CameraId == cameraId)
      .OrderBy(i => i.FromRevision)
      .ToListAsync(ct);

    if (intervals.Count == 0 && setup is not null)
    {
      var node = await db.MediaServerNodes.AsNoTracking()
        .SingleOrDefaultAsync(n => n.ServerId == setup.ServerId, ct);
      await AddOwnersAsync(
        db, deviceId, setup.ServerId, node?.FsId ?? string.Empty, node,
        Math.Max(1, setup.AssignmentRevision), touchedServers, ct);
      await BumpServerGenerationsAsync(db, touchedServers, ct);
      return;
    }

    foreach (var group in intervals.GroupBy(i => i.ServerId, StringComparer.Ordinal))
    {
      var serverId = group.Key;
      var node = await db.MediaServerNodes.AsNoTracking()
        .SingleOrDefaultAsync(n => n.ServerId == serverId, ct);
      var latest = group.OrderByDescending(i => i.FromRevision).First();
      var fsId = latest.FsId;
      if (string.IsNullOrWhiteSpace(fsId))
        fsId = node?.FsId ?? string.Empty;
      long ownedThrough = 0;
      foreach (var interval in group)
      {
        var revision = interval.ToRevision is { } to
          ? Math.Max(interval.FromRevision, to - 1)
          : Math.Max(interval.FromRevision, setup?.AssignmentRevision ?? interval.FromRevision);
        ownedThrough = Math.Max(ownedThrough, revision);
      }
      await AddOwnersAsync(db, deviceId, serverId, fsId, node, ownedThrough, touchedServers, ct);
    }
    await BumpServerGenerationsAsync(db, touchedServers, ct);
  }

  private static Task AddOwnersAsync(
    VmsCfgDbContext db,
    Guid deviceId,
    string serverId,
    string fsId,
    DbMediaServerNode? node,
    long assignmentRevision,
    ISet<string> touchedServers,
    CancellationToken ct)
  {
    _ = ct;
    var executors = new List<string>();
    void Add(string? id)
    {
      var value = (id ?? string.Empty).Trim();
      if (value.Length <= 0 || executors.Contains(value, StringComparer.Ordinal))
        return;
      executors.Add(value);
    }
    Add(serverId);
    Add(fsId);
    Add(node?.FsId);
    Add(node?.OnvifId);
    Add(node?.AnalyticsId);
    if (executors.Count > 0)
      touchedServers.Add(serverId);
    foreach (var executor in executors)
    {
      db.DevicePurgeOwners.Add(new DbDevicePurgeOwner
      {
        DeviceId = deviceId,
        ServerId = serverId,
        ExecutorId = executor,
        AssignmentRevision = assignmentRevision,
        Error = string.Empty,
        UpdatedAt = DateTime.UtcNow,
      });
    }
    return Task.CompletedTask;
  }

  public static async Task<DevicePurgeBarrierSnapshot?> GetSnapshotAsync(
    VmsCfgDbContext db, Guid deviceId, CancellationToken ct)
  {
    var snapshots = await GetSnapshotsAsync(db, [deviceId], ct);
    return snapshots.GetValueOrDefault(deviceId);
  }

  public static async Task<IReadOnlyDictionary<Guid, DevicePurgeBarrierSnapshot>> GetSnapshotsAsync(
    VmsCfgDbContext db, IReadOnlyCollection<Guid> deviceIds, CancellationToken ct)
  {
    if (deviceIds.Count == 0)
      return new Dictionary<Guid, DevicePurgeBarrierSnapshot>();
    var ids = deviceIds.Distinct().ToList();
    var barriers = await db.DevicePurgeBarriers.AsNoTracking()
      .Where(b => ids.Contains(b.DeviceId))
      .ToListAsync(ct);
    if (barriers.Count == 0)
      return new Dictionary<Guid, DevicePurgeBarrierSnapshot>();

    var owners = await db.DevicePurgeOwners.AsNoTracking()
      .Where(o => ids.Contains(o.DeviceId))
      .OrderBy(o => o.ServerId).ThenBy(o => o.ExecutorId)
      .ToListAsync(ct);
    var dispositions = await db.DevicePurgeCarrierDispositions.AsNoTracking()
      .Where(d => ids.Contains(d.DeviceId))
      .ToListAsync(ct);
    var dispositionByKey = dispositions.ToDictionary(
      d => (d.DeviceId, d.ServerId), d => d);

    var serverIds = owners.Select(o => o.ServerId).Distinct(StringComparer.Ordinal).ToList();
    var activeServers = serverIds.Count == 0
      ? new HashSet<string>(StringComparer.Ordinal)
      : (await db.MediaServerNodes.AsNoTracking()
          .Where(n => n.Active && serverIds.Contains(n.ServerId))
          .Select(n => n.ServerId)
          .ToListAsync(ct)).ToHashSet(StringComparer.Ordinal);

    var ownersByDevice = owners.GroupBy(o => o.DeviceId)
      .ToDictionary(g => g.Key, g => g.ToList());
    var result = new Dictionary<Guid, DevicePurgeBarrierSnapshot>();
    foreach (var barrier in barriers)
    {
      var deviceOwners = ownersByDevice.GetValueOrDefault(barrier.DeviceId, []);
      var snapshots = deviceOwners.Select(owner =>
      {
        var retired = !activeServers.Contains(owner.ServerId);
        dispositionByKey.TryGetValue((owner.DeviceId, owner.ServerId), out var disposition);
        return new DevicePurgeOwnerSnapshot(
          owner.ServerId,
          owner.ExecutorId,
          owner.ConfirmedAt is not null && owner.Error.Length == 0,
          owner.Error,
          retired,
          disposition?.Disposition ?? string.Empty,
          disposition?.ConfirmedBy ?? string.Empty);
      }).ToList();

      var ready = deviceOwners
        .GroupBy(owner => owner.ServerId, StringComparer.Ordinal)
        .All(group =>
        {
          if (!activeServers.Contains(group.Key))
            return dispositionByKey.ContainsKey((barrier.DeviceId, group.Key));
          return group.All(owner => owner.ConfirmedAt is not null && owner.Error.Length == 0);
        });

      result[barrier.DeviceId] = new DevicePurgeBarrierSnapshot(
        barrier.DeviceId.ToString("D"),
        barrier.Kind,
        barrier.DeviceGeneration.ToString("D"),
        ready,
        snapshots);
    }
    return result;
  }

  /// <summary>
  /// Refuses completion while any owner is still unconfirmed (or a retired server still lacks an
  /// administrator's carrier disposition). Ensures a barrier exists for a legacy deleting row.
  /// </summary>
  public static async Task RequireReadyAsync(
    VmsCfgDbContext db, DbDevice device, CancellationToken ct)
  {
    await EnsureAsync(db, device, ct);
    await db.SaveChangesAsync(ct);
    if (!Guid.TryParse(device.Id, out var deviceId))
      return;
    var snapshot = await GetSnapshotAsync(db, deviceId, ct);
    if (snapshot is { Ready: true })
      return;
    var pending = snapshot?.Owners
      .Where(o => o.Confirmed || o.Retired)
      .Select(o => $"{o.ServerId}/{o.ExecutorId}")
      .ToList() ?? [];
    var retiredWaiting = snapshot?.Owners
      .Where(o => o.Retired && string.IsNullOrEmpty(o.Disposition))
      .Select(o => o.ServerId)
      .Distinct(StringComparer.Ordinal)
      .ToList() ?? [];
    var reason = retiredWaiting.Count > 0
      ? $"retired node(s) {string.Join(", ", retiredWaiting)} need an administrator's carrier disposition"
      : "not every history owner has confirmed the stop";
    _ = pending;
    throw new RpcException(new Status(
      StatusCode.FailedPrecondition,
      $"device '{device.Id}' purge barrier is not ready: {reason}"));
  }

  public static async Task RemoveAsync(VmsCfgDbContext db, Guid deviceId, CancellationToken ct)
  {
    var affectedServers = await db.DevicePurgeOwners.AsNoTracking()
      .Where(o => o.DeviceId == deviceId)
      .Select(o => o.ServerId)
      .Distinct()
      .ToListAsync(ct);
    await db.DevicePurgeCarrierDispositions.Where(d => d.DeviceId == deviceId)
      .ExecuteDeleteAsync(ct);
    await db.DevicePurgeOwners.Where(o => o.DeviceId == deviceId)
      .ExecuteDeleteAsync(ct);
    await db.DevicePurgeBarriers.Where(b => b.DeviceId == deviceId)
      .ExecuteDeleteAsync(ct);
    await BumpServerGenerationsAsync(db, affectedServers, ct);
  }

  private static async Task BumpServerGenerationsAsync(
    VmsCfgDbContext db, IEnumerable<string> serverIds, CancellationToken ct)
  {
    var ids = serverIds
      .Select(id => (id ?? string.Empty).Trim())
      .Where(id => id.Length > 0)
      .Distinct(StringComparer.Ordinal)
      .OrderBy(id => id, StringComparer.Ordinal)
      .ToArray();
    if (ids.Length == 0)
      return;
    await db.Database.ExecuteSqlInterpolatedAsync(
      $"SELECT bump_node_config_generation({ids}::text[])", ct);
  }

  /// <summary>
  /// Records executor stop confirmations from a Node's heartbeat. Only an existing owner row of a
  /// device still in <c>deleting</c> is updated; a stale or unknown confirmation is ignored.
  /// </summary>
  public static async Task RecordNodeReportsAsync(
    IDbContextFactory<VmsCfgDbContext> dbFactory,
    string serverId,
    IReadOnlyList<DevicePurgeStopReport> reports,
    CancellationToken ct)
  {
    var server = (serverId ?? string.Empty).Trim();
    if (server.Length == 0 || reports.Count == 0)
      return;
    var parsed = new List<(Guid DeviceId, string ExecutorId, string Error)>();
    foreach (var report in reports)
    {
      if (!Guid.TryParse(report.DeviceId, out var deviceId))
        continue;
      var executor = (report.ExecutorId ?? string.Empty).Trim();
      if (executor.Length == 0)
        continue;
      var error = Truncate(report.Error ?? string.Empty);
      parsed.Add((deviceId, executor, error));
    }
    if (parsed.Count == 0)
      return;

    await using var db = await dbFactory.CreateDbContextAsync(ct);
    await using var tx = await db.Database.BeginTransactionAsync(ct);
    foreach (var (deviceId, executorId, error) in parsed)
    {
      var deleting = await db.Devices.AsNoTracking()
        .AnyAsync(d => d.Id == deviceId.ToString("D") && d.Status == DeviceStatuses.Deleting, ct);
      if (!deleting)
        continue;
      var owner = await db.DevicePurgeOwners.SingleOrDefaultAsync(
        o => o.DeviceId == deviceId && o.ServerId == server && o.ExecutorId == executorId, ct);
      if (owner is null)
        continue;
      var now = DateTime.UtcNow;
      owner.Error = error;
      owner.ConfirmedAt = error.Length == 0 ? now : null;
      owner.UpdatedAt = now;
    }
    await db.SaveChangesAsync(ct);
    await tx.CommitAsync(ct);
  }

  /// <summary>
  /// An administrator confirms what happened to the storage/media of a permanently retired node.
  /// Refused while that node still has an active registry row: its own confirmation is required.
  /// </summary>
  public static async Task<OperationStatus> ConfirmCarrierAsync(
    IDbContextFactory<VmsCfgDbContext> dbFactory,
    string deviceIdText,
    string serverIdText,
    string dispositionText,
    string confirmedByText,
    CancellationToken ct)
  {
    if (!Guid.TryParse(deviceIdText, out var deviceId))
      return Failure("device_id must be a UUID");
    var serverId = (serverIdText ?? string.Empty).Trim();
    if (serverId.Length == 0)
      return Failure("server_id is required");
    var disposition = (dispositionText ?? string.Empty).Trim().ToLowerInvariant();
    if (!CarrierDispositions.Contains(disposition))
      return Failure(
        "disposition must be one of archive_deleted, archive_retained, archive_transferred");
    var confirmedBy = (confirmedByText ?? string.Empty).Trim();
    if (confirmedBy.Length == 0)
      return Failure("confirmed_by is required");

    await using var db = await dbFactory.CreateDbContextAsync(ct);
    await using var tx = await db.Database.BeginTransactionAsync(ct);
    var device = await db.Devices.AsNoTracking()
      .SingleOrDefaultAsync(d => d.Id == deviceId.ToString("D"), ct);
    if (device is null)
      return Failure($"device '{deviceIdText}' is not known");
    if (device.Status != DeviceStatuses.Deleting)
      return Failure($"device '{deviceIdText}' is '{device.Status}'; carrier disposition applies only while deleting");
    if (!await db.DevicePurgeOwners.AsNoTracking()
          .AnyAsync(o => o.DeviceId == deviceId && o.ServerId == serverId, ct))
      return Failure($"node '{serverId}' is not a known owner of device '{deviceIdText}'");
    var active = await db.MediaServerNodes.AsNoTracking()
      .AnyAsync(n => n.ServerId == serverId && n.Active, ct);
    if (active)
      return Failure(
        $"node '{serverId}' is still active; its own history stop confirmation is required");

    var existing = await db.DevicePurgeCarrierDispositions.SingleOrDefaultAsync(
      d => d.DeviceId == deviceId && d.ServerId == serverId, ct);
    var now = DateTime.UtcNow;
    if (existing is null)
    {
      db.DevicePurgeCarrierDispositions.Add(new DbDevicePurgeCarrierDisposition
      {
        DeviceId = deviceId,
        ServerId = serverId,
        Disposition = disposition,
        ConfirmedBy = confirmedBy,
        ConfirmedAt = now,
      });
    }
    else
    {
      existing.Disposition = disposition;
      existing.ConfirmedBy = confirmedBy;
      existing.ConfirmedAt = now;
    }
    await db.SaveChangesAsync(ct);
    await tx.CommitAsync(ct);
    return new OperationStatus { Success = true };
  }

  private static OperationStatus Failure(string message) =>
    new() { Success = false, Message = message };

  private static string Truncate(string value) =>
    value.Length <= MaxErrorLength ? value : value[..MaxErrorLength];
}

/// <summary>Site-side wrapper around the durable purge barrier storage for RPC callers.</summary>
public sealed class DevicePurgeBarrierService(IDbContextFactory<VmsCfgDbContext> dbFactory)
{
  public Task RecordNodeReportsAsync(
    string serverId, IReadOnlyList<DevicePurgeStopReport> reports, CancellationToken ct) =>
    DevicePurgeBarrierStorage.RecordNodeReportsAsync(dbFactory, serverId, reports, ct);

  public Task<OperationStatus> ConfirmCarrierAsync(
    string deviceId, string serverId, string disposition, string confirmedBy, CancellationToken ct) =>
    DevicePurgeBarrierStorage.ConfirmCarrierAsync(
      dbFactory, deviceId, serverId, disposition, confirmedBy, ct);
}
