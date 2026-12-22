using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using VmsMap.Clients;
using VmsMap.Db;
using VmsMap.Domain;

namespace VmsMap.Adapter
{
  /// <summary>One device as its canonical node and parts are written.</summary>
  internal sealed record DeviceNodeSpec(string Kind, string Id, string Name, string ContainerId);

  /// <summary>One part of a device, optionally nested under another part by token.</summary>
  internal sealed record DevicePartSpec(
    string Kind, string Token, string? Name = null, string? ParentToken = null);

  /// <summary>
  /// The map's tree for every kind of device: one canonical node per device, always under its
  /// deployment container's node (a camera's server) or at the root (a manifest-driven device),
  /// and one node per part. Where a device is drawn is a replica's business, never the canonical
  /// node's. The id cannot be recovered from the node id (it is an MD5), so device_node remembers
  /// the key for every canonical node and part.
  /// </summary>
  /// <remarks>
  /// Nothing here is camera-specific: the camera adapter supplies names and part lists, the
  /// generic translator supplies the manifest's. The methods are idempotent, so the periodic
  /// resync can call them for every device on every pass.
  /// </remarks>
  internal sealed class DeviceNodeService
  {
    private readonly VmsMapDbContext _db;
    private readonly IMapService _mapService;
    private readonly IMapUpdateService _mapUpdateService;

    public DeviceNodeService(
      VmsMapDbContext db, IMapService mapService, IMapUpdateService mapUpdateService)
    {
      _db = db ?? throw new ArgumentNullException(nameof(db));
      _mapService = mapService ?? throw new ArgumentNullException(nameof(mapService));
      _mapUpdateService = mapUpdateService ?? throw new ArgumentNullException(nameof(mapUpdateService));
    }

    /// <summary>
    /// Creates or refreshes a device's canonical node and, when given, its parts. The parent is the
    /// deployment container's node for a camera and the root for a manifest-driven device.
    /// </summary>
    public async Task<string?> EnsureDeviceAsync(
      DeviceNodeSpec device,
      IReadOnlyList<DevicePartSpec>? parts,
      Guid? generation,
      CancellationToken ct)
    {
      if (string.IsNullOrWhiteSpace(device.Kind) || string.IsNullOrWhiteSpace(device.Id))
        return null;

      var canonicalId = DeviceObjectId.For(
        device.Kind, device.Id, DeviceObjectId.DevicePart, string.Empty);
      var canonicalGuid = Utils.ConvertObjectIdToGuid(canonicalId);
      if (canonicalGuid is null)
        return null;

      await using var tx = _db.Database.IsRelational()
        ? await _db.Database.BeginTransactionAsync(ct)
        : null;

      // The node row is written before device_node, not merely in the same SaveChanges: the
      // device_node row references objects.id, and EF does not know that relationship — it emits
      // the inserts in tracking order, which put device_node first and the foreign key refused a
      // brand-new device's node.
      var parentId = string.IsNullOrWhiteSpace(device.ContainerId)
        ? null
        : await EnsureServerAsync(device.ContainerId, ct);

      var display = string.IsNullOrWhiteSpace(device.Name) ? device.Id : device.Name;
      await EnsureMarkerAsync(canonicalId, parentId, display, ct);
      await EnsureDeviceNodeRowAsync(canonicalId, device.Kind, device.Id, generation, ct);
      await _db.SaveChangesAsync(ct);

      if (parts is { Count: > 0 })
        await EnsurePartNodesAsync(canonicalGuid.Value, device, parts, ct);

      await _db.SaveChangesAsync(ct);
      if (tx is not null)
        await tx.CommitAsync(ct);

      return canonicalId;
    }

    /// <summary>
    /// Ensures every part of one device, parents before children. A snapshot names all of them at
    /// once, and asking the device for its list once rather than per part is what keeps a hundred
    /// thousand cameras a sweep rather than a storm.
    /// </summary>
    public async Task<Dictionary<(string Kind, string Token), string>> EnsurePartsAsync(
      DeviceNodeSpec device, IReadOnlyList<DevicePartSpec> parts, CancellationToken ct)
    {
      var result = new Dictionary<(string, string), string>();
      if (string.IsNullOrWhiteSpace(device.Id) || parts.Count == 0)
        return result;

      var canonicalId = await EnsureDeviceAsync(device, null, null, ct);
      var canonicalGuid = Utils.ConvertObjectIdToGuid(canonicalId);
      if (canonicalGuid is null)
        return result;

      await using var tx = _db.Database.IsRelational()
        ? await _db.Database.BeginTransactionAsync(ct)
        : null;

      result = await EnsurePartNodesAsync(canonicalGuid.Value, device, parts, ct);

      await _db.SaveChangesAsync(ct);
      if (tx is not null)
        await tx.CommitAsync(ct);

      return result;
    }

    /// <summary>
    /// Removes a device from the tree: its canonical node, every part, every picture of them, its
    /// diagrams and their representations. The handler contributes the kind's own tables — the
    /// camera's placements and observations — which have no foreign key to lean on.
    /// </summary>
    public async Task RemoveDeviceAsync(
      string kind, string id, IDeviceRemovalHandler handler, CancellationToken ct)
    {
      if (string.IsNullOrWhiteSpace(kind) || string.IsNullOrWhiteSpace(id))
        return;

      var canonicalId = DeviceObjectId.For(kind, id, DeviceObjectId.DevicePart, string.Empty);
      var canonicalGuid = Utils.ConvertObjectIdToGuid(canonicalId);
      if (canonicalGuid is null)
        return;

      // The removal takes the same locks as the writers it races with, and reads what it will
      // delete inside the transaction: a reconciliation that creates a replica between the read
      // and the delete would otherwise leave a node behind that nothing points at. The order is
      // the map's one order — device-node, camera-state, alarm, then device-diagram.
      await using var tx = _db.Database.IsRelational()
        ? await _db.Database.BeginTransactionAsync(ct)
        : null;

      await MapLocks.AcquireDeviceNodeAsync(_db, kind, id, ct);
      await MapLocks.AcquireAllAsync(_db, ct);
      await MapLocks.AcquireDeviceDiagramAsync(_db, kind, id, ct);

      // Record every node the device has before the rows go: the subject table is what makes the
      // device's journal and closed alarms readable from the trash and purgeable later. The
      // device-node lock serialises this with history writers; one that started before the lock
      // committed and is part of the purge, while one arriving later sees no live node.
      var ownedNodeIds = await _db.DeviceNodes.AsNoTracking()
        .Where(n => n.source_kind == kind && n.source_id == id)
        .Select(n => n.object_id)
        .ToListAsync(ct);
      ownedNodeIds.Add(canonicalGuid.Value);
      await new DeviceHistoryGate(_db).RecordSubjectAsync(kind, id, ownedNodeIds, ct);

      var replicaIds = await _db.Markers
        .Where(m => m.owner_id == canonicalGuid.Value)
        .Select(m => m.id)
        .ToListAsync(ct);

      // A part may be drawn as well — a sensor or a relay placed on a plan is a replica of the
      // part's node, and `owner_id` has no foreign key to take it along. The rows are still there:
      // the device_node range below is removed after this read.
      var partIds = await _db.DeviceNodes
        .Where(n => n.source_kind == kind
                    && n.source_id == id
                    && n.part_kind != DeviceObjectId.DevicePart)
        .Select(n => n.object_id)
        .ToListAsync(ct);
      if (partIds.Count > 0)
      {
        var partReplicas = await _db.Markers
          .Where(m => m.owner_id != null && partIds.Contains(m.owner_id.Value))
          .Select(m => m.id)
          .ToListAsync(ct);
        replicaIds.AddRange(partReplicas);
      }

      // A device's diagrams hang under its node without a foreign key to lean on — `parent_id`
      // has none — so they are collected here and deleted with it.
      var diagramIds = await _db.DeviceDiagrams
        .Where(d => d.source_kind == kind && d.source_id == id)
        .Select(d => d.object_id)
        .ToListAsync(ct);

      // A diagram's representations stand on whatever canvases an administrator put them on;
      // `owner_id` carries no foreign key either, so they are collected by it.
      if (diagramIds.Count > 0)
      {
        var representations = await _db.Markers
          .Where(m => m.owner_id != null && diagramIds.Contains(m.owner_id.Value))
          .Select(m => m.id)
          .ToListAsync(ct);
        replicaIds.AddRange(representations);
      }

      var nodes = replicaIds
        .Select(id => Utils.ConvertGuidToObjectId(id))
        .Concat(diagramIds.Select(id => Utils.ConvertGuidToObjectId((Guid?)id)))
        .Append(canonicalId)
        .ToList();

      // The kind's own tables: a camera's placements and observations. The handler runs inside
      // this transaction, so a failure to remove them leaves the tree untouched as well.
      await handler.PrepareAsync(_db, kind, id, ct);

      // Every row the device owns, its parts included: the map update below removes their nodes
      // through the subtree, and the foreign key would cascade anyway, but a replica removed here
      // must not leave the registry pointing at a node that is about to go.
      _db.DeviceNodes.RemoveRange(
        await _db.DeviceNodes
          .Where(n => n.source_kind == kind && n.source_id == id)
          .ToListAsync(ct));

      // The diagram's registry goes with it, and so do the replicas it says it made: the node
      // delete below takes the nodes, these rows are what would otherwise point at them. The
      // replicas' rows are saved first, in a statement of their own: they are children of the
      // diagram row by a foreign key with ON DELETE CASCADE, and a batch that deletes both may
      // delete the parent first and then match nothing with the child.
      _db.DeviceDiagramParts.RemoveRange(
        await _db.DeviceDiagramParts.Where(p => diagramIds.Contains(p.diagram_object_id)).ToListAsync(ct));
      await _db.SaveChangesAsync(ct);
      _db.DeviceDiagrams.RemoveRange(
        await _db.DeviceDiagrams.Where(d => diagramIds.Contains(d.object_id)).ToListAsync(ct));

      await _db.SaveChangesAsync(ct);

      // The node delete also removes its subtree and lets MapUpdateService recompute the alarms of
      // the parents; the replica pictures are leaves of their own spaces.
      if (await _db.Markers.AnyAsync(m => m.id == canonicalGuid.Value) || replicaIds.Count > 0)
        await _mapUpdateService.Delete(nodes);

      if (tx is not null)
        await tx.CommitAsync(ct);
    }

    /// <summary>
    /// Removes every device of the catalog's kinds that the registry no longer lists. A device
    /// deleted while this replica was down has no event left to deliver; the periodic resync is
    /// what catches it. BACnet is not one of the catalog's kinds and is never touched here.
    /// </summary>
    public async Task RemoveUnknownAsync(
      IReadOnlySet<(string Kind, string Id)> known,
      IReadOnlySet<string> catalogKinds,
      IReadOnlyList<IDeviceRemovalHandler> handlers,
      CancellationToken ct)
    {
      var kinds = catalogKinds.ToList();
      var stored = await _db.DeviceNodes
        .Where(n => kinds.Contains(n.source_kind)
                    && n.part_kind == DeviceObjectId.DevicePart)
        .Select(n => new { n.source_kind, n.source_id })
        .Distinct()
        .ToListAsync(ct);

      foreach (var row in stored)
      {
        if (known.Contains((row.source_kind, row.source_id)))
          continue;

        var handler = handlers.FirstOrDefault(candidate => candidate.Handles(row.source_kind))
          ?? GenericDeviceRemovalHandler.Instance;
        await RemoveDeviceAsync(row.source_kind, row.source_id, handler, ct);
      }
    }

    /// <summary>The parts already registered for one device, for a rename pass.</summary>
    public async Task<List<(string Kind, string Token)>> PartKeysAsync(
      string kind, string id, CancellationToken ct)
    {
      var rows = await _db.DeviceNodes.AsNoTracking()
        .Where(n => n.source_kind == kind
                    && n.source_id == id
                    && n.part_kind != DeviceObjectId.DevicePart)
        .Select(n => new { n.part_kind, n.part_token })
        .ToListAsync(ct);

      return rows.Select(p => (p.part_kind, p.part_token)).ToList();
    }

    private async Task<Dictionary<(string Kind, string Token), string>> EnsurePartNodesAsync(
      Guid canonicalGuid,
      DeviceNodeSpec device,
      IReadOnlyList<DevicePartSpec> parts,
      CancellationToken ct)
    {
      var result = new Dictionary<(string, string), string>();
      var canonicalId = Utils.ConvertGuidToObjectId(canonicalGuid);

      var valid = parts
        .Where(part => !string.IsNullOrWhiteSpace(part.Kind) && !string.IsNullOrWhiteSpace(part.Token))
        .GroupBy(part => (part.Kind, part.Token))
        .Select(group => group.Last())
        .ToList();

      var byToken = valid
        .GroupBy(part => part.Token, StringComparer.Ordinal)
        .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);
      var pending = new List<DevicePartSpec>(valid);

      // Parents first. A part whose parent token names another part waits for it; a token that
      // names nothing falls back to the canonical node rather than losing the part.
      var progress = true;
      while (pending.Count > 0 && progress)
      {
        progress = false;
        foreach (var part in pending.ToList())
        {
          string parentId = canonicalId;
          if (!string.IsNullOrWhiteSpace(part.ParentToken)
              && byToken.TryGetValue(part.ParentToken!, out var parent))
          {
            if (!result.TryGetValue((parent.Kind, parent.Token), out var parentNode))
              continue; // its parent has not been written yet

            parentId = parentNode;
          }

          var id = await EnsurePartNodeAsync(device, part, parentId, ct);
          if (id is not null)
            result[(part.Kind, part.Token)] = id;
          pending.Remove(part);
          progress = true;
        }
      }

      // A cycle, or a parent token that never resolves: keep every part, under the device.
      foreach (var part in pending)
      {
        var id = await EnsurePartNodeAsync(device, part, canonicalId, ct);
        if (id is not null)
          result[(part.Kind, part.Token)] = id;
      }

      return result;
    }

    private async Task<string?> EnsurePartNodeAsync(
      DeviceNodeSpec device, DevicePartSpec part, string parentId, CancellationToken ct)
    {
      var display = string.IsNullOrWhiteSpace(device.Name) ? device.Id : device.Name;
      var name = string.IsNullOrWhiteSpace(part.Name)
        ? $"{display} / {part.Token}"
        : part.Name!;

      var partId = DeviceObjectId.For(device.Kind, device.Id, part.Kind, part.Token);
      var partGuid = Utils.ConvertObjectIdToGuid(partId);
      if (partGuid is null)
        return null;

      await EnsureMarkerAsync(partId, parentId, name, ct);
      await EnsurePartRowAsync(
        device.Kind, device.Id, part.Kind, part.Token, partGuid.Value, ct);
      return partId;
    }

    private async Task EnsurePartRowAsync(
      string sourceKind, string sourceId, string partKind, string partToken, Guid objectId,
      CancellationToken ct)
    {
      if (_db.Database.IsRelational())
      {
        await _db.Database.ExecuteSqlInterpolatedAsync($"""
          INSERT INTO device_node (object_id, source_kind, source_id, part_kind, part_token)
          VALUES ({objectId}, {sourceKind}, {sourceId}::uuid, {partKind}, {partToken})
          ON CONFLICT (source_kind, source_id, part_kind, part_token) DO NOTHING;
          """, ct);
        return;
      }

      var exists = await _db.DeviceNodes.AnyAsync(n =>
        n.source_kind == sourceKind && n.source_id == sourceId
        && n.part_kind == partKind && n.part_token == partToken, ct);
      if (!exists)
      {
        _db.DeviceNodes.Add(new DBDeviceNode
        {
          object_id = objectId,
          source_kind = sourceKind,
          source_id = sourceId,
          part_kind = partKind,
          part_token = partToken,
        });
        await _db.SaveChangesAsync(ct);
      }
    }

    private async Task<string> EnsureServerAsync(string serverId, CancellationToken ct)
    {
      var id = ServerNodeId.For(serverId);
      await _mapService.UpdateHierarchyAsync([
        new BaseMarkerDTO { id = id, name = serverId }
      ]);
      return id;
    }

    private async Task EnsureDeviceNodeRowAsync(
      string canonicalId, string sourceKind, string sourceId, Guid? generation,
      CancellationToken ct)
    {
      var guid = Utils.ConvertObjectIdToGuid(canonicalId);
      if (guid is null)
        return;

      var row = await _db.DeviceNodes.FirstOrDefaultAsync(n => n.object_id == guid.Value, ct);
      if (row is null)
      {
        _db.DeviceNodes.Add(new DBDeviceNode
        {
          object_id = guid.Value,
          source_kind = sourceKind,
          source_id = sourceId,
          part_kind = DeviceObjectId.DevicePart,
          part_token = string.Empty,
          generation = generation,
          // Explicit, not the database default: the in-memory provider has no defaults, and the
          // sweep's grace period must look the same in tests.
          created_at = DateTime.UtcNow,
        });
        return;
      }

      row.source_kind = sourceKind;
      row.source_id = sourceId;
      row.part_kind = DeviceObjectId.DevicePart;
      row.part_token = string.Empty;

      // Only a never-stamped node takes the catalog's generation here. When the catalog's value
      // differs from a stamped one, the device is a new incarnation: the snapshot gate is what
      // notices, clears the cursor, states and alarms, and stamps the new value. Overwriting it
      // here would hide the change from the gate and keep the old incarnation's states.
      if (generation is not null && row.generation is null)
        row.generation = generation;
    }

    /// <summary>Writes the marker only when its name or parent actually changed.</summary>
    private async Task EnsureMarkerAsync(
      string id, string? parentId, string name, CancellationToken ct)
    {
      var guid = Utils.ConvertObjectIdToGuid(id);
      if (guid is null)
        return;

      var parentGuid = Utils.ConvertObjectIdToGuid(parentId);
      var marker = await _db.Markers.AsNoTracking()
        .FirstOrDefaultAsync(m => m.id == guid.Value, ct);

      if (marker is null || marker.name != name || marker.parent_id != parentGuid)
      {
        await _mapService.UpdateHierarchyAsync([
          new BaseMarkerDTO { id = id, parent_id = parentId, name = name }
        ]);
      }
    }
  }
}
