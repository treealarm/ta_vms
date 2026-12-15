using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;
using VmsMap.Db;

namespace VmsMap.Domain.Context
{
  /// <summary>One row of the context table, as the canonical node rather than a drawing of it.</summary>
  public sealed record ContextStateRow(
    string Id,
    string Name,
    string NodeKind,
    IReadOnlyList<string> States,
    DateTime? Timestamp,
    uint Version,
    bool Alarm,
    int ChildrenAlarms,
    bool Present);

  /// <summary>A page of the context table and the position after it, when another page exists.</summary>
  public sealed record ContextStatePage(
    IReadOnlyList<ContextStateRow> Rows,
    bool HasMore,
    string? NextName,
    string? NextId);

  /// <summary>
  /// The operator's States tab: one keyset page of the nodes inside an object's context. The area
  /// is <see cref="ContextScopeQuery"/>'s, the visibility is the caller's, and both run before the
  /// page is cut — a page must be short because the accessible part is short, never because the
  /// first N rows happened to be hidden.
  /// </summary>
  /// <remarks>
  /// A replica never answers a row of its own: the row is canonicalised through <c>owner_id</c>
  /// before the keyset, so a camera drawn three times is one row reading its owner's state. The
  /// sort key is the normalized <c>lower(name)</c>, and the cursor carries that same normalized
  /// string — comparing a raw name against a sorted lower name would skip rows on mixed case.
  /// </remarks>
  public sealed class ContextStateQuery
  {
    private const int DefaultPageSize = 100;
    private const int MaxPageSize = 500;
    private const string DevicePart = DeviceObjectId.DevicePart;

    private readonly VmsMapDbContext _db;
    private readonly IRightsService _rights;
    private readonly ContextScopeQuery _scope;

    public ContextStateQuery(VmsMapDbContext db, IRightsService rights, ContextScopeQuery scope)
    {
      _db = db ?? throw new ArgumentNullException(nameof(db));
      _rights = rights ?? throw new ArgumentNullException(nameof(rights));
      _scope = scope ?? throw new ArgumentNullException(nameof(scope));
    }

    public async Task<ContextStatePage> ListAsync(
      string objectId,
      bool includeDescendants,
      bool includeDevices,
      int pageSize,
      string? afterName,
      string? afterId,
      CallerContext caller,
      CancellationToken ct)
    {
      var nodeId = Utils.ConvertObjectIdToGuid(objectId);
      if (nodeId is null)
        throw new RpcValidationException("object_id must be a UUID");

      var limit = pageSize <= 0 ? DefaultPageSize : Math.Min(pageSize, MaxPageSize);
      var cursorName = string.IsNullOrWhiteSpace(afterName) ? null : afterName;
      var cursorId = Guid.TryParse(afterId, out var parsedCursor) ? parsedCursor : (Guid?)null;
      if (cursorName is null || cursorId is null)
        cursorName = null;

      return _db.Database.IsRelational()
        ? await ListRelationalAsync(
          nodeId.Value, includeDescendants, includeDevices, limit, cursorName, cursorId, caller, ct)
        : await ListInMemoryAsync(
          nodeId.Value, includeDescendants, includeDevices, limit, cursorName, cursorId, caller, ct);
    }

    private async Task<ContextStatePage> ListRelationalAsync(
      Guid nodeId,
      bool includeDescendants,
      bool includeDevices,
      int limit,
      string? afterName,
      Guid? afterId,
      CallerContext caller,
      CancellationToken ct)
    {
      var scope = _scope.BuildScope(nodeId, includeDescendants, includeDevices);
      var rights = await _rights.GetVisibleNodesAsync(caller, ct);

      var parameters = scope.Parameters.ToList();
      var rightsClause = RightsClause(rights, parameters);
      var keysetClause = string.Empty;
      if (afterName is not null && afterId is not null)
      {
        keysetClause = "AND (lower(o.name), o.id) > (@ctx_after_name, @ctx_after_id)";
        parameters.Add(new NpgsqlParameter("ctx_after_name", afterName));
        parameters.Add(new NpgsqlParameter("ctx_after_id", afterId.Value));
      }
      parameters.Add(new NpgsqlParameter("ctx_limit", limit + 1));

      var sql = $"""
        {scope.Cte},
        canonical AS (
          SELECT DISTINCT COALESCE(o.owner_id, o.id) AS id
            FROM objects o
            JOIN scope s ON s.id = o.id
           WHERE TRUE
             {rightsClause}
        ),
        page AS (
          SELECT c.id, o.name
            FROM canonical c
            JOIN objects o ON o.id = c.id
           WHERE TRUE
             {keysetClause}
           ORDER BY lower(o.name), o.id
           LIMIT @ctx_limit
        )
        SELECT p.id,
               p.name,
               MIN(st."timestamp"),
               COALESCE(MIN(st.xmin::text::bigint), 0),
               COALESCE(
                 array_agg(v.state ORDER BY v.state)
                   FILTER (WHERE v.state IS NOT NULL),
                 ARRAY[]::varchar[]),
               COALESCE(a.alarm, false),
               COALESCE(a.children_alarms, 0),
               COALESCE(dn.part_kind, ''),
               COALESCE(dn.present, true)
          FROM page p
          LEFT JOIN object_states st ON st.id = p.id
          LEFT JOIN object_state_values v ON v.object_id = p.id
          LEFT JOIN alarm_states a ON a.id = p.id
          LEFT JOIN device_node dn ON dn.object_id = p.id
         GROUP BY p.id, p.name, a.alarm, a.children_alarms, dn.part_kind, dn.present
         ORDER BY lower(p.name), p.id;
        """;

      var rows = new List<(Guid Id, string Name, DateTime? Timestamp, uint Version,
        string[] States, bool Alarm, int ChildrenAlarms, string PartKind, bool Present)>(limit + 1);

      var connection = _db.Database.GetDbConnection();
      var opened = connection.State != ConnectionState.Open;
      if (opened)
        await _db.Database.OpenConnectionAsync(ct);

      try
      {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = sql;
        cmd.Transaction = _db.Database.CurrentTransaction?.GetDbTransaction();
        foreach (var parameter in parameters)
          cmd.Parameters.Add(parameter);

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
          rows.Add((
            reader.GetGuid(0),
            reader.GetString(1),
            reader.IsDBNull(2) ? null : reader.GetDateTime(2),
            (uint)Math.Min(reader.GetInt64(3), uint.MaxValue),
            reader.GetFieldValue<string[]>(4),
            reader.GetBoolean(5),
            reader.GetInt32(6),
            reader.GetString(7),
            reader.GetBoolean(8)));
        }
      }
      finally
      {
        if (opened)
          await _db.Database.CloseConnectionAsync();
      }

      var hasMore = rows.Count > limit;
      var page = hasMore ? rows.Take(limit).ToList() : rows;
      if (page.Count == 0)
        return new ContextStatePage([], false, null, null);

      var kinds = await NodeKindLookup.ResolveAsync(
        _db, page.Select(r => Utils.ConvertGuidToObjectId(r.Id)).ToList(), ct);

      var items = page
        .Select(r => new ContextStateRow(
          Utils.ConvertGuidToObjectId(r.Id),
          r.Name,
          RightActions.Name(kinds.GetValueOrDefault(Utils.ConvertGuidToObjectId(r.Id), NodeKind.Object)),
          r.States,
          r.Timestamp,
          r.Version,
          r.Alarm,
          r.ChildrenAlarms,
          PresentOf(r.PartKind, r.Present)))
        .ToList();

      var last = page[^1];
      return new ContextStatePage(
        items,
        hasMore,
        hasMore ? last.Name.ToLowerInvariant() : null,
        hasMore ? Utils.ConvertGuidToObjectId(last.Id) : null);
    }

    private async Task<ContextStatePage> ListInMemoryAsync(
      Guid nodeId,
      bool includeDescendants,
      bool includeDevices,
      int limit,
      string? afterName,
      Guid? afterId,
      CallerContext caller,
      CancellationToken ct)
    {
      var scope = await _scope.ResolveAsync(nodeId, includeDescendants, includeDevices, ct);
      if (scope.Count == 0)
        return new ContextStatePage([], false, null, null);

      var visible = await _rights.VisibleAsync(
        scope.Select(id => Utils.ConvertGuidToObjectId(id)).ToList(), caller, ct);

      var markers = await _db.Markers.AsNoTracking()
        .Where(m => scope.Contains(m.id))
        .Select(m => new { m.id, m.owner_id })
        .ToListAsync(ct);

      // A replica names the node whose state it shows; the row is the owner's. The visibility is
      // judged on the node that stood in the scope, exactly as the relational path judges it
      // before canonicalising.
      var canonical = markers
        .Where(m => visible.Contains(Utils.ConvertGuidToObjectId(m.id)))
        .Select(m => m.owner_id ?? m.id)
        .ToHashSet();

      if (canonical.Count == 0)
        return new ContextStatePage([], false, null, null);

      var names = await _db.Markers.AsNoTracking()
        .Where(m => canonical.Contains(m.id))
        .Select(m => new { m.id, m.name })
        .ToDictionaryAsync(m => m.id, m => m.name, ct);

      var ordered = names
        .Select(kv => (Id: kv.Key, Name: kv.Value, Sort: kv.Value.ToLowerInvariant()))
        .Where(r => afterName is null
                    || IsAfter(r.Sort, r.Id, afterName, afterId!.Value))
        .OrderBy(r => r.Sort, StringComparer.Ordinal)
        .ThenBy(r => r.Id)
        .ToList();

      var hasMore = ordered.Count > limit;
      var page = hasMore ? ordered.Take(limit).ToList() : ordered;
      if (page.Count == 0)
        return new ContextStatePage([], false, null, null);

      var pageIds = page.Select(r => r.Id).ToList();
      var states = await _db.ObjectStates.AsNoTracking()
        .Include(s => s.states)
        .Where(s => pageIds.Contains(s.id))
        .ToDictionaryAsync(s => s.id, ct);
      var alarms = await _db.AlarmStates.AsNoTracking()
        .Where(s => pageIds.Contains(s.id))
        .ToDictionaryAsync(s => s.id, ct);
      var devices = await _db.DeviceNodes.AsNoTracking()
        .Where(n => pageIds.Contains(n.object_id))
        .ToDictionaryAsync(n => n.object_id, ct);
      var kinds = await NodeKindLookup.ResolveAsync(
        _db, pageIds.Select(id => Utils.ConvertGuidToObjectId(id)).ToList(), ct);

      var items = page.Select(r =>
      {
        states.TryGetValue(r.Id, out var state);
        alarms.TryGetValue(r.Id, out var alarm);
        devices.TryGetValue(r.Id, out var device);
        var id = Utils.ConvertGuidToObjectId(r.Id);

        return new ContextStateRow(
          id,
          r.Name,
          RightActions.Name(kinds.GetValueOrDefault(id, NodeKind.Object)),
          (state?.states ?? [])
            .Select(v => v.state)
            .OrderBy(s => s, StringComparer.Ordinal)
            .ToList(),
          state?.timestamp,
          state?.Version ?? 0,
          alarm?.alarm ?? false,
          alarm?.children_alarms ?? 0,
          PresentOf(device?.part_kind ?? string.Empty, device?.present ?? true));
      }).ToList();

      var last = page[^1];
      return new ContextStatePage(
        items,
        hasMore,
        hasMore ? last.Sort : null,
        hasMore ? Utils.ConvertGuidToObjectId(last.Id) : null);
    }

    private static string RightsClause(NodeScope scope, List<NpgsqlParameter> parameters)
    {
      switch (scope.Kind)
      {
        case NodeScopeKind.Include:
          parameters.Add(new NpgsqlParameter("ctx_visible", scope.Ids.ToArray()));
          return "AND o.id = ANY(@ctx_visible)";
        case NodeScopeKind.Exclude:
          parameters.Add(new NpgsqlParameter("ctx_hidden", scope.Ids.ToArray()));
          return "AND NOT (o.id = ANY(@ctx_hidden))";
        default:
          return string.Empty;
      }
    }

    private static bool IsAfter(string sortName, Guid id, string afterName, Guid afterId)
    {
      var byName = string.CompareOrdinal(sortName, afterName);
      return byName > 0 || (byName == 0 && id.CompareTo(afterId) > 0);
    }

    // A part can be absent from its device's manifest; a camera is never "absent" as a row, and a
    // node of another kind has no presence at all.
    private static bool PresentOf(string partKind, bool present) =>
      string.IsNullOrEmpty(partKind) || string.Equals(partKind, DevicePart, StringComparison.Ordinal)
        || present;
  }

  /// <summary>A request the gRPC layer answers with InvalidArgument.</summary>
  public sealed class RpcValidationException(string message) : Exception(message);
}
