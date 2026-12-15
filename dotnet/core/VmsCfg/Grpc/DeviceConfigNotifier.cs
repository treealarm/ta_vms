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
public sealed class DeviceConfigNotifier(DaprClient daprClient, ILogger<DeviceConfigNotifier> logger)
  : IDeviceConfigNotifier
{
  private const string Topic = "device-config-changed";

  // Public so the ONVIF router and the VmsMap resync name the same key.
  public const string VersionKey = "device-config-version";

  internal sealed record DeviceConfigChanged(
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

  private static readonly string PubSubName =
    Environment.GetEnvironmentVariable("PUBSUB_NAME")
      ?? throw new InvalidOperationException("Required environment variable 'PUBSUB_NAME' is not set");

  private static readonly string StateStoreName =
    Environment.GetEnvironmentVariable("DAPR_STATE_STORE_NAME")
      ?? throw new InvalidOperationException("Required environment variable 'DAPR_STATE_STORE_NAME' is not set");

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
      await daprClient.SaveStateAsync(
        StateStoreName, VersionKey, Guid.NewGuid().ToString("N"), cancellationToken: ct);
    }
    catch (Exception ex)
    {
      logger.LogWarning(ex, "Writing {VersionKey} failed; resync will be the backstop", VersionKey);
    }

    try
    {
      await daprClient.PublishEventAsync(
        PubSubName,
        Topic,
        Payload(kind, integration, deviceIds, containerIds),
        ct);
    }
    catch (Exception ex)
    {
      logger.LogWarning(
        ex, "Publishing {Topic} failed for kind '{Kind}' and integration '{Integration}'",
        Topic, kind, integration);
    }
  }
}
