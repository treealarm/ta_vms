using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Grpc.Core;
using Microsoft.EntityFrameworkCore;
using VmsMap.Db;
using VmsMap.Domain;
using MapProto = Vms.Map;

namespace VmsMap.Grpc
{
  // Device registry keys to their canonical tree nodes. A device card names the device by kind and
  // id, while the map node id is a one-way hash of the same key; this is the read that joins the
  // two, and it is filtered by the caller's rights like every other multi-node read.
  public partial class MapServiceImpl
  {
    private const int MaxDeviceNodeKeys = 500;

    public override async Task<MapProto.GetDeviceNodesResponse> GetDeviceNodes(
      MapProto.GetDeviceNodesRequest request, ServerCallContext context)
    {
      var ct = context.CancellationToken;

      var requested = request.Keys
        .Select(key => new
        {
          Kind = key.Kind?.Trim() ?? string.Empty,
          DeviceId = key.DeviceId?.Trim() ?? string.Empty,
        })
        .Where(key => key.Kind.Length > 0 && key.DeviceId.Length > 0)
        .Select(key => new
        {
          key.Kind,
          key.DeviceId,
          // The stored source_id is the canonical GUID form; a differently spelled request must
          // still find the same node.
          CanonicalId = Guid.TryParse(key.DeviceId, out var guid)
            ? guid.ToString()
            : key.DeviceId,
          Parsed = Guid.TryParse(key.DeviceId, out _),
        })
        .GroupBy(key => (key.Kind, key.CanonicalId))
        .Select(group => group.First())
        .ToList();

      if (requested.Count > MaxDeviceNodeKeys)
      {
        throw new RpcException(new Status(
          StatusCode.InvalidArgument,
          $"at most {MaxDeviceNodeKeys} device keys per call"));
      }

      var response = new MapProto.GetDeviceNodesResponse();
      var ids = requested
        .Where(key => key.Parsed)
        .Select(key => key.CanonicalId)
        .Distinct()
        .ToList();
      if (ids.Count == 0)
      {
        foreach (var key in requested)
          response.Nodes.Add(NotFound(key.Kind, key.DeviceId));
        return response;
      }

      var kinds = requested.Select(key => key.Kind).Distinct().ToList();
      var rows = await _db.DeviceNodes.AsNoTracking()
        .Where(node => node.part_kind == DeviceObjectId.DevicePart
                       && kinds.Contains(node.source_kind)
                       && ids.Contains(node.source_id))
        .Select(node => new { node.object_id, node.source_kind, node.source_id })
        .ToListAsync(ct);

      var byKey = rows.ToDictionary(
        row => (row.source_kind, row.source_id),
        row => Utils.ConvertGuidToObjectId(row.object_id));

      var nodeIds = byKey.Values.Distinct(StringComparer.Ordinal).ToList();
      HashSet<string> visible = nodeIds.Count == 0
        ? new HashSet<string>(StringComparer.Ordinal)
        : await _rightsService.VisibleAsync(nodeIds, ToCaller(request.Caller), ct);

      foreach (var key in requested)
      {
        if (byKey.TryGetValue((key.Kind, key.CanonicalId), out var nodeId)
            && visible.Contains(nodeId))
        {
          response.Nodes.Add(new MapProto.DeviceNodeRef
          {
            Kind = key.Kind,
            DeviceId = key.DeviceId,
            NodeId = nodeId,
            Found = true,
          });
        }
        else
        {
          response.Nodes.Add(NotFound(key.Kind, key.DeviceId));
        }
      }

      return response;
    }

    private static MapProto.DeviceNodeRef NotFound(string kind, string deviceId) => new()
    {
      Kind = kind,
      DeviceId = deviceId,
      Found = false,
    };

    public override async Task<MapProto.ExecuteDeviceCommandResponse> ExecuteDeviceCommand(
      MapProto.ExecuteDeviceCommandRequest request, ServerCallContext context)
    {
      var outcome = await _deviceCommands.ExecuteAsync(
        request.DeviceId,
        request.CommandId,
        request.Params,
        request.RequestId,
        ToCaller(request.Caller),
        context.CancellationToken);

      var response = new MapProto.ExecuteDeviceCommandResponse
      {
        Accepted = outcome.Accepted,
        Error = outcome.Error,
        RequestId = outcome.RequestId,
      };
      if (outcome.Result is not null)
        response.Result = outcome.Result;

      return response;
    }
  }
}
