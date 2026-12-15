using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;
using VmsMap.Clients;
using VmsMap.Db;
using VmsMap.Domain.Arming;
using VmsMap.Domain.Context;

namespace VmsMap.Domain.Control
{
  /// <summary>
  /// One row of the operator's control list: an object the operator can act on — a camera, a
  /// digital input or a relay — with what it currently resolves to.
  ///
  /// A camera's <c>Armed</c> is its own flag in VmsCfg; a sensor's is what the arming scheme
  /// resolves to (and <c>ArmingSource</c> says where from); a relay is never armed, only switched,
  /// so it carries a live <c>State</c> and no arming at all.
  /// </summary>
  public sealed record ControlObjectRow(
    string ObjectId,
    string SourceKind,
    string SourceId,
    string PartKind,
    string PartToken,
    string Name,
    string DeviceName,
    string SpaceId,
    string SpaceName,
    string State,
    string ArmMode,
    bool AlarmEnabled,
    bool Configured,
    ControlCapabilities Capabilities,
    bool Armed,
    string ArmingSource,
    string ArmingSourceObjectId,
    bool CanControl,
    bool Bypassed = false,
    DateTime? BypassUntil = null)
  {
    public const string DevicePart = "device";
    public const string DeviceKind = "device";

    /// <summary>The wire kind: a device node is "device", anything else is its own part kind.</summary>
    public string Kind => string.Equals(PartKind, DevicePart, StringComparison.Ordinal)
      ? DeviceKind
      : PartKind;
  }

  /// <summary>A page of control objects and the position after it, if there may be more.</summary>
  public sealed record ControlObjectPage(
    IReadOnlyList<ControlObjectRow> Rows,
    bool HasMore,
    string? NextName,
    string? NextId);

  /// <summary>
  /// The server-side list behind the operator's Control panel. It exists so that a deployment of
  /// 100 000 cameras never sends 100 000 objects to a browser: the filters run here, the page is
  /// small, and the caller's right is applied before a row leaves the service.
  ///
  /// A row is a <c>device_node</c>, not a settings row: the physical part exists before an
  /// administrator names it, and the panel shows it with its toggle disabled. Parts of a camera are
  /// one device family — the camera itself, its digital inputs and its relays — and the contract
  /// stays source-addressed so another kind of hub (a fire panel) joins it without a second list.
  /// </summary>
  public sealed class ControlObjectQuery
  {
    private const int DefaultPageSize = 50;
    private const int MaxPageSize = 200;

    // A caller whose rights hide most rows must not make one request walk the whole deployment.
    private const int MaxScanRows = 2000;

    private const string CameraSource = DeviceObjectId.CameraSource;
    private const string DevicePart = ControlObjectRow.DevicePart;
    private const string DigitalInputPart = "digital_input";
    private const string RelayPart = "relay";
    private const string Inherit = "inherit";

    // The state values a part reports. A part's state set holds one of them.
    private const string SensorOpen = "SENSOR_OPEN";
    private const string SensorClosed = "SENSOR_CLOSED";
    private const string RelayActive = "RELAY_ACTIVE";
    private const string RelayInactive = "RELAY_INACTIVE";

    private readonly VmsMapDbContext _db;
    private readonly IRightsService _rights;
    private readonly IDeviceSettingsSource _settings;
    private readonly DeviceObjectSettingsStore _objectSettings;
    private readonly ICameraStateSource _cameraState;
    private readonly EffectiveArmingResolver _arming;
    private readonly ContextScopeQuery _contextScope;

    public ControlObjectQuery(
      VmsMapDbContext db,
      IRightsService rights,
      IDeviceSettingsSource settings,
      DeviceObjectSettingsStore objectSettings,
      ICameraStateSource cameraState,
      EffectiveArmingResolver arming,
      ContextScopeQuery contextScope)
    {
      _db = db;
      _rights = rights;
      _settings = settings;
      _objectSettings = objectSettings;
      _cameraState = cameraState;
      _arming = arming;
      _contextScope = contextScope;
    }

    /// <summary>
    /// Translates the wire kinds to the part kinds they select. An empty list means everything; an
    /// unknown kind is the caller's mistake and raises <see cref="ArgumentException"/>. A kind is
    /// the whole device ("device") or any part kind the registry may declare — a new kind of part
    /// needs no change here.
    /// </summary>
    public static string[]? ParseKinds(IEnumerable<string> kinds)
    {
      var parts = new HashSet<string>(StringComparer.Ordinal);
      foreach (var raw in kinds)
      {
        var kind = raw?.Trim();
        if (string.IsNullOrEmpty(kind))
          continue;
        if (!IsKind(kind))
          throw new ArgumentException(
            $"'{kind}' is not a kind: a lower-case identifier is expected", nameof(kinds));
        parts.Add(kind);
      }

      return parts.Count == 0 ? null : parts.ToArray();
    }

    private static bool IsKind(string kind) =>
      kind.Length > 0
      && kind[0] is >= 'a' and <= 'z'
      && kind.All(c => c is (>= 'a' and <= 'z') or (>= '0' and <= '9') or '_');

    public async Task<ControlObjectPage> ListAsync(
      string? spaceId,
      IReadOnlyList<string> kinds,
      string? deviceId,
      int pageSize,
      string? afterName,
      string? afterId,
      CallerContext caller,
      CancellationToken ct)
    {
      var limit = pageSize <= 0 ? DefaultPageSize : Math.Min(pageSize, MaxPageSize);
      var space = string.IsNullOrWhiteSpace(spaceId) ? null : spaceId;
      var device = string.IsNullOrWhiteSpace(deviceId) ? null : deviceId;
      var parts = ParseKinds(kinds);

      var rows = new List<ControlObjectRow>(limit);
      string? cursorName = string.IsNullOrWhiteSpace(afterName) ? null : afterName;
      string? cursorId = string.IsNullOrWhiteSpace(afterId) ? null : afterId;

      var exhausted = false;
      var scanned = 0;
      while (rows.Count < limit && !exhausted && scanned < MaxScanRows)
      {
        var chunk = await FetchAsync(space, parts, device, limit + 1, cursorName, cursorId, ct);
        exhausted = chunk.Count <= limit;
        var page = exhausted ? chunk : chunk.Take(limit).ToList();
        if (page.Count == 0)
        {
          exhausted = true;
          break;
        }

        scanned += page.Count;
        // A camera is shown to a operator who may watch it live; another device has no live view
        // right of its own, and the map's view right is what puts it in front of the operator.
        var cameraNodes = page
          .Where(r => string.Equals(r.SourceKind, CameraSource, StringComparison.Ordinal))
          .Select(r => r.ObjectId)
          .ToList();
        var otherNodes = page
          .Where(r => !string.Equals(r.SourceKind, CameraSource, StringComparison.Ordinal))
          .Select(r => r.ObjectId)
          .ToList();
        var allowed = await _rights.AllowedAsync(cameraNodes, RightActions.ViewLive, caller, ct);
        if (otherNodes.Count > 0)
        {
          allowed.UnionWith(
            await _rights.AllowedAsync(otherNodes, RightActions.View, caller, ct));
        }

        // The cursor may only move past rows this page actually considered. When the page fills
        // in the middle of a chunk, the rows behind it are not "hidden", they are "not read yet":
        // moving the cursor past them would drop them from every later page.
        var stoppedAt = -1;
        for (var i = 0; i < page.Count; i++)
        {
          var row = page[i];
          if (!allowed.Contains(row.ObjectId))
            continue;

          rows.Add(row);
          if (rows.Count == limit)
          {
            stoppedAt = i;
            break;
          }
        }

        var lastSeen = stoppedAt >= 0 ? page[stoppedAt] : page[^1];
        cursorName = lastSeen.Name;
        cursorId = lastSeen.ObjectId;

        if (stoppedAt >= 0 && stoppedAt < page.Count - 1)
          exhausted = false;

        if (exhausted || rows.Count == limit)
          break;
      }

      if (rows.Count == 0)
        return new ControlObjectPage([], false, null, null);

      var complete = await CompleteAsync(rows, caller, ct);
      var hasMore = !exhausted || scanned >= MaxScanRows;
      var last = complete[^1];

      return new ControlObjectPage(
        complete,
        hasMore,
        hasMore ? last.Name : null,
        hasMore ? last.ObjectId : null);
    }

    /// <summary>
    /// One object by any of its nodes — the canonical one or a replica of it. A replica resolves
    /// through its owner, because the part is the object and the drawing is not. The answer is the
    /// same row the list would show; a node the caller may not see answers null, exactly as if it
    /// did not exist.
    /// </summary>
    public async Task<ControlObjectRow?> FindAsync(
      string nodeId, CallerContext caller, CancellationToken ct)
    {
      var nodeGuid = Utils.ConvertObjectIdToGuid(nodeId);
      if (nodeGuid is null)
        return null;

      var marker = await _db.Markers.AsNoTracking()
        .FirstOrDefaultAsync(m => m.id == nodeGuid.Value, ct);
      if (marker is null)
        return null;

      var canonicalGuid = marker.owner_id ?? marker.id;
      var device = await _db.DeviceNodes.AsNoTracking()
        .FirstOrDefaultAsync(n => n.object_id == canonicalGuid, ct);
      if (device is null)
        return null;

      var canonicalId = Utils.ConvertGuidToObjectId(canonicalGuid);
      // The same rule the list uses: a camera needs its live-view grant, another device its view.
      var action = string.Equals(device.source_kind, CameraSource, StringComparison.Ordinal)
        ? RightActions.ViewLive
        : RightActions.View;
      var allowed = await _rights.AllowedAsync([canonicalId], action, caller, ct);
      if (!allowed.Contains(canonicalId))
        return null;

      var name = (await _db.Markers.AsNoTracking()
        .FirstOrDefaultAsync(m => m.id == canonicalGuid, ct))?.name ?? device.part_token;
      var deviceNode = await _db.DeviceNodes.AsNoTracking()
        .FirstOrDefaultAsync(n => n.source_kind == device.source_kind
                                  && n.source_id == device.source_id
                                  && n.part_kind == DevicePart, ct);
      var deviceName = deviceNode is null
        ? string.Empty
        : (await _db.Markers.AsNoTracking()
            .FirstOrDefaultAsync(m => m.id == deviceNode.object_id, ct))?.name ?? string.Empty;

      var reference = await _db.DevicePlacements.AsNoTracking()
        .FirstOrDefaultAsync(p => p.device_id == device.source_id && p.is_reference, ct);
      var spaceId = reference is null
        ? string.Empty
        : await SpaceOfAsync(reference.object_id, ct);

      // A non-camera's row names the space its selected picture is drawn in; a camera's row always
      // names the reference it stands at, even when another picture of it was clicked.
      if (!string.Equals(device.source_kind, CameraSource, StringComparison.Ordinal)
          && marker.owner_id is not null)
      {
        var replicaSpace = await SpaceOfAsync(marker.id, ct);
        if (!string.IsNullOrEmpty(replicaSpace))
          spaceId = replicaSpace;
      }
      var spaceName = string.IsNullOrEmpty(spaceId)
        ? string.Empty
        : (await _db.Markers.AsNoTracking()
            .FirstOrDefaultAsync(m => m.id == Utils.ConvertObjectIdToGuid(spaceId)!.Value, ct))?.name
          ?? string.Empty;

      var state = await LiveStateAsync(canonicalGuid, ct);
      var row = new ControlObjectRow(
        canonicalId,
        device.source_kind,
        device.source_id,
        device.part_kind,
        device.part_token,
        name,
        deviceName,
        spaceId,
        spaceName,
        state,
        string.Empty,
        false,
        false,
        ControlCapabilities.None,
        false,
        string.Empty,
        string.Empty,
        false);

      var complete = await CompleteAsync([row], caller, ct);
      return complete[0];
    }

    /// <summary>
    /// Adds what the page needs from outside the tree: the configured mode and alarm flag, the
    /// effective arming of the sensors, the camera flags, the live state, and whether the caller
    /// may drive an action. All of them are batch reads.
    /// </summary>
    private async Task<List<ControlObjectRow>> CompleteAsync(
      List<ControlObjectRow> rows, CallerContext caller, CancellationToken ct)
    {
      var deviceIds = rows
        .Select(r => r.SourceId)
        .Distinct(StringComparer.Ordinal)
        .ToList();
      var settings = await _settings.ListManyAsync(deviceIds, ct);
      // The row's own mode and alarm rule come from the map, where a device object's behaviour
      // lives; the settings above only say whether an administrator configured the part at all.
      var objectSettings = await _objectSettings.GetManyAsync(
        rows.Select(r => r.ObjectId).ToList(), ct);

      // A camera and its sensors resolve through one scheme: the camera's own mode, else the zone
      // it stands in. Another device is not guarded this way — only the camera has an armed flag.
      var armables = rows
        .Where(r => string.Equals(r.PartKind, DigitalInputPart, StringComparison.Ordinal)
                    || (string.Equals(r.PartKind, DevicePart, StringComparison.Ordinal)
                        && string.Equals(r.SourceKind, CameraSource, StringComparison.Ordinal)))
        .Select(r => new ArmingSubject(r.ObjectId, r.SourceId, r.PartKind, r.PartToken))
        .ToList();
      var arming = armables.Count == 0
        ? new Dictionary<string, NodeArmingInfo>(StringComparer.Ordinal)
        : await _arming.ResolveManyAsync(armables, ct);

      var control = await _rights.AllowedAsync(
        rows.Select(r => r.ObjectId).ToList(), RightActions.Control, caller, ct);

      var result = new List<ControlObjectRow>(rows.Count);
      foreach (var row in rows)
      {
        var isDeviceRow = string.Equals(row.PartKind, DevicePart, StringComparison.Ordinal);
        var isCamera = isDeviceRow
          && string.Equals(row.SourceKind, CameraSource, StringComparison.Ordinal);
        var isSensor = string.Equals(row.PartKind, DigitalInputPart, StringComparison.Ordinal);

        var configured = settings.GetValueOrDefault(row.SourceId)?.FirstOrDefault(s =>
          string.Equals(s.Kind, row.PartKind, StringComparison.Ordinal)
          && string.Equals(s.Token, row.PartToken, StringComparison.Ordinal));
        var own = objectSettings.GetValueOrDefault(row.ObjectId)
          ?? DeviceObjectSettings.Default(row.ObjectId);

        // The policy that validates every write also describes what may be written: same modes,
        // same kinds. The row only adds the availability around them. Only a camera's whole-device
        // row is guarded; another device's row has no armed flag to write.
        var armability = isDeviceRow && !isCamera
          ? Armability.NotArmable
          : ArmingPolicy.ForPart(row.PartKind, configured is not null) ?? Armability.NotArmable;
        var capabilities = new ControlCapabilities(
          armability.Modes,
          string.Equals(row.PartKind, RelayPart, StringComparison.Ordinal));

        if (isDeviceRow)
        {
          var device = isCamera ? arming.GetValueOrDefault(row.ObjectId) : null;
          result.Add(row with
          {
            Configured = true,
            Capabilities = capabilities,
            ArmMode = isCamera ? device?.Mode ?? Inherit : string.Empty,
            Armed = device?.Armed ?? false,
            ArmingSource = device?.Source ?? EffectiveArmingResolver.None,
            ArmingSourceObjectId = device?.SourceObjectId ?? string.Empty,
            CanControl = control.Contains(row.ObjectId),
            Bypassed = device?.Bypassed ?? false,
            BypassUntil = device?.BypassUntil,
          });
          continue;
        }

        var resolved = isSensor ? arming.GetValueOrDefault(row.ObjectId) : null;
        result.Add(row with
        {
          ArmMode = isSensor ? own.Mode : string.Empty,
          AlarmEnabled = isSensor && own.AlarmEnabled,
          Configured = configured is not null,
          Capabilities = capabilities,
          Armed = resolved?.Armed ?? false,
          ArmingSource = resolved?.Source ?? string.Empty,
          ArmingSourceObjectId = resolved?.SourceObjectId ?? string.Empty,
          CanControl = control.Contains(row.ObjectId),
          Bypassed = resolved?.Bypassed ?? false,
          BypassUntil = resolved?.BypassUntil,
        });
      }

      return result;
    }

    /// <summary>
    /// One keyset page straight from the database, ordered by the object's name. A relational
    /// database walks the space's subtree with one CTE; the tests' in-memory provider gets the
    /// same selection in LINQ, because the provider has no SQL to run.
    /// </summary>
    private async Task<List<ControlObjectRow>> FetchAsync(
      string? spaceId,
      IReadOnlyList<string>? parts,
      string? deviceId,
      int limit,
      string? afterName,
      string? afterId,
      CancellationToken ct)
    {
      return _db.Database.IsRelational()
        ? await FetchRelationalAsync(spaceId, parts, deviceId, limit, afterName, afterId, ct)
        : await FetchInMemoryAsync(spaceId, parts, deviceId, limit, afterName, afterId, ct);
    }

    private async Task<List<ControlObjectRow>> FetchRelationalAsync(
      string? spaceId,
      IReadOnlyList<string>? parts,
      string? deviceId,
      int limit,
      string? afterName,
      string? afterId,
      CancellationToken ct)
    {
      // The same scope the alarm list and the rights check use: a camera stands where its
      // reference replica stands, another kind stands wherever any picture of it is drawn. One
      // resolver, so a space's control list, its alarms and its rights cannot disagree.
      var scope = spaceId is null
        ? null
        : _contextScope.BuildScope(
            Guid.Parse(spaceId), includeDescendants: true, includeDevices: true);

      // The space a non-camera row reports is the one its picture stands in, not the reference
      // it may have elsewhere: a panel drawn on the second floor must not say "first floor" when
      // the list is that floor's. The reference wins only when it is itself inside the area.
      var matchedCte = scope is null
        ? string.Empty
        : """

          ,
          matched AS (
            SELECT device.source_kind,
                   device.source_id,
                   COALESCE(
                     MIN(CASE WHEN p.is_reference THEN g.canvas_id::text END),
                     MIN(g.canvas_id::text))::uuid AS canvas_id
            FROM objects replica
            JOIN geo_objects g ON g.id = replica.id AND g.canvas_id IS NOT NULL
            JOIN device_node device
              ON device.object_id = replica.owner_id
             AND device.source_kind <> 'camera'
             AND device.part_kind = 'device'
            LEFT JOIN device_placement p ON p.object_id = replica.id
            WHERE replica.id IN (SELECT id FROM scope)
            GROUP BY device.source_kind, device.source_id
          )
          """;
      var spaceCte = scope is null ? string.Empty : scope.Cte + matchedCte;
      var spaceClause = scope is null ? string.Empty : "AND dn.object_id IN (SELECT id FROM scope)";
      var matchedJoins = scope is null
        ? string.Empty
        : """
          LEFT JOIN matched m
                 ON m.source_kind = dn.source_kind
                AND m.source_id = dn.source_id
          LEFT JOIN objects mspace ON mspace.id = m.canvas_id
          """;
      var spaceIdColumn = scope is null
        ? "g.canvas_id::text"
        : "COALESCE(m.canvas_id::text, g.canvas_id::text)";
      var spaceNameColumn = scope is null ? "space.name" : "COALESCE(mspace.name, space.name)";
      var deviceClause = deviceId is null ? string.Empty : "AND dn.source_id = @device";
      var cursorClause = afterName is null
        ? string.Empty
        : "AND (part.name, dn.object_id) > (@after_name, @after_id)";
      var partClause = parts is null ? string.Empty : "AND dn.part_kind = ANY(@parts)";

      var sql = $"""
        {spaceCte}
        SELECT dn.object_id,
               dn.source_kind,
               dn.source_id::text,
               dn.part_kind,
               dn.part_token,
               part.name,
               COALESCE(device.name, ''),
               COALESCE({spaceIdColumn}, ''),
               COALESCE({spaceNameColumn}, ''),
               COALESCE(sv.state, '')
        FROM device_node dn
        JOIN objects part ON part.id = dn.object_id
        LEFT JOIN device_placement p ON p.device_id = dn.source_id AND p.is_reference
        LEFT JOIN geo_objects g ON g.id = p.object_id
        LEFT JOIN objects space ON space.id = g.canvas_id
        {matchedJoins}
        LEFT JOIN device_node device_dn
               ON device_dn.source_kind = dn.source_kind
              AND device_dn.source_id = dn.source_id
              AND device_dn.part_kind = '{DevicePart}'
        LEFT JOIN objects device ON device.id = device_dn.object_id
        LEFT JOIN object_state_values sv
               ON sv.object_id = dn.object_id
              AND sv.state IN ('{SensorOpen}', '{SensorClosed}', '{RelayActive}', '{RelayInactive}')
        WHERE true
          {partClause}
          {spaceClause}
          {deviceClause}
          {cursorClause}
        ORDER BY part.name, dn.object_id
        LIMIT @limit;
        """;

      var result = new List<ControlObjectRow>(limit);
      var connection = _db.Database.GetDbConnection();
      var opened = connection.State != System.Data.ConnectionState.Open;
      if (opened)
        await _db.Database.OpenConnectionAsync(ct);

      try
      {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = sql;
        cmd.Transaction = _db.Database.CurrentTransaction?.GetDbTransaction();

        if (scope is not null)
        {
          foreach (var parameter in scope.Parameters)
            cmd.Parameters.Add(parameter);
        }
        if (deviceId is not null)
          cmd.Parameters.Add(new NpgsqlParameter("device", Guid.Parse(deviceId)));
        if (parts is not null)
          cmd.Parameters.Add(new NpgsqlParameter("parts", parts.ToArray()));
        if (afterName is not null)
        {
          cmd.Parameters.Add(new NpgsqlParameter("after_name", afterName));
          cmd.Parameters.Add(new NpgsqlParameter("after_id", Guid.Parse(afterId!)));
        }
        cmd.Parameters.Add(new NpgsqlParameter("limit", limit));

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
          result.Add(new ControlObjectRow(
            reader.GetGuid(0).ToString(),
            reader.GetString(1),
            reader.GetString(2),
            reader.GetString(3),
            reader.GetString(4),
            reader.GetString(5),
            reader.GetString(6),
            reader.GetString(7),
            reader.GetString(8),
            LogicalState(reader.GetString(9)),
            string.Empty,
            false,
            false,
            ControlCapabilities.None,
            false,
            string.Empty,
            string.Empty,
            false));
        }
      }
      finally
      {
        if (opened)
          await _db.Database.CloseConnectionAsync();
      }

      return result;
    }

    private async Task<List<ControlObjectRow>> FetchInMemoryAsync(
      string? spaceId,
      IReadOnlyList<string>? parts,
      string? deviceId,
      int limit,
      string? afterName,
      string? afterId,
      CancellationToken ct)
    {
      // The same rule the relational branch composes as SQL: a camera through its reference
      // placement, another kind through every picture of it drawn in the area.
      var scope = spaceId is null
        ? null
        : await _contextScope.ResolveAsync(
            Guid.Parse(spaceId), includeDescendants: true, includeDevices: true, ct);

      var nodes = await _db.DeviceNodes.AsNoTracking()
        .ToListAsync(ct);
      if (parts is not null)
        nodes = nodes.Where(n => parts.Contains(n.part_kind, StringComparer.Ordinal)).ToList();
      if (deviceId is not null)
        nodes = nodes.Where(n => string.Equals(n.source_id, deviceId, StringComparison.Ordinal)).ToList();
      var placements = await _db.DevicePlacements.AsNoTracking()
        .Where(p => p.is_reference)
        .ToDictionaryAsync(p => p.device_id, StringComparer.Ordinal, ct);
      var canvases = await _db.GeoObjects.AsNoTracking()
        .Where(g => g.canvas_id != null)
        .ToDictionaryAsync(g => g.id, g => g.canvas_id!.Value, ct);
      var markers = await _db.Markers.AsNoTracking()
        .ToDictionaryAsync(m => m.id, ct);
      var deviceNodes = (await _db.DeviceNodes.AsNoTracking()
          .Where(n => n.part_kind == DevicePart)
          .Select(n => new { n.source_kind, n.source_id, n.object_id })
          .ToListAsync(ct))
        .ToDictionary(n => (n.source_kind, n.source_id), n => n.object_id);

      // The space each non-camera family reports in this query: the picture that brought it into
      // the area, the reference winning when it is inside. A camera keeps its reference.
      var matchedSpaces = new Dictionary<(string Kind, string Id), Guid>();
      if (scope is not null)
      {
        var familyOf = deviceNodes.ToDictionary(entry => entry.Value, entry => entry.Key);
        var candidates = new Dictionary<(string Kind, string Id), (Guid Canvas, Guid Replica, bool Reference)>();
        foreach (var (objectId, marker) in markers)
        {
          if (marker.owner_id is null
              || !scope.Contains(objectId)
              || !canvases.TryGetValue(objectId, out var canvas)
              || !familyOf.TryGetValue(marker.owner_id.Value, out var family)
              || string.Equals(family.source_kind, CameraSource, StringComparison.Ordinal))
            continue;

          var isReference = placements.TryGetValue(family.source_id, out var reference)
            && reference.object_id == objectId;
          if (!candidates.TryGetValue(family, out var current)
              || (isReference && !current.Reference)
              || (isReference == current.Reference && objectId.CompareTo(current.Replica) < 0))
          {
            candidates[family] = (canvas, objectId, isReference);
          }
        }

        foreach (var (family, candidate) in candidates)
          matchedSpaces[family] = candidate.Canvas;
      }

      var states = await LiveStatesAsync(
        nodes.Select(n => n.object_id).ToList(), ct);

      var rows = new List<ControlObjectRow>();
      foreach (var node in nodes)
      {
        // A camera with no reference placement stands nowhere; another kind stands wherever one
        // of its pictures is drawn. The list still has both when no space was asked for.
        placements.TryGetValue(node.source_id, out var placement);
        if (scope is not null && !scope.Contains(node.object_id))
          continue;

        var name = markers.GetValueOrDefault(node.object_id)?.name ?? node.part_token;
        if (afterName is not null && !IsAfter(name, node.object_id.ToString(), afterName, afterId!))
          continue;

        var spaceIdOfRow = matchedSpaces.TryGetValue(
          (node.source_kind, node.source_id), out var matched)
            ? (Guid?)matched
            : placement is null
              ? (Guid?)null
              : canvases.GetValueOrDefault(placement.object_id);
        var deviceName = deviceNodes.TryGetValue((node.source_kind, node.source_id), out var deviceNode)
          ? markers.GetValueOrDefault(deviceNode)?.name ?? string.Empty
          : string.Empty;
        var spaceName = spaceIdOfRow is null
          ? string.Empty
          : markers.GetValueOrDefault(spaceIdOfRow.Value)?.name ?? string.Empty;

        rows.Add(new ControlObjectRow(
          node.object_id.ToString(),
          node.source_kind,
          node.source_id,
          node.part_kind,
          node.part_token,
          name,
          deviceName,
          spaceIdOfRow?.ToString() ?? string.Empty,
          spaceName,
          LogicalState(states.GetValueOrDefault(node.object_id) ?? string.Empty),
          string.Empty,
          false,
          false,
          ControlCapabilities.None,
          false,
          string.Empty,
          string.Empty,
          false));
      }

      return rows
        .OrderBy(r => r.Name, StringComparer.Ordinal)
        .ThenBy(r => r.ObjectId, StringComparer.Ordinal)
        .Take(limit)
        .ToList();
    }

    /// <summary>The state a part reports, read once for a page of them.</summary>
    private async Task<Dictionary<Guid, string>> LiveStatesAsync(
      IReadOnlyCollection<Guid> ids, CancellationToken ct)
    {
      if (ids.Count == 0)
        return new Dictionary<Guid, string>();

      var wanted = new[] { SensorOpen, SensorClosed, RelayActive, RelayInactive };
      var values = await _db.Set<DBObjectStateValue>().AsNoTracking()
        .Where(v => ids.Contains(v.object_id) && wanted.Contains(v.state))
        .Select(v => new { v.object_id, v.state })
        .ToListAsync(ct);

      return values
        .GroupBy(v => v.object_id)
        .ToDictionary(g => g.Key, g => g.First().state);
    }

    private async Task<string> LiveStateAsync(Guid id, CancellationToken ct)
    {
      var states = await LiveStatesAsync([id], ct);
      return LogicalState(states.GetValueOrDefault(id) ?? string.Empty);
    }

    /// <summary>The nearest canvas above a placed replica: the space its picture stands in.</summary>
    private async Task<string> SpaceOfAsync(Guid replicaId, CancellationToken ct)
    {
      var canvas = await _db.GeoObjects.AsNoTracking()
        .Where(g => g.id == replicaId && g.canvas_id != null)
        .Select(g => g.canvas_id)
        .FirstOrDefaultAsync(ct);
      return canvas?.ToString() ?? string.Empty;
    }

    // The map's state names say what the device reports; the wire says what an operator reads.
    private static string LogicalState(string raw) => raw switch
    {
      SensorOpen => "open",
      SensorClosed => "closed",
      RelayActive => "active",
      RelayInactive => "inactive",
      _ => string.Empty,
    };

    private static bool IsAfter(string name, string id, string afterName, string afterId)
    {
      var byName = string.CompareOrdinal(name, afterName);
      return byName > 0 || (byName == 0 && string.CompareOrdinal(id, afterId) > 0);
    }
  }
}
