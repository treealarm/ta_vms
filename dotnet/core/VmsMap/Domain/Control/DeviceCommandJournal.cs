using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using VmsMap.Db;

namespace VmsMap.Domain.Control
{
  /// <summary>One attempt, as the journal records it.</summary>
  public sealed record DeviceCommandEntry(
    string NodeId,
    string DeviceId,
    string SourceKind,
    string CommandId,
    string Outcome,
    string RequestId,
    string? User,
    string? Error,
    string? ResultJson,
    string? TargetAppId = null,
    string? PlacementNode = null,
    uint TimeoutSeconds = 0);

  public interface IDeviceCommandJournal
  {
    Task WriteAsync(DeviceCommandEntry entry, CancellationToken ct);
  }

  /// <summary>
  /// The attempt journal, written through the one writer that also publishes it. The event sits on
  /// the canonical node and names the device in its properties as well, so it stays identifiable
  /// after the node is removed and the device is restored.
  /// </summary>
  public sealed class EventsDeviceCommandJournal(EventsWriter events) : IDeviceCommandJournal
  {
    public const string EventName = "device_command";

    public Task WriteAsync(DeviceCommandEntry entry, CancellationToken ct)
    {
      var props = new List<ObjExtraPropertyDTO>
      {
        Text("user", entry.User),
        Text("device_id", entry.DeviceId),
        Text("source_kind", entry.SourceKind),
        Text("request_id", entry.RequestId),
      };
      if (!string.IsNullOrEmpty(entry.Error))
        props.Add(Text("error", entry.Error));
      if (!string.IsNullOrEmpty(entry.ResultJson))
        props.Add(Text("result", entry.ResultJson));
      if (!string.IsNullOrEmpty(entry.TargetAppId))
        props.Add(Text("target_app_id", entry.TargetAppId));
      if (!string.IsNullOrEmpty(entry.PlacementNode))
        props.Add(Text("placement_node", entry.PlacementNode));
      if (entry.TimeoutSeconds > 0)
        props.Add(Text("timeout_seconds", entry.TimeoutSeconds.ToString()));

      return events.WriteAsync([
        new EventDTO
        {
          id = Guid.NewGuid().ToString(),
          timestamp = DateTime.UtcNow,
          object_id = entry.NodeId,
          event_name = EventName,
          event_priority = 0,
          param0 = entry.CommandId,
          param1 = entry.Outcome,
          extra_props = props,
        },
      ], ct);
    }

    private static ObjExtraPropertyDTO Text(string name, string? value) => new()
    {
      prop_name = name,
      str_val = value ?? string.Empty,
    };
  }
}
