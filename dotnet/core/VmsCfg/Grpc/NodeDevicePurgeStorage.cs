using Microsoft.EntityFrameworkCore;
using Vms.Cfg;

namespace VmsCfg;

public sealed record NodeDevicePurgeExecutorStop(
  string ExecutorId, string Error, DateTime UpdatedAt);

public sealed record NodeDevicePurgeBarrierView(
  Guid DeviceId,
  string Kind,
  string DeviceGeneration,
  long AssignmentRevision,
  string ServerId,
  IReadOnlyList<string> RequiredExecutors,
  IReadOnlyList<NodeDevicePurgeExecutorStop> Executors);

/// <summary>
/// Node-local durable purge barriers (tombs) and executor stop confirmations (plan 47d §3). The
/// tombstone is written before local device rows are removed and survives restarts: a stale
/// snapshot carrying the same device generation is refused, delayed facts for the device are
/// rejected, and only a genuinely new incarnation (another generation) lifts the barrier.
/// </summary>
public sealed class NodeDevicePurgeService(IDbContextFactory<VmsCfgDbContext> dbFactory)
{
  public async Task<IReadOnlyList<NodeDevicePurgeBarrierView>> ListAsync(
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
    return await NodeDevicePurgeStorage.ListAsync(db, state.ActiveServerId, ct);
  }

  public Task<OperationStatus> ReportAsync(
    string serverId, string deviceId, string executorId, string error, CancellationToken ct) =>
    NodeDevicePurgeStorage.ReportStopAsync(dbFactory, serverId, deviceId, executorId, error, ct);
}

public static class NodeDevicePurgeStorage
{
  private const int MaxErrorLength = 2000;

  public static async Task SyncAsync(
    VmsCfgDbContext db,
    NodeConfigArtifactContent content,
    string serverId,
    CancellationToken ct)
  {
    foreach (var purge in content.DevicePurges ?? [])
    {
      if (!Guid.TryParse(purge.DeviceId, out _))
        throw new NodeConfigApplyRejectedException(
          $"device purge barrier '{purge.DeviceId}' has an invalid device id");
      if (string.IsNullOrWhiteSpace(purge.Kind))
        throw new NodeConfigApplyRejectedException(
          $"device purge barrier for '{purge.DeviceId}' has no kind");
      if (!string.Equals(purge.ServerId, serverId, StringComparison.Ordinal))
        throw new NodeConfigApplyRejectedException(
          $"device purge barrier for '{purge.DeviceId}' belongs to node '{purge.ServerId}', not '{serverId}'");
      if (!Guid.TryParse(purge.DeviceGeneration, out var generation) || generation == Guid.Empty)
        throw new NodeConfigApplyRejectedException(
          $"device purge barrier for '{purge.DeviceId}' has an invalid device generation");
      if (purge.AssignmentRevision > long.MaxValue)
        throw new NodeConfigApplyRejectedException(
          $"device purge barrier for '{purge.DeviceId}' has an out-of-range assignment revision");
      var required = (purge.RequiredExecutors ?? [])
        .Select(id => (id ?? string.Empty).Trim())
        .Where(id => id.Length > 0)
        .Distinct(StringComparer.Ordinal)
        .ToList();
      if (required.Count == 0)
        throw new NodeConfigApplyRejectedException(
          $"device purge barrier for '{purge.DeviceId}' has no required executors");
    }

    var existing = (await db.NodeDevicePurgeTombstones.ToListAsync(ct))
      .ToDictionary(t => t.DeviceId, StringComparer.Ordinal);
    var now = DateTime.UtcNow;
    var artifactDevices = (content.Devices ?? [])
      .Select(d => (Id: Uuid(d.Id, "device id"), Generation: d.Generation))
      .ToList();

    // An artifact that still declares a device at the generation being purged is an old snapshot:
    // it must neither re-create the device nor lift the tombstone.
    foreach (var device in artifactDevices)
    {
      if (!existing.TryGetValue(device.Id, out var tombstone))
        continue;
      if (device.Generation == tombstone.DeviceGeneration)
        throw new NodeConfigApplyRejectedException(
          $"device '{device.Id}' is purged at generation {tombstone.DeviceGeneration:D}; an old snapshot cannot revive it");
      // A genuinely new incarnation of the same id lifts the old barrier.
      db.NodeDevicePurgeTombstones.Remove(tombstone);
      existing.Remove(device.Id);
      var stops = await db.NodeDevicePurgeStops
        .Where(s => s.DeviceId == device.Id).ToListAsync(ct);
      db.NodeDevicePurgeStops.RemoveRange(stops);
      await db.SaveChangesAsync(ct);
    }

    foreach (var purge in content.DevicePurges ?? [])
    {
      var deviceId = Guid.Parse(purge.DeviceId).ToString("D");
      var generation = Guid.Parse(purge.DeviceGeneration);
      var required = purge.RequiredExecutors
        .Select(id => id.Trim())
        .Where(id => id.Length > 0)
        .Distinct(StringComparer.Ordinal)
        .ToArray();
      if (existing.TryGetValue(deviceId, out var tombstone))
      {
        if (tombstone.DeviceGeneration != generation)
        {
          // The same id was purged again in a newer incarnation: replace the barrier.
          var stops = await db.NodeDevicePurgeStops
            .Where(s => s.DeviceId == deviceId).ToListAsync(ct);
          db.NodeDevicePurgeStops.RemoveRange(stops);
          tombstone.DeviceGeneration = generation;
          tombstone.CreatedAt = now;
        }
        tombstone.Kind = purge.Kind;
        tombstone.AssignmentRevision = (long)purge.AssignmentRevision;
        tombstone.RequiredExecutors = required;
        tombstone.UpdatedAt = now;
      }
      else
      {
        var row = new DbNodeDevicePurgeTombstone
        {
          DeviceId = deviceId,
          Kind = purge.Kind,
          DeviceGeneration = generation,
          AssignmentRevision = (long)purge.AssignmentRevision,
          RequiredExecutors = required,
          CreatedAt = now,
          UpdatedAt = now,
        };
        db.NodeDevicePurgeTombstones.Add(row);
        existing[deviceId] = row;
      }
    }
    await db.SaveChangesAsync(ct);
  }

  public static async Task<IReadOnlyList<NodeDevicePurgeBarrierView>> ListAsync(
    VmsCfgDbContext db, string serverId, CancellationToken ct)
  {
    var tombstones = await db.NodeDevicePurgeTombstones.AsNoTracking()
      .OrderBy(t => t.DeviceId)
      .ToListAsync(ct);
    if (tombstones.Count == 0)
      return [];
    var ids = tombstones.Select(t => t.DeviceId).ToList();
    var stops = await db.NodeDevicePurgeStops.AsNoTracking()
      .Where(s => ids.Contains(s.DeviceId))
      .OrderBy(s => s.ExecutorId)
      .ToListAsync(ct);
    return tombstones.Select(t => new NodeDevicePurgeBarrierView(
      Guid.Parse(t.DeviceId),
      t.Kind,
      t.DeviceGeneration.ToString("D"),
      t.AssignmentRevision,
      serverId,
      t.RequiredExecutors ?? [],
      stops.Where(s => s.DeviceId == t.DeviceId)
        .Select(s => new NodeDevicePurgeExecutorStop(s.ExecutorId, s.Error, s.UpdatedAt))
        .ToList())).ToList();
  }

  public static async Task<OperationStatus> ReportStopAsync(
    IDbContextFactory<VmsCfgDbContext> dbFactory,
    string serverId,
    string deviceIdText,
    string executorIdText,
    string error,
    CancellationToken ct)
  {
    var server = (serverId ?? string.Empty).Trim();
    var executor = (executorIdText ?? string.Empty).Trim();
    if (server.Length == 0 || executor.Length == 0)
      return Failure("server_id and executor_id are required");
    if (!Guid.TryParse(deviceIdText, out var deviceGuid))
      return Failure("device_id must be a UUID");
    var deviceId = deviceGuid.ToString("D");

    await using var db = await dbFactory.CreateDbContextAsync(ct);
    var state = await db.NodeConfigStates.AsNoTracking().SingleOrDefaultAsync(s => s.Id == 1, ct);
    if (state is null
        || state.Status != NodeConfigApplyStatuses.Applied
        || !string.Equals(state.ActiveServerId, server, StringComparison.Ordinal))
      return Failure($"node configuration for '{server}' is not applied");

    var tombstone = await db.NodeDevicePurgeTombstones.AsNoTracking()
      .SingleOrDefaultAsync(t => t.DeviceId == deviceId, ct);
    if (tombstone is null)
      return Failure($"device '{deviceIdText}' has no durable purge barrier on this node");
    if (!(tombstone.RequiredExecutors ?? []).Contains(executor, StringComparer.Ordinal))
      return Failure($"executor '{executor}' is not required for device '{deviceIdText}'");

    var detail = Truncate(error ?? string.Empty);
    var existing = await db.NodeDevicePurgeStops.SingleOrDefaultAsync(
      s => s.DeviceId == deviceId && s.ExecutorId == executor, ct);
    if (existing is null)
    {
      db.NodeDevicePurgeStops.Add(new DbNodeDevicePurgeStop
      {
        DeviceId = deviceId,
        ExecutorId = executor,
        Error = detail,
        UpdatedAt = DateTime.UtcNow,
      });
    }
    else
    {
      existing.Error = detail;
      existing.UpdatedAt = DateTime.UtcNow;
    }
    await db.SaveChangesAsync(ct);
    return new OperationStatus { Success = true };
  }

  public static async Task<bool> IsTombstonedAsync(
    VmsCfgDbContext db, string deviceId, CancellationToken ct)
  {
    if (!Guid.TryParse(deviceId, out var id))
      return false;
    return await IsTombstonedAsync(db, id, ct);
  }

  public static Task<bool> IsTombstonedAsync(
    VmsCfgDbContext db, Guid deviceId, CancellationToken ct)
  {
    var normalized = deviceId.ToString("D");
    return db.NodeDevicePurgeTombstones.AsNoTracking()
      .AnyAsync(t => t.DeviceId == normalized, ct);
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
