using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using VmsMap.Db;

namespace VmsMap.Domain.Context
{
  /// <summary>
  /// The area one node describes, as a SQL fragment and as a set of ids. The canonical tree keeps
  /// cameras under their server while a space holds reference replicas of them, so a room's
  /// parent-only descendants alone never contain a camera's alarms. This resolver reproduces the
  /// rule the map already follows — an alarm reaches the room the camera stands in — without
  /// materialising a hundred thousand ids on the way:
  /// </summary>
  /// <remarks>
  /// The rules, in the order the SQL applies them:
  /// <list type="number">
  /// <item>the root is always in scope;</item>
  /// <item>a device node, or a replica whose owner is one, brings its whole device family — every
  /// <c>device_node</c> with the same <c>(source_kind, source_id)</c>, so a relay answers with the
  /// alarms of its camera and its camera's sensors;</item>
  /// <item>with <c>includeDescendants</c>, the root's descendants along <c>parent_id</c> only. The
  /// owner edge is deliberately not walked downwards: it would drag in every replica and count a
  /// device twice;</item>
  /// <item>with <c>includeDevices</c>, the reference placements standing inside that area bring
  /// the device families of their cameras.</item>
  /// </list>
  /// This is not <c>GetSubtreeIdsAsync</c>: that one walks the owner edge too and exists for
  /// removal. The alarm list and "acknowledge the zone" must count the same area, so both go
  /// through this resolver.
  /// </remarks>
  public sealed class ContextScopeQuery
  {
    // The source kind a camera registers under. Another device hub joins under a kind of its own
    // and is therefore not reached by the reference-placement branch until it has placements.
    private const string CameraSource = DeviceObjectId.CameraSource;

    private readonly VmsMapDbContext _db;

    public ContextScopeQuery(VmsMapDbContext db)
    {
      _db = db ?? throw new ArgumentNullException(nameof(db));
    }

    /// <summary>
    /// The scope as a CTE named <c>scope</c>, with its parameters. A caller composes it with its
    /// own query — <c>{Cte} SELECT … FROM … WHERE id IN (SELECT id FROM scope)</c>. The ids and
    /// flags travel as parameters; nothing from the request is interpolated into the text.
    /// </summary>
    public ScopeSql BuildScope(Guid nodeId, bool includeDescendants, bool includeDevices)
    {
      // `area` is the recursive part; `scope` composes the device families on top of it. The
      // recursive reference must be a direct FROM item, so the camera branch stays outside the
      // recursive CTE and reads the area it produced.
      const string cte = """
        WITH RECURSIVE area AS (
          SELECT o.id FROM objects o WHERE o.id = @scope_node
          UNION
          SELECT o.id FROM objects o JOIN area a ON o.parent_id = a.id
          WHERE @scope_descendants
        ),
        scope AS (
          SELECT id FROM area
          UNION
          SELECT dn.object_id
            FROM objects root
            JOIN device_node anchor
              ON anchor.object_id = COALESCE(root.owner_id, root.id)
            JOIN device_node dn
              ON dn.source_kind = anchor.source_kind
             AND dn.source_id = anchor.source_id
           WHERE root.id = @scope_node
          UNION
          SELECT dn.object_id
            FROM device_node dn
            JOIN device_placement p
              ON p.device_id = dn.source_id
             AND dn.source_kind = 'camera'
           WHERE @scope_devices
             AND p.is_reference
             AND p.object_id IN (SELECT id FROM area)
          UNION
          SELECT dn.object_id
            FROM objects replica
            JOIN geo_objects g ON g.id = replica.id
            JOIN device_node device
              ON device.object_id = replica.owner_id
             AND device.source_kind <> 'camera'
             AND device.part_kind = 'device'
            JOIN device_node dn
              ON dn.source_kind = device.source_kind
             AND dn.source_id = device.source_id
           WHERE @scope_devices
             AND replica.id IN (SELECT id FROM area)
        )
        """;

      return new ScopeSql(cte,
      [
        new NpgsqlParameter("scope_node", nodeId),
        new NpgsqlParameter("scope_descendants", includeDescendants),
        new NpgsqlParameter("scope_devices", includeDevices),
      ]);
    }

    /// <summary>
    /// The same scope as a set of ids, for the in-memory provider the tests use and for the
    /// operations that genuinely need the list rather than a predicate. The relational reads must
    /// not call this: they compose <see cref="BuildScope"/> into their own query.
    /// </summary>
    public async Task<HashSet<Guid>> ResolveAsync(
      Guid nodeId, bool includeDescendants, bool includeDevices, CancellationToken ct)
    {
      var result = new HashSet<Guid>();
      var marker = await _db.Markers.AsNoTracking()
        .Where(m => m.id == nodeId)
        .Select(m => new { m.id, m.owner_id })
        .FirstOrDefaultAsync(ct);
      if (marker is null)
        return result;

      result.Add(nodeId);

      // The device family of the root, or of the node a replica draws.
      var canonical = marker.owner_id ?? nodeId;
      var device = await _db.DeviceNodes.AsNoTracking()
        .Where(n => n.object_id == canonical)
        .Select(n => new { n.source_kind, n.source_id })
        .FirstOrDefaultAsync(ct);
      if (device is not null)
      {
        var family = await _db.DeviceNodes.AsNoTracking()
          .Where(n => n.source_kind == device.source_kind && n.source_id == device.source_id)
          .Select(n => n.object_id)
          .ToListAsync(ct);
        result.UnionWith(family);
      }

      var area = new HashSet<Guid> { nodeId };
      if (includeDescendants)
      {
        var frontier = new HashSet<Guid> { nodeId };
        while (frontier.Count > 0)
        {
          var level = frontier.ToList();
          frontier.Clear();

          var children = await _db.Markers.AsNoTracking()
            .Where(m => m.parent_id.HasValue && level.Contains(m.parent_id.Value))
            .Select(m => m.id)
            .ToListAsync(ct);

          foreach (var child in children)
          {
            area.Add(child);
            frontier.Add(child);
          }
        }

        result.UnionWith(area);
      }

      if (includeDevices)
      {
        var cameras = await _db.DevicePlacements.AsNoTracking()
          .Where(p => p.is_reference && area.Contains(p.object_id))
          .Select(p => p.device_id)
          .Distinct()
          .ToListAsync(ct);

        if (cameras.Count > 0)
        {
          var devices = await _db.DeviceNodes.AsNoTracking()
            .Where(n => n.source_kind == CameraSource && cameras.Contains(n.source_id))
            .Select(n => n.object_id)
            .ToListAsync(ct);
          result.UnionWith(devices);
        }

        // A non-camera device is brought in by any of its geographic replicas standing in the
        // area: the panel has no reference placement, and a diagram picture is not a place. The
        // geo_objects join is what the SQL branch uses for the same rule.
        var owners = await (from m in _db.Markers.AsNoTracking()
                            join g in _db.GeoObjects.AsNoTracking() on m.id equals g.id
                            where area.Contains(m.id) && m.owner_id != null
                            select m.owner_id!.Value)
          .Distinct()
          .ToListAsync(ct);
        if (owners.Count > 0)
        {
          var panels = await _db.DeviceNodes.AsNoTracking()
            .Where(n => owners.Contains(n.object_id)
                        && n.source_kind != CameraSource
                        && n.part_kind == DeviceObjectId.DevicePart)
            .Select(n => new { n.source_kind, n.source_id })
            .ToListAsync(ct);
          foreach (var panel in panels)
          {
            var family = await _db.DeviceNodes.AsNoTracking()
              .Where(n => n.source_kind == panel.source_kind
                          && n.source_id == panel.source_id)
              .Select(n => n.object_id)
              .ToListAsync(ct);
            result.UnionWith(family);
          }
        }
      }

      return result;
    }
  }

  /// <summary>A scope CTE and the parameters its text expects.</summary>
  public sealed record ScopeSql(string Cte, IReadOnlyList<NpgsqlParameter> Parameters);
}
