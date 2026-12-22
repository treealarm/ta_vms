using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Grpc.Core;
using Microsoft.EntityFrameworkCore;
using VmsMap.Db;
using MapProto = Vms.Map;

namespace VmsMap.Grpc
{
  public partial class MapServiceImpl
  {
    private const int PurgeDefaultBatchSize = 500;
    private const int PurgeMaxBatchSize = 5000;

    public override async Task<MapProto.PurgeDeviceHistoryBatchResponse> PurgeDeviceHistoryBatch(
      MapProto.PurgeDeviceHistoryBatchRequest request, ServerCallContext context)
    {
      var ct = context.CancellationToken;
      if (string.IsNullOrWhiteSpace(request.SourceKind))
        throw new RpcException(new Status(StatusCode.InvalidArgument, "source_kind is required"));
      if (!Guid.TryParse(request.SourceId, out var sourceGuid))
        throw new RpcException(new Status(StatusCode.InvalidArgument, "source_id must be a UUID"));

      var kind = request.SourceKind;
      var id = request.SourceId;
      var batchSize = request.BatchSize <= 0
        ? PurgeDefaultBatchSize
        : Math.Min(request.BatchSize, PurgeMaxBatchSize);

      await using var tx = await BeginTransactionAsync(ct);

      // A device being purged must already be out of the tree: while a live node exists the
      // history barrier would still allow writes, so the resync has to remove it first.
      await MapLocks.AcquireDeviceNodeAsync(_db, kind, id, ct);
      var hasLiveNode = await _db.DeviceNodes.AsNoTracking()
        .AnyAsync(n => n.source_kind == kind && n.source_id == id, ct);
      if (hasLiveNode)
        return new MapProto.PurgeDeviceHistoryBatchResponse { Remaining = true };

      var objectIds = await new DeviceHistoryGate(_db).SubjectObjectIdsAsync(kind, id, ct);

      var response = await DeleteHistoryAsync(kind, sourceGuid, objectIds, batchSize, ct);
      if (tx is not null)
        await tx.CommitAsync(ct);
      return response;
    }

    private async Task<MapProto.PurgeDeviceHistoryBatchResponse> DeleteHistoryAsync(
      string kind, Guid sourceGuid, List<Guid> objectIds, int batchSize, CancellationToken ct)
    {
      if (await DeleteEventBatchAsync(objectIds, batchSize, ct))
        return await RemainingAsync(objectIds, kind, sourceGuid, ct);

      if (await DeleteClosedAlarmBatchAsync(objectIds, batchSize, ct))
        return await RemainingAsync(objectIds, kind, sourceGuid, ct);

      if (await DeleteDeviceInfoAsync(kind, sourceGuid, ct))
        return await RemainingAsync(objectIds, kind, sourceGuid, ct);

      // The subject is what makes the object ids a device's history; it goes only once no journal
      // rows, closed alarms or device_info are left. It is the last thing the purge removes.
      if (await DeleteSubjectBatchAsync(kind, sourceGuid, batchSize, ct))
        return await RemainingAsync(objectIds, kind, sourceGuid, ct);

      return new MapProto.PurgeDeviceHistoryBatchResponse { Remaining = false };
    }

    private async Task<MapProto.PurgeDeviceHistoryBatchResponse> RemainingAsync(
      List<Guid> objectIds, string kind, Guid sourceGuid, CancellationToken ct) =>
      new() { Remaining = await HasRemainingAsync(objectIds, kind, sourceGuid, ct) };

    /// <summary>Removes one batch of journal rows; true when a row was removed.</summary>
    private async Task<bool> DeleteEventBatchAsync(
      List<Guid> objectIds, int batchSize, CancellationToken ct)
    {
      if (objectIds.Count == 0)
        return false;

      var ids = await _db.Events.AsNoTracking()
        .Where(e => objectIds.Contains(e.object_id))
        .OrderBy(e => e.id)
        .Select(e => e.id)
        .Take(batchSize)
        .ToListAsync(ct);
      if (ids.Count == 0)
        return false;

      if (_db.Database.IsRelational())
        await _db.Events.Where(e => ids.Contains(e.id)).ExecuteDeleteAsync(ct);
      else
      {
        var rows = await _db.Events.Include(e => e.extra_props)
          .Where(e => ids.Contains(e.id)).ToListAsync(ct);
        _db.Events.RemoveRange(rows);
        await _db.SaveChangesAsync(ct);
      }

      return true;
    }

    /// <summary>Removes one batch of closed alarms; open alarms belong to the live tree.</summary>
    private async Task<bool> DeleteClosedAlarmBatchAsync(
      List<Guid> objectIds, int batchSize, CancellationToken ct)
    {
      if (objectIds.Count == 0)
        return false;

      var ids = await _db.Alarms.AsNoTracking()
        .Where(a => objectIds.Contains(a.object_id) && a.status == AlarmStatus.Closed)
        .OrderBy(a => a.id)
        .Select(a => a.id)
        .Take(batchSize)
        .ToListAsync(ct);
      if (ids.Count == 0)
        return false;

      if (_db.Database.IsRelational())
        await _db.Alarms.Where(a => ids.Contains(a.id)).ExecuteDeleteAsync(ct);
      else
      {
        var rows = await _db.Alarms.Where(a => ids.Contains(a.id)).ToListAsync(ct);
        _db.Alarms.RemoveRange(rows);
        await _db.SaveChangesAsync(ct);
      }

      return true;
    }

    private async Task<bool> DeleteDeviceInfoAsync(
      string kind, Guid sourceGuid, CancellationToken ct)
    {
      var sourceId = sourceGuid.ToString();
      var exists = await _db.DeviceInfos.AsNoTracking()
        .AnyAsync(i => i.source_kind == kind && i.source_id == sourceId, ct);
      if (!exists)
        return false;

      if (_db.Database.IsRelational())
      {
        await _db.DeviceInfos
          .Where(i => i.source_kind == kind && i.source_id == sourceId)
          .ExecuteDeleteAsync(ct);
      }
      else
      {
        var row = await _db.DeviceInfos
          .FirstAsync(i => i.source_kind == kind && i.source_id == sourceId, ct);
        _db.DeviceInfos.Remove(row);
        await _db.SaveChangesAsync(ct);
      }

      return true;
    }

    private async Task<bool> DeleteSubjectBatchAsync(
      string kind, Guid sourceGuid, int batchSize, CancellationToken ct)
    {
      var objectIds = await _db.DeviceHistorySubjects.AsNoTracking()
        .Where(s => s.source_kind == kind && s.source_id == sourceGuid)
        .OrderBy(s => s.object_id)
        .Select(s => s.object_id)
        .Take(batchSize)
        .ToListAsync(ct);
      if (objectIds.Count == 0)
        return false;

      // Keep a tombstone for the purged object ids in the same transaction: once the subject rows
      // are gone, it is what keeps a late event/alarm from writing history for a device that is
      // disappearing, until a live node with the same id exists again.
      await new DeviceHistoryGate(_db).RecordPurgedAsync(kind, sourceGuid, objectIds, ct);

      if (_db.Database.IsRelational())
      {
        await _db.DeviceHistorySubjects
          .Where(s => s.source_kind == kind && s.source_id == sourceGuid
                      && objectIds.Contains(s.object_id))
          .ExecuteDeleteAsync(ct);
      }
      else
      {
        var rows = await _db.DeviceHistorySubjects
          .Where(s => s.source_kind == kind && s.source_id == sourceGuid
                      && objectIds.Contains(s.object_id))
          .ToListAsync(ct);
        _db.DeviceHistorySubjects.RemoveRange(rows);
        await _db.SaveChangesAsync(ct);
      }

      return true;
    }

    private async Task<bool> HasHistoryRowsAsync(
      List<Guid> objectIds, string kind, Guid sourceGuid, CancellationToken ct)
    {
      if (objectIds.Count > 0)
      {
        if (await _db.Events.AsNoTracking()
          .AnyAsync(e => objectIds.Contains(e.object_id), ct))
          return true;
        if (await _db.Alarms.AsNoTracking()
          .AnyAsync(a => objectIds.Contains(a.object_id) && a.status == AlarmStatus.Closed, ct))
          return true;
      }

      return await _db.DeviceInfos.AsNoTracking()
        .AnyAsync(i => i.source_kind == kind && i.source_id == sourceGuid.ToString(), ct);
    }

    private async Task<bool> HasRemainingAsync(
      List<Guid> objectIds, string kind, Guid sourceGuid, CancellationToken ct)
    {
      if (await HasHistoryRowsAsync(objectIds, kind, sourceGuid, ct))
        return true;

      return await _db.DeviceHistorySubjects.AsNoTracking()
        .AnyAsync(s => s.source_kind == kind && s.source_id == sourceGuid, ct);
    }
  }
}
