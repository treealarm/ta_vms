using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using VmsMap.Db;
using VmsMap.Domain.Arming;

namespace VmsMap.Domain.Context
{
  /// <summary>What one caller may do with one node, from the sources that answer it.</summary>
  public sealed record NodeCapabilities(
    bool CanLocate, bool Armable, bool CanViewLive, bool CanControl);

  /// <summary>
  /// The answer that shapes the operator's tabs. Each field has its own source: geometry decides
  /// whether a node can be located, the arming scheme decides whether it can be armed, and the
  /// rights rows decide the two independent permissions. None of it is a filter for aggregated
  /// reads — those apply visibility themselves.
  /// </summary>
  public sealed class NodeCapabilitiesQuery
  {
    private readonly VmsMapDbContext _db;
    private readonly IRightsService _rights;
    private readonly NodeArmingService _arming;

    public NodeCapabilitiesQuery(
      VmsMapDbContext db, IRightsService rights, NodeArmingService arming)
    {
      _db = db ?? throw new ArgumentNullException(nameof(db));
      _rights = rights ?? throw new ArgumentNullException(nameof(rights));
      _arming = arming ?? throw new ArgumentNullException(nameof(arming));
    }

    /// <summary>The node's capabilities, or null when the node does not exist.</summary>
    public async Task<NodeCapabilities?> GetAsync(
      string objectId, CallerContext caller, CancellationToken ct)
    {
      var nodeGuid = Utils.ConvertObjectIdToGuid(objectId);
      if (nodeGuid is null)
        return null;

      var marker = await _db.Markers.AsNoTracking()
        .Where(m => m.id == nodeGuid.Value)
        .Select(m => new { m.id, m.owner_id })
        .FirstOrDefaultAsync(ct);
      if (marker is null)
        return null;

      var kind = (await NodeKindLookup.ResolveAsync(_db, [objectId], ct))
        .GetValueOrDefault(objectId, NodeKind.Object);

      // A space and a diagram are canvases of their own. Every other kind can be located when it
      // is drawn on one — a figure and a landmark have their geometry in `geo_objects` — or, for
      // a camera and its parts, when the camera has a reference placement. A camera that stands
      // nowhere has no map tab.
      var canLocate =
        kind is NodeKind.Space or NodeKind.Diagram
        || await _db.GeoObjects.AsNoTracking()
          .AnyAsync(g => g.id == nodeGuid.Value && g.canvas_id != null, ct)
        || await HasReferencePlacementAsync(marker.owner_id ?? marker.id, ct);

      var view = await _arming.GetAsync(objectId, ct);

      return new NodeCapabilities(
        canLocate,
        view?.Armable ?? false,
        await _rights.IsAllowedAsync(objectId, RightActions.ViewLive, caller, ct),
        await _rights.IsAllowedAsync(objectId, RightActions.Control, caller, ct));
    }

    private async Task<bool> HasReferencePlacementAsync(Guid canonicalId, CancellationToken ct)
    {
      var device = await _db.DeviceNodes.AsNoTracking()
        .Where(n => n.object_id == canonicalId)
        .Select(n => new { n.source_kind, n.source_id })
        .FirstOrDefaultAsync(ct);
      if (device is null
          || !string.Equals(device.source_kind, DeviceObjectId.CameraSource, StringComparison.Ordinal))
        return false;

      return await _db.CameraPlacements.AsNoTracking()
        .AnyAsync(p => p.is_reference && p.camera_id == device.source_id, ct);
    }
  }
}
