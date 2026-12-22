using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Google.Protobuf;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using Microsoft.EntityFrameworkCore;
using VmsMap.Db;
using VmsMap.Domain;
using MapProto = Vms.Map;

namespace VmsMap.Grpc
{
  // The read half of MapService. VmsMap owns the tree read model as well as the write one, so
  // every answer is built here from the repositories rather than read back over another service.
  // Reads that can return more than one node ask IRightsService first: a node the caller has no
  // `view` on never leaves the process.
  public partial class MapServiceImpl
  {
    // ── Objects ───────────────────────────────────────────────────────────────────────────────

    public override async Task<MapProto.GetByParentResponse> GetByParent(
      MapProto.GetByParentRequest request, ServerCallContext context)
    {
      var ct = context.CancellationToken;
      var caller = ToCaller(request.Caller);
      var parentId = request.ParentId ?? string.Empty;

      // Child first from the repository; the browser draws the chain root first.
      var parents = await _mapService.GetByChildIdAsync(parentId);
      parents.Reverse();

      var children = await _mapService.GetByParentIdAsync(
        parentId, request.StartId ?? string.Empty, request.EndId ?? string.Empty,
        request.Count > 0 ? request.Count : 10_000);

      var candidates = children.Keys
        .Concat(parents.Select(p => p.id).Where(id => !string.IsNullOrEmpty(id))!)
        .Distinct(StringComparer.Ordinal)
        .ToList();
      var visible = await _rightsService.VisibleAsync(candidates, caller, ct);

      children = children
        .Where(kv => visible.Contains(kv.Key))
        .ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal);
      parents = parents.Where(p => p.id is not null && visible.Contains(p.id)).ToList();

      var top = await _mapService.GetTopChildren(children.Keys.ToList());
      var cameras = await CameraIdsAsync(children.Keys, ct);
      var kinds = await NodeKindLookup.ResolveAsync(_db, candidates, ct);
      var presence = await PresenceLookup.ResolveAsync(_db, candidates, ct);
      var devices = await DeviceIdsAsync(candidates, ct);

      var guids = children.Keys
        .Select(Utils.ConvertObjectIdToGuid)
        .Where(g => g.HasValue)
        .Select(g => g!.Value)
        .ToList();

      return new MapProto.GetByParentResponse
      {
        ParentId = parentId,
        Parents =
        {
          parents.Select(p =>
          {
            devices.TryGetValue(p.id ?? string.Empty, out var device);
            return ToMarker(
              p, false, null, kinds.GetValueOrDefault(p.id ?? string.Empty, NodeKind.Object),
              PresentOf(presence, p.id ?? string.Empty),
              sourceKind: device.SourceKind,
              deviceId: device.DeviceId);
          })
        },
        Children =
        {
          children.Select(kv =>
          {
            devices.TryGetValue(kv.Key, out var device);
            return ToMarker(
              kv.Value, top.ContainsKey(kv.Key), cameras.GetValueOrDefault(kv.Key),
              kinds.GetValueOrDefault(kv.Key, NodeKind.Object),
              PresentOf(presence, kv.Key),
              sourceKind: device.SourceKind,
              deviceId: device.DeviceId);
          })
        },
        StartId = guids.Count > 0 ? Utils.ConvertGuidToObjectId(guids.Min()) : string.Empty,
        EndId = guids.Count > 0 ? Utils.ConvertGuidToObjectId(guids.Max()) : string.Empty,
      };
    }

    public override async Task<MapProto.Figures> GetByIds(
      MapProto.GetByIdsRequest request, ServerCallContext context)
    {
      var ids = await VisibleAsync(request.Ids, request.Caller, context.CancellationToken);
      return await FiguresAsync(ids, context.CancellationToken);
    }

    public override async Task<MapProto.MarkerList> GetMarkersByIds(
      MapProto.GetByIdsRequest request, ServerCallContext context)
    {
      var ct = context.CancellationToken;
      var ids = await VisibleAsync(request.Ids, request.Caller, ct);

      var markers = await _mapService.GetAsync(ids.ToList());
      var top = await _mapService.GetTopChildren(ids.ToList());
      var cameras = await CameraIdsAsync(ids, ct);
      var kinds = await NodeKindLookup.ResolveAsync(_db, ids, ct);
      var presence = await PresenceLookup.ResolveAsync(_db, ids, ct);

      return new MapProto.MarkerList
      {
        Markers =
        {
          markers.Values.Select(m => ToMarker(
            m, top.ContainsKey(m.id ?? string.Empty),
            cameras.GetValueOrDefault(m.id ?? string.Empty),
            kinds.GetValueOrDefault(m.id ?? string.Empty, NodeKind.Object),
            PresentOf(presence, m.id ?? string.Empty)))
        }
      };
    }

    public override async Task<MapProto.Figures> GetByBox(
      MapProto.GetByBoxRequest request, ServerCallContext context)
    {
      var ct = context.CancellationToken;
      var caller = ToCaller(request.Caller);
      var box = ToBoxDto(request.Box);

      // A copy of a diagram opens on the diagram's own paper, and its figures are stored on the
      // diagram's canvas — resolve before the spatial read, or the query looks for them on the
      // copy, where nothing is ever drawn.
      box.canvas_id = await DiagramRepresentations.ResolveCanvasAsync(_db, box.canvas_id, ct);

      // The cursor is read here, at the boundary: a malformed one is a client bug, and answering
      // "nothing after it" would pass for the end of the canvas.
      if (!string.IsNullOrEmpty(request.AfterId))
      {
        if (!Guid.TryParse(request.AfterId, out var afterId))
          throw new RpcException(new Status(StatusCode.InvalidArgument, "after_id must be a UUID"));
        box.after_id = afterId;
      }

      var ids = new List<string>();
      if (request.PropertyFilter.Count > 0)
      {
        var props = await _mapService.GetPropByValuesAsync(
          new ObjPropsSearchDTO
          {
            props = request.PropertyFilter
              .Select(p => new KeyValueDTO { prop_name = p.PropName, str_val = p.StrVal })
              .ToList(),
          },
          null, 1, 1000);

        ids.AddRange(props.Select(p => p.id).Where(id => !string.IsNullOrEmpty(id))!);
        if (ids.Count > 0)
        {
          box.ids ??= [];
          box.ids.AddRange(ids);
        }
      }

      var read = await _geoService.GetGeoAsync(box);
      var visible = await _rightsService.VisibleAsync(read.Objects.Keys.ToList(), caller, ct);
      var geo = read.Objects
        .Where(kv => visible.Contains(kv.Key))
        .ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal);

      var figures = await _mapService.GetFigures(geo);

      // A canvas is drawn whole: the client shows the composition of one space and paging it into
      // centroids would drop the very containers it exists to draw. A rectangle keeps the cut.
      // Either way the read's own cut, if any, travels with the answer, and so does where to
      // continue.
      if (!string.IsNullOrEmpty(box.canvas_id) || figures.figs.Count < 1000)
      {
        var whole = await ToProtoFiguresAsync(figures, geo.Keys, ct);
        whole.Truncated = read.Truncated;
        whole.NextCursor = read.NextCursor ?? string.Empty;
        return whole;
      }

      var zooms = await _levelService.GetAllZooms();
      figures.figs.Sort(new ZoomComparer(zooms));

      var raw = figures.figs.Take(500).ToList();
      var rest = figures.figs.Skip(500).ToList();
      var centroids = KMeans.GetCentroids(rest, Math.Max(100, 1 + rest.Count / 1000));
      centroids.figs.AddRange(raw);

      // A clustered answer has no cursor, even when the read was cut: centroids are an aggregate
      // of the read rather than its prefix, so pages of them cannot be added up into one map.
      // The flag still says the cluster is not the whole rectangle; narrowing it is the way on.
      var clustered = await ToProtoFiguresAsync(centroids, geo.Keys, ct);
      clustered.Truncated = read.Truncated;
      return clustered;
    }

    public override async Task<MapProto.MarkerList> GetByName(
      MapProto.GetByNameRequest request, ServerCallContext context)
    {
      var markers = await _mapService.GetByNameAsync(request.Name ?? string.Empty);
      return await MarkersAsync(markers, request.Caller, context.CancellationToken);
    }

    public override async Task<MapProto.MarkerList> SearchDeviceNodes(
      MapProto.SearchDeviceNodesRequest request, ServerCallContext context)
    {
      var query = request.Query?.Trim() ?? string.Empty;
      // One character is not a search: it would return the cap's worth of the first alphabet.
      if (query.Length < 2)
        return new MapProto.MarkerList();

      var limit = Math.Clamp(request.Limit > 0 ? request.Limit : 50, 1, 50);
      var markers = await _mapService.SearchDeviceNodesAsync(query, limit);
      return await MarkersAsync(markers, request.Caller, context.CancellationToken);
    }

    /// <summary>The one rendering of a set of nodes: rights first, then children, camera and kind.</summary>
    private async Task<MapProto.MarkerList> MarkersAsync(
      Dictionary<string, BaseMarkerDTO> markers, MapProto.Caller callerDto, CancellationToken ct)
    {
      var caller = ToCaller(callerDto);
      var visible = await _rightsService.VisibleAsync(markers.Keys, caller, ct);
      markers = markers
        .Where(kv => visible.Contains(kv.Key))
        .ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal);

      var top = await _mapService.GetTopChildren(markers.Keys.ToList());
      var cameras = await CameraIdsAsync(markers.Keys, ct);
      var kinds = await NodeKindLookup.ResolveAsync(_db, markers.Keys, ct);
      var presence = await PresenceLookup.ResolveAsync(_db, markers.Keys, ct);
      var devices = await DeviceIdsAsync(markers.Keys, ct);

      return new MapProto.MarkerList
      {
        Markers =
        {
          markers.Select(kv =>
          {
            devices.TryGetValue(kv.Key, out var device);
            return ToMarker(
              kv.Value, top.ContainsKey(kv.Key), cameras.GetValueOrDefault(kv.Key),
              kinds.GetValueOrDefault(kv.Key, NodeKind.Object),
              PresentOf(presence, kv.Key),
              sourceKind: device.SourceKind,
              deviceId: device.DeviceId);
          })
        }
      };
    }

    public override async Task<MapProto.Figures> GetByParams(
      MapProto.GetByParamsRequest request, ServerCallContext context)
    {
      var ct = context.CancellationToken;

      var props = await _mapService.GetPropByValuesAsync(
        new ObjPropsSearchDTO
        {
          props = request.Props
            .Select(p => new KeyValueDTO { prop_name = p.PropName, str_val = p.StrVal })
            .ToList(),
        },
        request.StartId ?? string.Empty,
        request.Forward,
        request.Count > 0 ? request.Count : 100);

      var ids = props.Select(p => p.id).Where(id => !string.IsNullOrEmpty(id)).ToList();
      var visible = await VisibleAsync(ids, request.Caller, ct);
      return await FiguresAsync(visible, ct);
    }

    public override async Task<MapProto.ObjProps> GetObjProps(
      MapProto.GetObjPropsRequest request, ServerCallContext context)
    {
      var ct = context.CancellationToken;
      var caller = ToCaller(request.Caller);

      if (string.IsNullOrWhiteSpace(request.Id) ||
          !await _rightsService.IsAllowedAsync(request.Id, RightActions.View, caller, ct))
      {
        return new MapProto.ObjProps();
      }

      var marker = await _mapService.GetAsync(request.Id);
      if (marker is null)
        return new MapProto.ObjProps();

      var kinds = await NodeKindLookup.ResolveAsync(_db, [request.Id], ct);
      var presence = await PresenceLookup.ResolveAsync(_db, [request.Id], ct);
      // The panel that opens on this read replaces the node in the client's store: a hard-coded
      // "no children" here would take the "enter" action away from every container the moment it
      // is selected.
      var top = await _mapService.GetTopChildren([request.Id]);
      var result = new MapProto.ObjProps
      {
        Marker = ToMarker(
          marker, top.ContainsKey(request.Id),
          (await CameraIdsAsync([request.Id], ct)).GetValueOrDefault(request.Id),
          kinds.GetValueOrDefault(request.Id, NodeKind.Object),
          PresentOf(presence, request.Id)),
      };

      var props = await _mapService.GetPropAsync(request.Id);
      if (props?.extra_props is { Count: > 0 })
        result.ExtraProps.AddRange(props.extra_props.Select(ToProto));

      var visual = (await _visualService.GetListByIdsAsync([request.Id]))
        .GetValueOrDefault(request.Id);
      if (visual is not null)
        result.Visual = ToProto(visual);

      // A diagram says whose it is: its registry row is the only thing that knows, and the panel
      // names the device and links to it from there.
      if (Utils.ConvertObjectIdToGuid(request.Id) is { } nodeGuid)
      {
        var device = await _db.DeviceDiagrams.AsNoTracking()
          .Where(d => d.object_id == nodeGuid)
          .Select(d => new { d.source_kind, d.source_id })
          .FirstOrDefaultAsync(ct);
        if (device is not null)
        {
          var nodeId = string.Equals(device.source_kind, DeviceObjectId.CameraSource, StringComparison.Ordinal)
            ? CameraObjectId.For(device.source_id)
            : string.Empty;

          // The camera's canonical node is not the node that was asked for, and a right on the
          // diagram's canvas does not reach it: a node the caller may not see never leaves the
          // service, and its name would be the same leak. The panel then offers no link.
          if (nodeId.Length > 0
              && !await _rightsService.IsAllowedAsync(nodeId, RightActions.View, caller, ct))
          {
            nodeId = string.Empty;
          }

          result.Device = new MapProto.DeviceRef
          {
            SourceKind = device.source_kind,
            SourceId = device.source_id,
            NodeId = nodeId,
            Name = nodeId.Length == 0
              ? string.Empty
              : (await _mapService.GetAsync(nodeId))?.name ?? string.Empty,
          };
        }
      }

      var geo = await _geoService.GetGeoObjectAsync(request.Id);
      if (!string.IsNullOrEmpty(geo?.zoom_level))
      {
        var level = await _levelService.GetByZoomLevel(geo.zoom_level);
        if (level is not null)
        {
          result.ZoomMin = level.zoom_min;
          result.ZoomMax = level.zoom_max;
        }
      }

      return result;
    }

    public override async Task<MapProto.Marker> CreateReplica(
      MapProto.CreateReplicaRequest request, ServerCallContext context)
    {
      var ct = context.CancellationToken;
      var caller = ToCaller(request.Caller);

      await using var tx = _db.Database.IsRelational()
        ? await _db.Database.BeginTransactionAsync(ct)
        : null;

      // The locks come before the reads below: a copy must not be made for an owner that a
      // concurrent removal is taking away. A removal takes these same locks before it reads the
      // replicas it deletes, so one of the two waits — and a copy created first is inside the set
      // the removal deletes.
      await MapLocks.AcquireAllAsync(_db, ct);

      var owner = await _mapService.GetAsync(request.OwnerId);
      if (owner is null)
        throw new RpcException(new Status(StatusCode.InvalidArgument, "The owner node does not exist"));

      if (string.IsNullOrWhiteSpace(request.ParentId))
        throw new RpcException(new Status(StatusCode.InvalidArgument, "A replica needs a parent"));

      if (!await _rightsService.IsAllowedAsync(request.ParentId, RightActions.Edit, caller, ct))
        throw new RpcException(new Status(StatusCode.PermissionDenied, "No edit right on the parent"));

      // An unnamed replica is named by its owner and its own number, and the server picks the
      // number — `cam1 rep1` — so two callers cannot give two pictures the same name.
      var name = request.Name;
      if (string.IsNullOrWhiteSpace(name))
      {
        var replicaNames = await _db.Markers.AsNoTracking()
          .Where(m => m.owner_id == Utils.ConvertObjectIdToGuid(request.OwnerId))
          .Select(m => m.name)
          .ToListAsync(ct);
        name = ReplicaNames.Next(owner.name, replicaNames);
      }

      var dto = new BaseMarkerDTO
      {
        parent_id = request.ParentId,
        owner_id = request.OwnerId,
        name = name,
      };

      await _mapUpdateService.UpdateObjects([dto]);

      // The write resolves a replica's owner to the original; the copy below follows what the
      // node now shows, not what the caller named.
      var resolvedOwnerId = dto.owner_id!;

      var ownerProps = await _mapService.GetPropAsync(resolvedOwnerId);
      if (ownerProps?.extra_props is { Count: > 0 })
      {
        await _mapService.UpdatePropAsync([
          new ObjPropsDTO { id = dto.id, extra_props = ownerProps.extra_props }
        ]);
      }

      var ownerVisual = (await _visualService.GetListByIdsAsync([resolvedOwnerId]))
        .GetValueOrDefault(resolvedOwnerId);
      if (ownerVisual is not null)
      {
        await _visualService.UpdateListAsync([
          ownerVisual with { object_id = dto.id }
        ]);
      }

      if (tx is not null)
        await tx.CommitAsync(ct);

      var kinds = await NodeKindLookup.ResolveAsync(_db, [dto.id!], ct);
      var presence = await PresenceLookup.ResolveAsync(_db, [dto.id!], ct);
      return ToMarker(
        dto, false,
        (await CameraIdsAsync([dto.id!], ct)).GetValueOrDefault(dto.id!),
        kinds.GetValueOrDefault(dto.id!, NodeKind.Object),
        PresentOf(presence, dto.id!));
    }

    // ── States ────────────────────────────────────────────────────────────────────────────────

    public override async Task<MapProto.ObjectStateList> GetStates(
      MapProto.GetStatesRequest request, ServerCallContext context)
    {
      var ct = context.CancellationToken;
      var ids = await VisibleAsync(request.Ids, request.Caller, ct);
      var states = await StatesForAsync(ids, ct);

      return new MapProto.ObjectStateList
      {
        States =
        {
          ids.Where(states.ContainsKey).Select(id => ToProto(states[id]))
        }
      };
    }

    public override async Task<MapProto.ContextStateList> GetContextStates(
      MapProto.GetContextStatesRequest request, ServerCallContext context)
    {
      var ct = context.CancellationToken;
      if (string.IsNullOrWhiteSpace(request.ObjectId))
        throw new RpcException(new Status(StatusCode.InvalidArgument, "object_id is required"));

      async Task<MapProto.ContextStateList> ReadAsync()
      {
        var page = await _contextStates.ListAsync(
          request.ObjectId,
          request.IncludeDescendants,
          request.IncludeDevices,
          request.PageSize,
          request.After?.AfterName,
          request.After?.AfterId,
          ToCaller(request.Caller),
          ct);

        var list = new MapProto.ContextStateList { HasMore = page.HasMore };
        foreach (var row in page.Rows)
        {
          list.Items.Add(new MapProto.ContextStateRow
          {
            Id = row.Id,
            Name = row.Name,
            NodeKind = row.NodeKind,
            States = { row.States },
            Timestamp = ToTimestamp(row.Timestamp),
            Version = row.Version,
            Alarm = row.Alarm,
            ChildrenAlarms = row.ChildrenAlarms,
            Present = row.Present,
          });
        }

        if (page.HasMore && page.NextName is not null)
        {
          list.Next = new MapProto.StateCursor
          {
            AfterName = page.NextName,
            AfterId = page.NextId ?? string.Empty,
          };
        }

        return list;
      }

      try
      {
        if (!_db.Database.IsRelational())
          return await ReadAsync();

        // The visible set and the page must come from one snapshot: a node created after the set
        // was computed is absent from both, so an Exclude or a non-admin All cannot let it through.
        await using var transaction = await _db.Database.BeginTransactionAsync(
          IsolationLevel.RepeatableRead, ct);
        await _db.Database.ExecuteSqlRawAsync("SET TRANSACTION READ ONLY", ct);
        var list = await ReadAsync();
        await transaction.CommitAsync(ct);
        return list;
      }
      catch (VmsMap.Domain.Context.RpcValidationException ex)
      {
        throw new RpcException(new Status(StatusCode.InvalidArgument, ex.Message));
      }
    }

    public override async Task<MapProto.NodeCapabilities> GetCapabilities(
      MapProto.GetCapabilitiesRequest request, ServerCallContext context)
    {
      if (string.IsNullOrWhiteSpace(request.ObjectId))
        throw new RpcException(new Status(StatusCode.InvalidArgument, "object_id is required"));

      var capabilities = await _capabilities.GetAsync(
        request.ObjectId, ToCaller(request.Caller), context.CancellationToken);
      if (capabilities is null)
        throw new RpcException(new Status(StatusCode.NotFound, "no such node"));

      return new MapProto.NodeCapabilities
      {
        CanLocate = capabilities.CanLocate,
        Armable = capabilities.Armable,
        CanViewLive = capabilities.CanViewLive,
        CanControl = capabilities.CanControl,
      };
    }

    public override async Task<MapProto.VisualStates> GetVisualStates(
      MapProto.GetStatesRequest request, ServerCallContext context)
    {
      var ct = context.CancellationToken;
      var ids = await VisibleAsync(request.Ids, request.Caller, ct);

      var states = await StatesForAsync(ids, ct);
      var alarms = await AlarmsForAsync(ids, ct);

      var names = states.Values
        .SelectMany(s => s.states ?? [])
        .Distinct(StringComparer.Ordinal)
        .ToList();
      var descriptions = await _stateService.GetStateDescrAsync(names);

      return new MapProto.VisualStates
      {
        AlarmedObjects = { alarms },
        States = { ids.Where(states.ContainsKey).Select(id => ToProto(states[id])) },
        StatesDescr = { descriptions.Select(ToProto) },
      };
    }

    public override async Task<MapProto.GetNodeArmingResponse> GetNodeArming(
      MapProto.GetNodeArmingRequest request, ServerCallContext context)
    {
      var view = await _nodeArming.GetAsync(request.ObjectId, context.CancellationToken);
      return view is null
        ? new MapProto.GetNodeArmingResponse { Found = false }
        : ToArming(view);
    }

    public override async Task<MapProto.GetDevicePartArmingResponse> GetDevicePartArming(
      MapProto.GetDevicePartArmingRequest request, ServerCallContext context)
    {
      var ct = context.CancellationToken;

      // Addressed by source rather than by camera: the registry takes a fire panel or another
      // device hub as readily as a camera, and the contract must not have to change for one.
      if (string.IsNullOrWhiteSpace(request.SourceKind)
        || string.IsNullOrWhiteSpace(request.SourceId)
        || string.IsNullOrWhiteSpace(request.PartKind)
        || string.IsNullOrWhiteSpace(request.PartToken))
        throw new RpcException(new Status(StatusCode.InvalidArgument,
          "source_kind, source_id, part_kind and part_token are all required"));

      var node = await _db.DeviceNodes.AsNoTracking()
        .Where(n => n.source_kind == request.SourceKind
                 && n.source_id == request.SourceId
                 && n.part_kind == request.PartKind
                 && n.part_token == request.PartToken)
        .Select(n => n.object_id)
        .FirstOrDefaultAsync(ct);

      if (node == Guid.Empty)
        return new MapProto.GetDevicePartArmingResponse { Found = false };

      var arming = await _armingResolver.ResolveAsync(
        Utils.ConvertGuidToObjectId(node), ct);
      if (arming is null)
        return new MapProto.GetDevicePartArmingResponse { Found = false };

      return new MapProto.GetDevicePartArmingResponse
      {
        Found = true,
        Arming = new MapProto.NodeArming
        {
          ObjectId = arming.ObjectId,
          Armed = arming.Armed,
          Source = arming.Source,
          SourceObjectId = arming.SourceObjectId,
          Bypassed = arming.Bypassed,
          BypassUntil = ToTimestamp(arming.BypassUntil),
        },
      };
    }

    public override async Task<MapProto.AlarmStateList> GetAlarmedStates(
      MapProto.GetStatesRequest request, ServerCallContext context)
    {
      var ct = context.CancellationToken;

      // No ids means the whole map: the operator's alarm list is not a set of ids the browser
      // already knows, and an alarm that started before the page opened is the one that matters.
      if (request.Ids.Count == 0)
      {
        // Pictures are left out: a camera's alarm row is mirrored onto its reference replica so
        // the room above it counts the alarm, and answering with both rows would list the same
        // camera twice. A picture read by its own id still answers through its owner.
        var alarmed = await (
            from state in _db.AlarmStates.AsNoTracking()
            join node in _db.Markers.AsNoTracking() on state.id equals node.id
            where (state.alarm || state.children_alarms > 0) && node.owner_id == null
            select state)
          .ToListAsync(ct);
        var all = alarmed
          .Select(s => Utils.ConvertGuidToObjectId(s.id))
          .ToList();
        var visibleAll = await _rightsService.VisibleAsync(all, ToCaller(request.Caller), ct);

        return new MapProto.AlarmStateList
        {
          States =
          {
            alarmed
              .Where(s => visibleAll.Contains(Utils.ConvertGuidToObjectId(s.id)))
              .Select(s => new MapProto.AlarmState
              {
                Id = Utils.ConvertGuidToObjectId(s.id),
                Alarm = s.alarm,
                ChildrenAlarms = s.children_alarms,
                Version = s.Version,
              })
          }
        };
      }

      var ids = await VisibleAsync(request.Ids, request.Caller, ct);
      return new MapProto.AlarmStateList { States = { await AlarmsForAsync(ids, ct) } };
    }

    public override async Task<MapProto.StateDescriptionList> GetStateDescriptions(
      MapProto.GetStateDescriptionsRequest request, ServerCallContext context)
    {
      var descriptions = await _stateService.GetStateDescrAsync(request.States.ToList());
      return new MapProto.StateDescriptionList { Descriptions = { descriptions.Select(ToProto) } };
    }

    // ── Events ────────────────────────────────────────────────────────────────────────────────

    // The alarm raise's own read of the journal, and the one the event router uses: a
    // map-event-created message carries an id and nothing else. No caller and no rights — see
    // EventsService.GetByIdAsync.
    public override async Task<MapProto.Event> GetEvent(
      MapProto.GetEventRequest request, ServerCallContext context)
    {
      if (!Guid.TryParse(request.Id, out var id))
        throw new RpcException(new Status(StatusCode.InvalidArgument, "id must be a UUID"));

      var evt = await _eventsService.GetByIdAsync(id);
      if (evt is null)
        throw new RpcException(new Status(StatusCode.NotFound, "no such event"));

      return ToProto(evt);
    }

    public override async Task<MapProto.EventList> GetEventsByFilter(
      MapProto.GetEventsByFilterRequest request, ServerCallContext context)
    {
      var ct = context.CancellationToken;

      var search = string.IsNullOrWhiteSpace(request.Search) ? null : request.Search.Trim();
      if (search is not null
        && search.EnumerateRunes().Count() < SearchEventFilterDTO.MinSearchLength)
      {
        throw new RpcException(new Status(
          StatusCode.InvalidArgument,
          $"search must be at least {SearchEventFilterDTO.MinSearchLength} characters"));
      }

      var filter = new SearchEventFilterDTO
      {
        time_start = request.TimeStart?.ToDateTime(),
        time_end = request.TimeEnd?.ToDateTime(),
        objects = request.Objects.ToList(),
        images_only = request.ImagesOnly,
        param0 = string.IsNullOrEmpty(request.Param0) ? null : request.Param0,
        param1 = string.IsNullOrEmpty(request.Param1) ? null : request.Param1,
        event_names = request.EventNames.ToList(),
        search = search,
        start_id = string.IsNullOrEmpty(request.StartId) ? null : request.StartId,
        count = request.Count,
        sort = string.IsNullOrEmpty(request.SortKey)
          ? null
          : [new SortDTO { key = request.SortKey, order = request.SortOrder }],
      };

      var caller = ToCaller(request.Caller);

      async Task<MapProto.EventList> ReadAsync()
      {
        // The first query of GetVisibleNodesAsync is GetModeAsync, and on a relational provider
        // it is what fixes the repeatable-read snapshot's point. Nothing may read before it.
        var scope = await _rightsService.GetVisibleNodesAsync(caller, ct);
        var page = await _eventsService.GetEventsPageAsync(filter, scope, ct);
        return new MapProto.EventList
        {
          HasMore = page.HasMore,
          Events = { page.Events.Select(ToProto) },
        };
      }

      if (!_db.Database.IsRelational())
        return await ReadAsync();

      // The scope and the page must come from one snapshot: a node created after the scope was
      // computed is absent from both, so Exclude/All cannot let its event through. Read-only is
      // extra safety, not the source of the snapshot.
      await using var transaction = await _db.Database.BeginTransactionAsync(
        IsolationLevel.RepeatableRead, ct);
      await _db.Database.ExecuteSqlRawAsync("SET TRANSACTION READ ONLY", ct);
      var answer = await ReadAsync();
      await transaction.CommitAsync(ct);
      return answer;
    }

    public override async Task<MapProto.GetDeviceHistoryResponse> GetDeviceHistory(
      MapProto.GetDeviceHistoryRequest request, ServerCallContext context)
    {
      var ct = context.CancellationToken;
      if (!Guid.TryParse(request.SourceId, out _))
        throw new RpcException(new Status(StatusCode.InvalidArgument, "source_id must be a UUID"));

      const int defaultLimit = 200;
      const int maxLimit = 1000;
      var eventLimit = request.EventLimit <= 0
        ? defaultLimit
        : Math.Min(request.EventLimit, maxLimit);
      var alarmLimit = request.AlarmLimit <= 0
        ? defaultLimit
        : Math.Min(request.AlarmLimit, maxLimit);

      var objectIds = await new DeviceHistoryGate(_db)
        .HistoryObjectIdsAsync(request.SourceKind, request.SourceId, ct);
      if (objectIds.Count == 0)
        return new MapProto.GetDeviceHistoryResponse();

      var eventRows = await _db.Events.AsNoTracking()
        .Include(e => e.extra_props)
        .Where(e => objectIds.Contains(e.object_id))
        .OrderByDescending(e => e.timestamp)
        .ThenByDescending(e => e.id)
        .Take(eventLimit + 1)
        .ToListAsync(ct);

      var alarmRows = await _db.Alarms.AsNoTracking()
        .Where(a => objectIds.Contains(a.object_id) && a.status == AlarmStatus.Closed)
        .OrderByDescending(a => a.closed_at)
        .ThenByDescending(a => a.id)
        .Take(alarmLimit + 1)
        .ToListAsync(ct);

      var response = new MapProto.GetDeviceHistoryResponse
      {
        EventsHasMore = eventRows.Count > eventLimit,
        AlarmsHasMore = alarmRows.Count > alarmLimit,
      };
      response.Events.AddRange(eventRows.Take(eventLimit)
        .Select(row => ToProto(EventsService.ConvertDB2DTO(row))));

      var noMetadata = new Dictionary<Guid, (string Name, string? CameraId, bool DeviceAbsent,
        string SourceKind, string? DeviceId)>();
      var noZones = new Dictionary<string, string>();
      foreach (var alarm in alarmRows.Take(alarmLimit))
      {
        response.ClosedAlarms.Add(await ToAlarmAsync(
          alarm, CallerContext.Anonymous, ct,
          mayAcknowledge: false, metadata: noMetadata, armingZones: noZones));
      }

      return response;
    }

    // ── Tracks, values and diagrams ──────────────────────────────────────────────────────────

    public override async Task<MapProto.TrackPointList> GetTracksByFilter(
      MapProto.GetTracksByFilterRequest request, ServerCallContext context)
    {
      var ct = context.CancellationToken;

      var filter = new SearchFilterDTO
      {
        time_start = request.TimeStart?.ToDateTime(),
        time_end = request.TimeEnd?.ToDateTime(),
        start_id = string.IsNullOrEmpty(request.StartId) ? null : request.StartId,
        forward = request.Forward,
        count = request.Count,
        property_filter = request.PropertyFilter.Count == 0
          ? null
          : new ObjPropsSearchDTO
          {
            props = request.PropertyFilter
              .Select(p => new KeyValueDTO { prop_name = p.PropName, str_val = p.StrVal })
              .ToList(),
          },
      };

      var tracks = await _trackService.GetTracksByFilter(filter);
      return await ToProtoTracksAsync(tracks, request.Caller, ct);
    }

    public override async Task<MapProto.TrackPointList> GetTracksByBox(
      MapProto.GetTracksByBoxRequest request, ServerCallContext context)
    {
      var ct = context.CancellationToken;

      var box = new BoxTrackDTO
      {
        time_start = request.TimeStart?.ToDateTime(),
        time_end = request.TimeEnd?.ToDateTime(),
        sort = request.Sort,
      };
      CopyBox(ToBoxDto(request.Box), box);

      var page = await _trackService.GetTracksByBox(box);
      return await ToProtoTracksAsync(page.Tracks, request.Caller, ct, page.Truncated);
    }

    public override async Task<MapProto.ValueList> GetValuesByOwners(
      MapProto.GetValuesByOwnersRequest request, ServerCallContext context)
    {
      var ct = context.CancellationToken;
      var ids = await VisibleAsync(request.Ids, request.Caller, ct);

      var ownersAndViews = await _mapService.GetOwnersAndViewsAsync(ids.ToList());
      var owners = ownersAndViews
        .Where(kv => string.IsNullOrEmpty(kv.Value.owner_id))
        .Select(kv => kv.Key)
        .ToList();

      var values = await _valuesService.GetListByOwnersAsync(owners);
      var result = new MapProto.ValueList();

      foreach (var id in ids)
      {
        if (!ownersAndViews.TryGetValue(id, out var view))
          continue;

        var ownerId = string.IsNullOrEmpty(view.owner_id) ? id : view.owner_id;
        var matching = values.Values.Where(v => v.owner_id == ownerId).ToList();

        if (string.IsNullOrEmpty(view.owner_id))
        {
          result.Values.AddRange(matching.Select(ToProto));
        }
        else
        {
          // A replica shows its owner's values under its own id.
          result.Values.AddRange(matching.Select(v => ToProto(v with { id = null, owner_id = id })));
        }
      }

      return result;
    }

    public override async Task<MapProto.DiagramContent> GetDiagramContent(
      MapProto.GetDiagramContentRequest request, ServerCallContext context)
    {
      var ct = context.CancellationToken;
      var id = request.DiagramId ?? string.Empty;
      var content = new MapProto.DiagramContent
      {
        DiagramId = id,
        Depth = request.Depth,
      };

      if (string.IsNullOrWhiteSpace(id) ||
          !await _rightsService.IsAllowedAsync(id, RightActions.View, ToCaller(request.Caller), ct))
      {
        return content;
      }

      var marker = await _mapService.GetAsync(id);
      if (marker is null)
        return content;

      // A representation opens on the content of the diagram it represents: its children are the
      // owner's children, wherever this node stands itself. Its own chain stays the breadcrumbs' —
      // the reader leaves this place, not the diagram's own.
      var root = (await DiagramRepresentations.ResolveAsync(_db, [id], ct))[id];

      var markers = new Dictionary<string, BaseMarkerDTO>(StringComparer.Ordinal) { [id] = marker };
      if (!string.IsNullOrEmpty(marker.parent_id))
        markers[marker.parent_id] = (await _mapService.GetAsync(marker.parent_id))!;

      if (request.Depth > 0)
      {
        var contentParents = new List<string> { root.OwnerId ?? id };

        for (var level = 0; level < request.Depth; level++)
        {
          var children = level == 0
            ? await _mapService.GetByParentIdAsync(contentParents[0], null, null, 1000)
            : await _mapService.GetByParentIdsAsync(contentParents, null, null, 1000);

          if (children.Count == 0)
            break;

          foreach (var (childId, child) in children)
            markers[childId] = child;

          if (level + 1 >= request.Depth)
            break;

          // A representation among them is descended into through the diagram it represents, not
          // through its own id: it has no children of its own.
          var resolved = await DiagramRepresentations.ResolveAsync(_db, children.Keys.ToList(), ct);
          contentParents = children.Keys
            .Select(childId => resolved[childId].OwnerId ?? childId)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        }
      }

      var visible = await _rightsService.VisibleAsync(
        markers.Keys, ToCaller(request.Caller), ct);
      markers = markers
        .Where(kv => visible.Contains(kv.Key))
        .ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal);

      // Every row a node reports, with a replica's row resolved to the diagram it represents; a
      // node with no row of its own — a picture of a camera, say — reports none.
      var diagrams = (await DiagramRepresentations.ResolveAsync(_db, markers.Keys.ToList(), ct))
        .Where(kv => kv.Value.Row is not null)
        .ToDictionary(kv => kv.Key, kv => kv.Value.Row!, StringComparer.Ordinal);
      var typeIds = diagrams.Values
        .Select(d => d.dgr_type)
        .Where(t => !string.IsNullOrEmpty(t))
        .Distinct(StringComparer.Ordinal)
        .ToList()!;
      var types = await _diagramTypeService.GetListByTypeIdsAsync(typeIds);

      var parents = await _mapService.GetByChildIdAsync(id);
      parents.Reverse();

      // The parents are the chain the browser draws as breadcrumbs; some of them are not among
      // the collected markers, so they are added to the kind and visual lookups explicitly.
      var allIds = markers.Keys
        .Concat(parents.Select(p => p.id).Where(p => !string.IsNullOrEmpty(p))!)
        .Distinct(StringComparer.Ordinal)
        .ToList();
      var kinds = await NodeKindLookup.ResolveAsync(_db, allIds, ct);
      var presence = await PresenceLookup.ResolveAsync(_db, allIds, ct);
      var visuals = await _visualService.GetListByIdsAsync(allIds);

      content.Children.AddRange(markers.Values
        .Where(m => m.id != id)
        .Select(m => ToMarker(
          m, false, null,
          kinds.GetValueOrDefault(m.id ?? string.Empty, NodeKind.Object),
          PresentOf(presence, m.id ?? string.Empty))));
      content.Content.AddRange(diagrams.Values.Select(ToProto));
      content.DgrTypes.AddRange(types.Values.Select(ToProto));
      content.Parents.AddRange(parents.Select(p => ToMarker(
        p, false, null, kinds.GetValueOrDefault(p.id ?? string.Empty, NodeKind.Object),
        PresentOf(presence, p.id ?? string.Empty))));
      content.Visuals.AddRange(visuals.Values.Select(ToProto));

      return content;
    }

    public override async Task<MapProto.DiagramList> GetDiagramsByIds(
      MapProto.GetByIdsRequest request, ServerCallContext context)
    {
      var ct = context.CancellationToken;
      var ids = await VisibleAsync(request.Ids, request.Caller, ct);
      var diagrams = await DiagramRepresentations.ResolveAsync(_db, ids.ToList(), ct);

      return new MapProto.DiagramList
      {
        Diagrams =
        {
          ids
            .Select(id => diagrams[id].Row)
            .Where(row => row is not null)
            .Select(row => ToProto(row!))
        }
      };
    }

    public override async Task<MapProto.DiagramTypeList> GetDiagramTypes(
      MapProto.GetDiagramTypesRequest request, ServerCallContext context)
    {
      Dictionary<string, DiagramTypeDTO> types;

      if (request.Ids.Count > 0)
      {
        types = await _diagramTypeService.GetListByTypeIdsAsync(request.Ids.ToList());
      }
      else if (request.Names.Count > 0)
      {
        types = await _diagramTypeService.GetListByTypeNamesAsync(request.Names.ToList());
      }
      else
      {
        types = await _diagramTypeService.GetDiagramTypesByFilter(new GetDiagramTypesByFilterDTO(
          string.IsNullOrEmpty(request.Filter) ? null : request.Filter,
          string.IsNullOrEmpty(request.StartId) ? null : request.StartId,
          request.Forward,
          request.Count > 0 ? request.Count : 1000));
      }

      return new MapProto.DiagramTypeList { DiagramTypes = { types.Values.Select(ToProto) } };
    }

    /// <summary>
    /// Where a type is in use: the same two columns the delete refusal reads, so the editor can
    /// show the administrator what stands in the way instead of only telling them something does.
    /// </summary>
    public override async Task<MapProto.DiagramTypeUsage> GetDiagramTypeUsage(
      MapProto.GetDiagramTypeUsageRequest request, ServerCallContext context)
    {
      var usage = new MapProto.DiagramTypeUsage();
      if (Utils.ConvertObjectIdToGuid(request.TypeId) is not { } typeId)
        return usage;

      var rows = await DiagramTypeUsage.ResolveAsync(_db, typeId, context.CancellationToken);
      foreach (var row in rows)
      {
        (row.IsDevice ? usage.DeviceDiagrams : usage.Diagrams).Add(
          new MapProto.DiagramTypeUsageEntry
          {
            DiagramId = row.DiagramId,
            Name = row.Name,
            CanvasId = row.CanvasId,
            CanvasName = row.CanvasName,
            IsRepresentation = row.IsRepresentation,
            SourceKind = row.SourceKind,
            SourceId = row.SourceId,
          });
      }

      return usage;
    }

    // ── Levels ────────────────────────────────────────────────────────────────────────────────

    public override async Task<MapProto.LevelList> GetLevels(
      Empty request, ServerCallContext context)
    {
      var levels = await _levelService.GetAllZooms();
      return new MapProto.LevelList { Levels = { levels.Values.Select(ToProto) } };
    }

    public override async Task<MapProto.GetLevelResponse> GetLevel(
      MapProto.GetLevelRequest request, ServerCallContext context)
    {
      var level = await _levelService.GetByZoomLevel(request.ZoomLevel ?? string.Empty);
      return level is null
        ? new MapProto.GetLevelResponse { Found = false }
        : new MapProto.GetLevelResponse { Found = true, Level = ToProto(level) };
    }

    public override async Task<MapProto.LevelList> UpdateLevels(
      MapProto.LevelList request, ServerCallContext context)
    {
      var dtos = request.Levels
        .Select(level => new LevelDTO
        {
          id = level.Id,
          zoom_level = level.ZoomLevel,
          zoom_min = level.ZoomMin,
          zoom_max = level.ZoomMax,
        })
        .ToList();

      var updated = await _levelService.UpdateAsync(dtos);
      return new MapProto.LevelList { Levels = { updated.Select(ToProto) } };
    }

    public override async Task<MapProto.OperationStatus> DeleteLevels(
      MapProto.ObjectIds request, ServerCallContext context)
    {
      await _levelService.RemoveAsync(request.Ids.ToList());
      return Ok();
    }

    // ── Shared helpers ───────────────────────────────────────────────────────────────────────

    private async Task<HashSet<string>> VisibleAsync(
      IEnumerable<string> ids, MapProto.Caller? caller, CancellationToken ct)
    {
      var requested = ids
        .Where(id => !string.IsNullOrWhiteSpace(id))
        .Distinct(StringComparer.Ordinal)
        .ToList();

      return await _rightsService.VisibleAsync(requested, ToCaller(caller), ct);
    }

    // The reverse index from a node to the camera it is: the device row in device_node, or the
    // placement row of a picture. Reads name a camera at all only because of these.
    internal Task<Dictionary<string, string>> CameraIdsAsync(
      IEnumerable<string> ids, CancellationToken ct) =>
      CameraIdLookup.ResolveAsync(_db, ids, ct);

    private async Task<MapProto.Figures> FiguresAsync(
      IReadOnlyCollection<string> ids, CancellationToken ct)
    {
      var geo = await _geoService.GetGeoObjectsAsync(ids.ToList());
      var figures = await _mapService.GetFigures(geo);
      return await ToProtoFiguresAsync(figures, ids, ct);
    }

    private async Task<MapProto.Figures> ToProtoFiguresAsync(
      FiguresDTO figures, IEnumerable<string> ids, CancellationToken ct)
    {
      var requested = ids
        .Where(id => !string.IsNullOrWhiteSpace(id))
        .Distinct(StringComparer.Ordinal)
        .ToList();

      var markers = await _mapService.GetAsync(requested);
      var top = await _mapService.GetTopChildren(requested);
      var cameras = await CameraIdsAsync(requested, ct);
      var kinds = await NodeKindLookup.ResolveAsync(_db, requested, ct);
      var presence = await PresenceLookup.ResolveAsync(_db, requested, ct);
      var devices = await DeviceIdsAsync(requested, ct);
      var visuals = await _visualService.GetListByIdsAsync(requested);

      var result = new MapProto.Figures { AddTracks = figures.add_tracks };
      foreach (var figure in figures.figs)
      {
        var id = figure.id ?? string.Empty;
        markers.TryGetValue(id, out var marker);
        var proto = new MapProto.Figure
        {
          Id = id,
          ParentId = figure.parent_id ?? string.Empty,
          Name = figure.name ?? string.Empty,
          Geometry = GeometryProtoConvert.ToProto(figure.geometry),
          Radius = figure.radius ?? 0,
          ZoomLevel = figure.zoom_level ?? string.Empty,
          ExtraProps = { (figure.extra_props ?? []).Select(ToProto) },
          OwnerId = figure.owner_id ?? marker?.owner_id ?? string.Empty,
          HasChildren = top.ContainsKey(id),
          CameraId = cameras.GetValueOrDefault(id) ?? string.Empty,
          Version = marker?.Version ?? figure.Version,
          NodeKind = NodeKindLookup.Name(kinds.GetValueOrDefault(id, NodeKind.Object)),
          SourceKind = devices.GetValueOrDefault(id).SourceKind ?? string.Empty,
          DeviceId = devices.GetValueOrDefault(id).DeviceId ?? string.Empty,
          Visual = visuals.TryGetValue(id, out var visual) ? ToProto(visual) : null,
        };

        if (PresentOf(presence, id) is { } present)
          proto.Present = present;

        result.Figs.Add(proto);
      }

      return result;
    }

    // A replica answers with its owner's state and alarms; the rule itself is OwnerView's, which
    // the watch stream uses too.
    private Task<Dictionary<string, ObjectStateDTO>> StatesForAsync(
      IReadOnlyCollection<string> ids, CancellationToken ct) =>
      OwnerView.StatesAsync(_mapService, _stateService, ids);

    private async Task<List<MapProto.AlarmState>> AlarmsForAsync(
      IReadOnlyCollection<string> ids, CancellationToken ct)
    {
      var alarms = await OwnerView.AlarmsAsync(_mapService, _stateService, ids);
      return ids
        .Where(alarms.ContainsKey)
        .Select(id => ToProto(alarms[id]))
        .ToList();
    }

    private async Task<MapProto.TrackPointList> ToProtoTracksAsync(
      List<TrackPointDTO> tracks, MapProto.Caller? caller, CancellationToken ct,
      bool truncated = false)
    {
      var ids = tracks
        .Select(t => t.figure?.id)
        .Where(id => !string.IsNullOrEmpty(id))
        .Distinct(StringComparer.Ordinal)
        .ToList()!;
      var visible = await _rightsService.VisibleAsync(ids, ToCaller(caller), ct);

      return new MapProto.TrackPointList
      {
        Truncated = truncated,
        Tracks =
        {
          tracks
            .Where(t => t.figure?.id is not null && visible.Contains(t.figure.id))
            .Select(ToProto)
        }
      };
    }

    /// <summary>
    /// The device family of each requested node or replica: itself when it is a device row, its
    /// owner's when it is a replica. A BACnet panel and its zones both answer with the panel's
    /// source id, so the inspector can group a zone's alarms under the panel.
    /// </summary>
    private async Task<Dictionary<string, (string SourceKind, string DeviceId)>> DeviceIdsAsync(
      IReadOnlyCollection<string> ids, CancellationToken ct)
    {
      var result = new Dictionary<string, (string SourceKind, string DeviceId)>(StringComparer.Ordinal);
      var requested = ids
        .Select(Utils.ConvertObjectIdToGuid)
        .Where(guid => guid.HasValue)
        .Select(guid => guid!.Value)
        .Distinct()
        .ToList();
      if (requested.Count == 0)
        return result;

      foreach (var row in await _db.DeviceNodes.AsNoTracking()
        .Where(n => requested.Contains(n.object_id))
        .Select(n => new { n.object_id, n.source_kind, n.source_id })
        .ToListAsync(ct))
      {
        result[Utils.ConvertGuidToObjectId(row.object_id)] = (row.source_kind, row.source_id);
      }

      var owners = await _db.Markers.AsNoTracking()
        .Where(m => requested.Contains(m.id) && m.owner_id != null)
        .Select(m => new { m.id, m.owner_id })
        .ToListAsync(ct);
      var ownerIds = owners.Select(o => o.owner_id!.Value).Distinct().ToList();
      if (ownerIds.Count == 0)
        return result;

      var ownerDevices = await _db.DeviceNodes.AsNoTracking()
        .Where(n => ownerIds.Contains(n.object_id))
        .Select(n => new { n.object_id, n.source_kind, n.source_id })
        .ToListAsync(ct);
      var byOwner = ownerDevices.ToDictionary(
        d => d.object_id, d => (SourceKind: d.source_kind, DeviceId: d.source_id));
      foreach (var owner in owners)
      {
        if (byOwner.TryGetValue(owner.owner_id!.Value, out var device))
          result.TryAdd(Utils.ConvertGuidToObjectId(owner.id), device);
      }

      return result;
    }

    private static MapProto.Marker ToMarker(
      BaseMarkerDTO marker, bool hasChildren, string? cameraId, NodeKind kind,
      bool? present = null, string? sourceKind = null, string? deviceId = null)
    {
      var proto = new MapProto.Marker
      {
        Id = marker.id ?? string.Empty,
        ParentId = marker.parent_id ?? string.Empty,
        OwnerId = marker.owner_id ?? string.Empty,
        Name = marker.name ?? string.Empty,
        HasChildren = hasChildren,
        CameraId = cameraId ?? string.Empty,
        Version = marker.Version,
        NodeKind = NodeKindLookup.Name(kind),
        SourceKind = sourceKind ?? string.Empty,
        DeviceId = deviceId ?? string.Empty,
      };

      // A part carries its presence; every other node leaves the field unset, so the browser can
      // tell "not a device part" from "a part that is absent".
      if (present is { } value)
        proto.Present = value;

      return proto;
    }

    private static bool? PresentOf(Dictionary<string, bool> presence, string id) =>
      presence.TryGetValue(id, out var present) ? present : null;

    private static MapProto.ExtraProperty ToProto(ObjExtraPropertyDTO prop) => new()
    {
      PropName = prop.prop_name ?? string.Empty,
      StrVal = prop.str_val ?? string.Empty,
      VisualType = prop.visual_type ?? string.Empty,
    };

    private static MapProto.Visual ToProto(VisualDTO visual)
    {
      var proto = new MapProto.Visual
      {
        ObjectId = visual.object_id ?? string.Empty,
        Color = visual.color ?? string.Empty,
        Image = visual.image is null ? ByteString.Empty : ByteString.CopyFrom(visual.image),
        ImageWidth = visual.image_width ?? 0,
        ImageHeight = visual.image_height ?? 0,
        Text = visual.text ?? string.Empty,
      };

      // An absent rotation means "upright"; writing it marks the optional field as present.
      if (visual.rotation_deg is { } rotation)
        proto.RotationDeg = rotation;

      return proto;
    }

    private static MapProto.ObjectState ToProto(ObjectStateDTO state) => new()
    {
      Id = state.id ?? string.Empty,
      States = { state.states ?? [] },
      Timestamp = state.timestamp is null ? null : Timestamp.FromDateTime(
        DateTime.SpecifyKind(state.timestamp.Value, DateTimeKind.Utc)),
      Version = state.Version,
    };

    private static MapProto.AlarmState ToProto(AlarmState state) => new()
    {
      Id = state.id ?? string.Empty,
      Alarm = state.alarm ?? false,
      ChildrenAlarms = state.children_alarms,
      Version = state.Version,
    };

    private static MapProto.StateDescription ToProto(ObjectStateDescriptionDTO description) => new()
    {
      Id = description.id ?? string.Empty,
      State = description.state ?? string.Empty,
      StateDescr = description.state_descr ?? string.Empty,
      StateColor = description.state_color ?? string.Empty,
      Alarm = description.alarm ?? false,
    };

    private static MapProto.Event ToProto(EventDTO evt) => new()
    {
      Timestamp = Timestamp.FromDateTime(
        DateTime.SpecifyKind(evt.timestamp == default ? DateTime.UtcNow : evt.timestamp, DateTimeKind.Utc)),
      Id = evt.id ?? string.Empty,
      ObjectId = evt.object_id ?? string.Empty,
      EventName = evt.event_name ?? string.Empty,
      EventPriority = evt.event_priority,
      Param0 = evt.param0 ?? string.Empty,
      Param1 = evt.param1 ?? string.Empty,
      ExtraProps = { (evt.extra_props ?? []).Select(ToProto) },
    };

    private static MapProto.TrackPoint ToProto(TrackPointDTO track) => new()
    {
      Id = track.id ?? string.Empty,
      Figure = track.figure is null
        ? null
        : new MapProto.GeoObject
        {
          Id = track.figure.id ?? string.Empty,
          Location = GeometryProtoConvert.ToProto(track.figure.location),
          Radius = track.figure.radius ?? 0,
          ZoomLevel = track.figure.zoom_level ?? string.Empty,
        },
      Timestamp = track.timestamp is null ? null : Timestamp.FromDateTime(
        DateTime.SpecifyKind(track.timestamp.Value, DateTimeKind.Utc)),
      ExtraProps = { (track.extra_props ?? []).Select(ToProto) },
    };

    private static MapProto.Value ToProto(ValueDTO value)
    {
      var proto = new MapProto.Value
      {
        Id = value.id ?? string.Empty,
        OwnerId = value.owner_id ?? string.Empty,
        Name = value.name ?? string.Empty,
        Version = value.Version,
      };

      proto.Value_ = value.value switch
      {
        double d => new MapProto.ValueType { DoubleValue = d },
        int i => new MapProto.ValueType { IntValue = i },
        string s => new MapProto.ValueType { StringValue = s },
        _ => null,
      };

      return proto;
    }

    private static MapProto.Level ToProto(LevelDTO level) => new()
    {
      Id = level.id ?? string.Empty,
      ZoomLevel = level.zoom_level ?? string.Empty,
      ZoomMin = level.zoom_min,
      ZoomMax = level.zoom_max,
    };

    private static BoxDTO ToBoxDto(MapProto.Box? box)
    {
      var result = new BoxDTO();
      if (box?.Wn is not null && box.Es is not null)
      {
        // BoxDTO is in the geometry's (X, Y) order, which is (lon, lat): NTS stores a point as
        // Coordinate(lon, lat), and GeoService builds the rectangle straight from these two.
        result.wn = [box.Wn.Lon, box.Wn.Lat];
        result.es = [box.Es.Lon, box.Es.Lat];
      }

      result.zoom = box is { HasZoom: true } ? box.Zoom : null;
      result.ids = box?.Ids.ToList();
      result.count = box is { HasCount: true } ? box.Count : null;
      result.not_in_zone = box?.NotInZone ?? false;
      result.canvas_id = string.IsNullOrEmpty(box?.CanvasId) ? null : box.CanvasId;
      result.zone = (box?.Zone ?? [])
        .Select(GeometryProtoConvert.FromProto)
        .Where(geometry => geometry is not null)
        .ToList()!;

      return result;
    }

    private static void CopyBox(BoxDTO source, BoxDTO target)
    {
      target.wn = source.wn;
      target.es = source.es;
      target.zoom = source.zoom;
      target.ids = source.ids;
      target.count = source.count;
      target.zone = source.zone;
      target.not_in_zone = source.not_in_zone;
      target.canvas_id = source.canvas_id;
    }
  }
}
