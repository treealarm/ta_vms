using System.Text.Json.Serialization;
using Dapr.Client;

namespace VmsCfg;

// The signal for declarative device configuration and routing. It is not the runtime event: arming,
// alarm overrides, schedule activation and stream stats keep their own signals. The version key
// lets a replica that missed the message notice, and the periodic resync is the backstop.
//
// The payload is addressing, not state: it names the kind, the integration and the device ids; a
// subscriber re-reads ListDevices/GetDevice. container_ids is addressing too, so a node-scoped
// consumer can drop a foreign event before doing any work. An empty device_ids means the whole
// kind/integration; an empty kind and integration mean everything.
public class DeviceConfigNotifier(
  ScheduleDb scheduleDb,
  DaprClient daprClient,
  VmsCfgBusSettings settings,
  ILogger<DeviceConfigNotifier> logger)
  : IDeviceConfigNotifier
{
  private const string Topic = "device-config-changed";

  // Public so the ONVIF router and the VmsMap resync name the same key.
  public const string VersionKey = "device-config-version";

  public sealed record DeviceConfigChanged(
    [property: JsonPropertyName("kind")] string Kind,
    [property: JsonPropertyName("integration")] string Integration,
    [property: JsonPropertyName("device_ids")] IReadOnlyList<string> DeviceIds,
    [property: JsonPropertyName("container_ids")] IReadOnlyList<string> ContainerIds);

  // The wire shape, separated from the Dapr call so a test can pin the snake_case keys and the
  // addressing convention without a sidecar.
  internal static DeviceConfigChanged Payload(
    string kind,
    string integration,
    IReadOnlyList<string> deviceIds,
    IReadOnlyList<string> containerIds) =>
    new(kind, integration, deviceIds, containerIds);

  // The containers a write addresses: the one the device now lives in, and the one it left. A
  // node-scoped subscriber drops a foreign event before any work, so a camera's old node must be
  // named too — otherwise it keeps its ONVIF subscription until the periodic sweep. An empty
  // container id (a manifest device) addresses nothing.
  internal static IReadOnlyList<string> Containers(
    string? previousContainerId, string containerId)
  {
    if (string.IsNullOrEmpty(containerId))
      return [];

    return string.IsNullOrEmpty(previousContainerId)
           || string.Equals(previousContainerId, containerId, StringComparison.Ordinal)
      ? [containerId]
      : [previousContainerId, containerId];
  }

  // One event per distinct container set. A single camera write is one event naming its node; a
  // move names both ends; a batch of cameras sharing a node is one event for all of them. A camera
  // whose node is unknown (deleted with no old server, or an unreadable lookup) falls into the
  // unscoped event, so a missing address never turns into a lost signal.
  internal static IReadOnlyList<(IReadOnlyList<string> DeviceIds, IReadOnlyList<string> ContainerIds)>
    CameraConfigEvents(
      IReadOnlyList<string> cameraIds,
      IReadOnlyDictionary<string, string> currentServers,
      IReadOnlyDictionary<string, string>? oldServers)
  {
    var groups = new Dictionary<string, (List<string> Containers, List<string> Cameras)>(
      StringComparer.Ordinal);
    var order = new List<string>();

    foreach (var cameraId in cameraIds.Distinct(StringComparer.Ordinal))
    {
      var containers = new List<string>();
      if (oldServers is not null
          && oldServers.TryGetValue(cameraId, out var oldServer)
          && !string.IsNullOrWhiteSpace(oldServer))
      {
        containers.Add(oldServer);
      }

      if (currentServers.TryGetValue(cameraId, out var currentServer)
          && !string.IsNullOrWhiteSpace(currentServer)
          && !containers.Contains(currentServer, StringComparer.Ordinal))
      {
        containers.Add(currentServer);
      }

      var key = string.Join('\u001f', containers);
      if (!groups.TryGetValue(key, out var group))
      {
        group = (containers, []);
        groups[key] = group;
        order.Add(key);
      }
      group.Cameras.Add(cameraId);
    }

    return order
      .Select(key => groups[key])
      .Select(group => (
        (IReadOnlyList<string>)group.Cameras,
        (IReadOnlyList<string>)group.Containers))
      .ToList();
  }

  public async Task NotifyAsync(
    string kind,
    string integration,
    IReadOnlyList<string> deviceIds,
    IReadOnlyList<string> containerIds,
    CancellationToken ct)
  {
    // Best effort after the database commit. A failed version write or publish does not undo the
    // configuration; the periodic resync and the version key are what recover a missed signal.
    try
    {
      await WriteVersionAsync(ct);
    }
    catch (Exception ex)
    {
      logger.LogWarning(ex, "Writing {VersionKey} failed; resync will be the backstop", VersionKey);
    }

    try
    {
      await PublishEventAsync(Payload(kind, integration, deviceIds, containerIds), ct);
    }
    catch (Exception ex)
    {
      logger.LogWarning(
        ex, "Publishing {Topic} failed for kind '{Kind}' and integration '{Integration}'",
        Topic, kind, integration);
    }
  }

  public async Task NotifyCameraConfigAsync(
    IReadOnlyList<string> cameraIds,
    IReadOnlyDictionary<string, string>? oldServerIdsByCamera,
    CancellationToken ct)
  {
    if (cameraIds.Count == 0)
      return;

    IReadOnlyDictionary<string, string> currentServers;
    try
    {
      currentServers = await scheduleDb.ListCameraServersAsync(cameraIds, ct);
    }
    catch (Exception ex)
    {
      // Still publish: an unscoped event makes every consumer look, and the version key is raised.
      logger.LogWarning(
        ex, "Resolving camera servers for {Topic} failed; publishing unscoped", Topic);
      currentServers = new Dictionary<string, string>();
    }

    foreach (var (deviceIds, containerIds) in
             CameraConfigEvents(cameraIds, currentServers, oldServerIdsByCamera))
    {
      await NotifyAsync(
        DeviceKinds.Camera, DeviceKinds.Onvif, deviceIds, containerIds, ct);
    }
  }

  protected virtual Task WriteVersionAsync(CancellationToken ct) =>
    daprClient.SaveStateAsync(
      settings.StateStoreName, VersionKey, Guid.NewGuid().ToString("N"), cancellationToken: ct);

  protected virtual Task PublishEventAsync(DeviceConfigChanged payload, CancellationToken ct) =>
    daprClient.PublishEventAsync(settings.PubSubName, Topic, payload, ct);
}
