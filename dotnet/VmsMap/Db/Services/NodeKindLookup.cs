using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using VmsMap.Domain;

namespace VmsMap.Db
{
  // What kind of node a tree row is. The tree has no type column: a node is what its side row
  // says it is. `NodeKind` is the rights model's enum, so the browser picks the tree icon and the
  // actions the rights editor offers from the same answer. A replica answers with its owner's
  // kind: a picture of a camera on another plan is still that camera.
  internal static class NodeKindLookup
  {
    public static async Task<Dictionary<string, NodeKind>> ResolveAsync(
      VmsMapDbContext db, IEnumerable<string> ids, CancellationToken ct)
    {
      var requested = ids
        .Where(id => !string.IsNullOrWhiteSpace(id))
        .Distinct(StringComparer.Ordinal)
        .ToList();

      var result = requested.ToDictionary(id => id, _ => NodeKind.Object, StringComparer.Ordinal);
      if (result.Count == 0)
        return result;

      var requestedGuids = ToGuids(requested);

      // A replica carries its owner's kind. The owners are read in the same side-table queries
      // as the requested ids, so this stays one lookup rather than a recursion per node.
      var owners = await db.Markers.AsNoTracking()
        .Where(m => requestedGuids.Contains(m.id) && m.owner_id != null)
        .Select(m => new { m.id, m.owner_id })
        .ToListAsync(ct);
      var ownerOf = owners.ToDictionary(
        o => Utils.ConvertGuidToObjectId(o.id),
        o => o.owner_id!.Value,
        StringComparer.Ordinal);
      var allGuids = requestedGuids
        .Concat(ownerOf.Values)
        .Distinct()
        .ToList();

      // Lowest precedence first: a space also has a footprint in geo_objects and a camera node
      // may too, while only its own side row decides what it is.
      var kinds = new Dictionary<Guid, NodeKind>();
      foreach (var id in await db.GeoObjects.AsNoTracking()
        .Where(g => allGuids.Contains(g.id))
        .Select(g => g.id)
        .ToListAsync(ct))
        kinds[id] = NodeKind.Figure;

      // A device node is the camera when its row is the camera itself, and a device for any other
      // source kind; any row with a part kind is one of that device's parts. A picture created for
      // a placement inherits its owner's kind below.
      foreach (var id in await db.DeviceNodes.AsNoTracking()
        .Where(n => allGuids.Contains(n.object_id)
                    && n.source_kind == DeviceObjectId.CameraSource
                    && n.part_kind == DeviceObjectId.DevicePart)
        .Select(n => n.object_id)
        .ToListAsync(ct))
        kinds[id] = NodeKind.Camera;

      foreach (var id in await db.DeviceNodes.AsNoTracking()
        .Where(n => allGuids.Contains(n.object_id)
                    && n.source_kind != DeviceObjectId.CameraSource
                    && n.part_kind == DeviceObjectId.DevicePart)
        .Select(n => n.object_id)
        .ToListAsync(ct))
        kinds[id] = NodeKind.Device;

      foreach (var id in await db.DeviceNodes.AsNoTracking()
        .Where(n => allGuids.Contains(n.object_id)
                    && n.part_kind != DeviceObjectId.DevicePart)
        .Select(n => n.object_id)
        .ToListAsync(ct))
        kinds[id] = NodeKind.Part;

      // A placement row is a camera unless the registry knows the device as another kind; a
      // panel's place is a device replica and inherits its owner's kind below.
      var placed = await db.DevicePlacements.AsNoTracking()
        .Where(p => allGuids.Contains(p.object_id))
        .Select(p => new { p.object_id, p.device_id })
        .ToListAsync(ct);
      var nonCamera = await DeviceKindLookup.NonCameraDeviceIdsAsync(
        db, placed.Select(row => row.device_id).Distinct().ToList(), ct);
      foreach (var row in placed.Where(row => !nonCamera.Contains(row.device_id)))
        kinds[row.object_id] = NodeKind.Camera;

      foreach (var id in await db.Landmarks.AsNoTracking()
        .Where(l => allGuids.Contains(l.object_id))
        .Select(l => l.object_id)
        .ToListAsync(ct))
        kinds[id] = NodeKind.Landmark;

      foreach (var id in await db.Diagrams.AsNoTracking()
        .Where(d => allGuids.Contains(d.id))
        .Select(d => d.id)
        .ToListAsync(ct))
        kinds[id] = NodeKind.Diagram;

      foreach (var id in await db.Spaces.AsNoTracking()
        .Where(s => allGuids.Contains(s.object_id))
        .Select(s => s.object_id)
        .ToListAsync(ct))
        kinds[id] = NodeKind.Space;

      foreach (var id in requested)
      {
        var guid = Utils.ConvertObjectIdToGuid(id);

        // A replica answers with its owner's kind before its own side rows: a picture of a camera
        // placed on a mnemoscheme has a diagrams row saying where it stands, and that row must
        // not turn the camera into a diagram. Every other node is what its own row says.
        if (ownerOf.TryGetValue(id, out var ownerGuid)
            && kinds.TryGetValue(ownerGuid, out var inherited))
        {
          result[id] = inherited;
        }
        else if (guid is not null && kinds.TryGetValue(guid.Value, out var own))
        {
          result[id] = own;
        }
      }

      return result;
    }

    public static string Name(NodeKind kind) => RightActions.Name(kind);

    private static List<Guid> ToGuids(IEnumerable<string> ids) =>
      ids
        .Select(Utils.ConvertObjectIdToGuid)
        .Where(g => g.HasValue)
        .Select(g => g!.Value)
        .Distinct()
        .ToList();
  }
}
