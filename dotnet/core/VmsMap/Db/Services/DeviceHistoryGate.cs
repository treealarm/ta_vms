using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using VmsMap.Domain;

namespace VmsMap.Db
{
  /// <summary>
  /// Decides whether a history row may still be written for a map node and serialises that write
  /// with the device's removal. A device's journal and closed alarms live by <c>object_id</c>
  /// without a foreign key, so the absence of a node alone would not stop a late event.
  /// </summary>
  /// <remarks>
  /// The device-node advisory lock is the barrier: removal takes the same lock before it records
  /// the device's object ids in <c>device_history_subject</c> and deletes the nodes, so a writer
  /// that arrives first commits and is later purged, while one that arrives after sees the node
  /// gone and drops its row. A node always has a <c>device_node</c> row while it is alive; an
  /// object id known from the subject table belonged to a device in the trash, and one known from
  /// the tombstone table belonged to a device whose history was already purged. Ordinary map
  /// nodes are not in any of these tables and are never gated.
  /// </remarks>
  public sealed class DeviceHistoryGate
  {
    private readonly VmsMapDbContext _db;

    public DeviceHistoryGate(VmsMapDbContext db)
    {
      _db = db ?? throw new ArgumentNullException(nameof(db));
    }

    private sealed record DeviceKey(string Kind, string Id);

    private sealed record Ownership(Guid ObjectId, string Kind, string Id);

    /// <summary>
    /// Takes the device lock (if any) for one object and answers whether its node is alive. Must
    /// be called inside the caller's transaction; on a relational provider it takes an advisory
    /// lock that lives until that transaction ends.
    /// </summary>
    public async Task<bool> AllowAsync(Guid objectId, CancellationToken ct = default)
    {
      var owners = await OwnersAsync([objectId], ct);
      if (owners.Count == 0)
        return true;

      await AcquireAsync(owners.Values.Select(o => new DeviceKey(o.Kind, o.Id)).ToList(), ct);
      return await HasLiveNodeAsync([objectId], ct);
    }

    /// <summary>
    /// Keeps only the events whose object is not a closed device history: an event for a device in
    /// the trash or being purged is dropped, everything else is returned unchanged in order.
    /// </summary>
    public async Task<IReadOnlyList<EventDTO>> FilterEventsAsync(
      IReadOnlyList<EventDTO> events, CancellationToken ct = default)
    {
      if (events.Count == 0)
        return events;

      var objectIds = new List<Guid>();
      var objectIdByText = new Dictionary<string, Guid>(StringComparer.Ordinal);
      foreach (var evt in events)
      {
        if (string.IsNullOrEmpty(evt.object_id) || objectIdByText.ContainsKey(evt.object_id))
          continue;

        if (Utils.ConvertObjectIdToGuid(evt.object_id) is { } parsed)
        {
          objectIdByText[evt.object_id] = parsed;
          objectIds.Add(parsed);
        }
      }

      if (objectIds.Count == 0)
        return events;

      var owners = await OwnersAsync(objectIds, ct);
      if (owners.Count == 0)
        return events;

      await AcquireAsync(owners.Values.Select(o => new DeviceKey(o.Kind, o.Id)).ToList(), ct);
      var live = await HasLiveNodesAsync(owners.Keys.ToList(), ct);

      return events
        .Where(evt => !objectIdByText.TryGetValue(evt.object_id ?? string.Empty, out var id)
                      || !owners.ContainsKey(id)
                      || live.Contains(id))
        .ToList();
    }

    /// <summary>
    /// Adds the device's object ids to its accumulated history subject. Called by the removal
    /// under the same device lock, before the device_node rows are deleted.
    /// </summary>
    public async Task RecordSubjectAsync(
      string kind, string id, IEnumerable<Guid> objectIds, CancellationToken ct = default)
    {
      if (string.IsNullOrWhiteSpace(kind) || !Guid.TryParse(id, out var deviceGuid))
        return;

      var ids = objectIds.Distinct().ToList();
      if (ids.Count == 0)
        return;

      if (_db.Database.IsRelational())
      {
        foreach (var objectId in ids)
        {
          await _db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO device_history_subject (source_kind, source_id, object_id)
            VALUES ({kind}, {deviceGuid}, {objectId})
            ON CONFLICT DO NOTHING;
            """, ct);
        }

        return;
      }

      var existing = await _db.DeviceHistorySubjects.AsNoTracking()
        .Where(s => s.source_kind == kind && s.source_id == deviceGuid)
        .Select(s => s.object_id)
        .ToListAsync(ct);
      var known = existing.ToHashSet();
      var added = false;
      foreach (var objectId in ids)
      {
        if (!known.Add(objectId))
          continue;

        _db.DeviceHistorySubjects.Add(new DBDeviceHistorySubject
        {
          source_kind = kind,
          source_id = deviceGuid,
          object_id = objectId,
        });
        added = true;
      }

      if (added)
        await _db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// Records object ids as purged: from now on the gate keeps rejecting writes for them even
    /// after their subject rows are deleted, until a live device_node exists again (a restored or
    /// newly created device with the same id). Called inside the purge transaction.
    /// </summary>
    public async Task RecordPurgedAsync(
      string kind, Guid sourceId, IEnumerable<Guid> objectIds, CancellationToken ct = default)
    {
      var ids = objectIds.Distinct().ToList();
      if (ids.Count == 0)
        return;

      if (_db.Database.IsRelational())
      {
        foreach (var objectId in ids)
        {
          await _db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO device_history_tombstone (source_kind, source_id, object_id)
            VALUES ({kind}, {sourceId}, {objectId})
            ON CONFLICT DO NOTHING;
            """, ct);
        }
        return;
      }

      var existing = await _db.DeviceHistoryTombstones.AsNoTracking()
        .Where(t => t.source_kind == kind && t.source_id == sourceId)
        .Select(t => t.object_id)
        .ToListAsync(ct);
      var known = existing.ToHashSet();
      foreach (var objectId in ids)
      {
        if (!known.Add(objectId))
          continue;

        _db.DeviceHistoryTombstones.Add(new DBDeviceHistoryTombstone
        {
          source_kind = kind,
          source_id = sourceId,
          object_id = objectId,
        });
      }
    }

    /// <summary>The accumulated object ids of a device's history.</summary>
    public async Task<List<Guid>> SubjectObjectIdsAsync(
      string kind, string id, CancellationToken ct = default)
    {
      if (string.IsNullOrWhiteSpace(kind) || !Guid.TryParse(id, out var deviceGuid))
        return [];

      return await _db.DeviceHistorySubjects.AsNoTracking()
        .Where(s => s.source_kind == kind && s.source_id == deviceGuid)
        .Select(s => s.object_id)
        .ToListAsync(ct);
    }

    /// <summary>
    /// The object ids whose history is shown for a device: the accumulated subject, the live rows
    /// still in the tree (the removal may not have run yet) and the canonical node.
    /// </summary>
    public async Task<List<Guid>> HistoryObjectIdsAsync(
      string? kind, string id, CancellationToken ct = default)
    {
      if (!Guid.TryParse(id, out var deviceGuid))
        return [];

      var kinds = new HashSet<string>(StringComparer.Ordinal);
      if (!string.IsNullOrWhiteSpace(kind))
      {
        kinds.Add(kind);
      }
      else
      {
        var subjectKinds = await _db.DeviceHistorySubjects.AsNoTracking()
          .Where(s => s.source_id == deviceGuid)
          .Select(s => s.source_kind)
          .Distinct()
          .ToListAsync(ct);
        kinds.UnionWith(subjectKinds);
        var nodeKinds = await _db.DeviceNodes.AsNoTracking()
          .Where(n => n.source_id == id)
          .Select(n => n.source_kind)
          .Distinct()
          .ToListAsync(ct);
        kinds.UnionWith(nodeKinds);
      }

      var result = new HashSet<Guid>();
      foreach (var sourceKind in kinds)
      {
        result.UnionWith(await SubjectObjectIdsAsync(sourceKind, id, ct));
        var live = await _db.DeviceNodes.AsNoTracking()
          .Where(n => n.source_kind == sourceKind && n.source_id == id)
          .Select(n => n.object_id)
          .ToListAsync(ct);
        result.UnionWith(live);

        var canonical = DeviceObjectId.For(
          sourceKind, id, DeviceObjectId.DevicePart, string.Empty);
        if (Utils.ConvertObjectIdToGuid(canonical) is { } canonicalGuid)
          result.Add(canonicalGuid);
      }

      return result.ToList();
    }

    private async Task<Dictionary<Guid, Ownership>> OwnersAsync(
      IReadOnlyCollection<Guid> objectIds, CancellationToken ct)
    {
      var result = new Dictionary<Guid, Ownership>();
      if (objectIds.Count == 0)
        return result;

      var nodes = await _db.DeviceNodes.AsNoTracking()
        .Where(n => objectIds.Contains(n.object_id))
        .Select(n => new { n.object_id, n.source_kind, n.source_id })
        .ToListAsync(ct);
      foreach (var node in nodes)
        result[node.object_id] = new Ownership(node.object_id, node.source_kind, node.source_id);

      var subjects = await _db.DeviceHistorySubjects.AsNoTracking()
        .Where(s => objectIds.Contains(s.object_id))
        .Select(s => new { s.object_id, s.source_kind, s.source_id })
        .ToListAsync(ct);
      foreach (var subject in subjects)
      {
        // A live node row above is the current word; a subject row still proves the object was a
        // device's node when the row is gone.
        result.TryAdd(
          subject.object_id,
          new Ownership(subject.object_id, subject.source_kind, subject.source_id.ToString()));
      }

      var tombstones = await _db.DeviceHistoryTombstones.AsNoTracking()
        .Where(t => objectIds.Contains(t.object_id))
        .Select(t => new { t.object_id, t.source_kind, t.source_id })
        .ToListAsync(ct);
      foreach (var tombstone in tombstones)
      {
        // A purged object stays owned by its device so a late writer is held behind the device
        // lock and then rejected for having no live node; a live node row above still wins.
        result.TryAdd(
          tombstone.object_id,
          new Ownership(
            tombstone.object_id, tombstone.source_kind, tombstone.source_id.ToString()));
      }

      return result;
    }

    private async Task AcquireAsync(IEnumerable<DeviceKey> keys, CancellationToken ct)
    {
      foreach (var key in keys
                 .Distinct()
                 .OrderBy(k => k.Kind, StringComparer.Ordinal)
                 .ThenBy(k => k.Id, StringComparer.Ordinal))
      {
        await MapLocks.AcquireDeviceNodeAsync(_db, key.Kind, key.Id, ct);
      }
    }

    private async Task<bool> HasLiveNodeAsync(
      IReadOnlyCollection<Guid> objectIds, CancellationToken ct)
    {
      if (objectIds.Count == 0)
        return true;

      return await _db.DeviceNodes.AsNoTracking()
        .AnyAsync(n => objectIds.Contains(n.object_id), ct);
    }

    private async Task<HashSet<Guid>> HasLiveNodesAsync(
      IReadOnlyCollection<Guid> objectIds, CancellationToken ct)
    {
      if (objectIds.Count == 0)
        return [];

      var live = await _db.DeviceNodes.AsNoTracking()
        .Where(n => objectIds.Contains(n.object_id))
        .Select(n => n.object_id)
        .ToListAsync(ct);
      return live.ToHashSet();
    }
  }
}
