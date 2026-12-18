namespace VmsCfg;

// The camera signals VmsCfg already sends for runtime changes and for the consumers outside the
// D1/D2 scope. Kept as an interface so the write path can be tested without a Dapr sidecar and so
// a runtime write cannot accidentally publish the configuration event.
public interface IConfigNotifier
{
  string PubSubName { get; }

  /// <summary>One camera changed on the node resolved from the row just written.</summary>
  void InvalidateFsCache(string cameraId);

  /// <summary>One camera changed on a node the caller already knows.</summary>
  void NotifyCameraChanged(string serverId, string cameraId);

  Task PublishServerConfigChangedAsync(
    string serverId, IReadOnlyList<string> cameraIds, CancellationToken ct);
}

public interface IDeviceConfigNotifier
{
  /// <summary>
  /// The declarative configuration or routing of these devices changed. An empty device list means
  /// the whole kind/integration; an empty kind and integration mean everything.
  /// </summary>
  Task NotifyAsync(
    string kind,
    string integration,
    IReadOnlyList<string> deviceIds,
    IReadOnlyList<string> containerIds,
    CancellationToken ct);

  /// <summary>
  /// Camera configuration changed. Resolves each camera's node, adds the node it left when the
  /// caller knows one, and addresses the event to those containers; an unknown node stays
  /// unscoped so the event is not lost.
  /// </summary>
  Task NotifyCameraConfigAsync(
    IReadOnlyList<string> cameraIds,
    IReadOnlyDictionary<string, string>? oldServerIdsByCamera,
    CancellationToken ct);
}

// Runtime state changes that do not alter declarative configuration: schedule window boundaries
// and alarm override activation/expiry. Every publication returns whether it went out, so a caller
// that owns a transition can retry instead of losing it.
public interface IRuntimeConfigNotifier
{
  Task<bool> NotifyCamerasAsync(IReadOnlyList<string> cameraIds, CancellationToken ct);
}
