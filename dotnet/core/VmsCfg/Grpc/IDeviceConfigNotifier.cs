namespace VmsCfg;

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
