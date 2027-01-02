using System.Text.Json.Serialization;
using Dapr.Client;

namespace VmsCfg;

// The runtime signal: effective state changed without any declarative configuration changing —
// schedule window boundaries, alarm override activation and expiry. It deliberately does not touch
// device-config-version; the version key belongs to configuration, and a missed runtime event is
// recovered by the publisher's retry, not by a cache re-read.
//
// Payload: { "server_id": "...", "camera_ids": [...] }. An empty camera_ids means everything on
// that node; an empty server_id means every node. The ids are addressing, not state.
public class RuntimeConfigNotifier(
  ScheduleDb scheduleDb,
  DaprClient daprClient,
  VmsCfgBusSettings settings,
  ILogger<RuntimeConfigNotifier> logger)
  : IRuntimeConfigNotifier
{
  private const string Topic = "camera-runtime-changed";

  // Separate from device-config-version: runtime changes (schedule boundaries, alarm leases,
  // manual overrides) have their own missed-event recovery key (plan 47e §1).
  public const string VersionKey = "camera-runtime-version";

  // Spelled out: DaprClient serializes with web defaults (camelCase), the subscribers read
  // snake_case, and the mismatch deserializes to an empty record in silence.
  public sealed record CameraRuntimeChanged(
    [property: JsonPropertyName("server_id")] string ServerId,
    [property: JsonPropertyName("camera_ids")] IReadOnlyList<string> CameraIds);

  internal static CameraRuntimeChanged Payload(
    string serverId, IReadOnlyList<string> cameraIds) => new(serverId, cameraIds);

  public async Task<bool> NotifyCamerasAsync(
    IReadOnlyList<string> cameraIds, CancellationToken ct)
  {
    if (cameraIds.Count == 0)
      return true;

    try
    {
      // The version moves even if the publish below fails, so subscribers polling the key notice
      // a missed runtime change and reconcile by decision version.
      try
      {
        await WriteVersionAsync(ct);
      }
      catch (Exception ex)
      {
        logger.LogWarning(ex, "Writing {VersionKey} failed", VersionKey);
      }

      var servers = await scheduleDb.ListCameraServersAsync(cameraIds, ct);

      // Grouped by node: one boundary that flips every camera in the system costs one message per
      // node. A camera with no node row (deleted) has nobody left to tell.
      var byServer = cameraIds
        .Where(id => servers.TryGetValue(id, out var s) && !string.IsNullOrWhiteSpace(s))
        .GroupBy(id => servers[id], StringComparer.Ordinal);

      var allPublished = true;
      foreach (var group in byServer)
      {
        try
        {
          await PublishEventAsync(Payload(group.Key, group.ToList()), ct);
        }
        catch (Exception ex)
        {
          allPublished = false;
          logger.LogWarning(
            ex, "Publishing {Topic} failed for server '{ServerId}'", Topic, group.Key);
        }
      }

      return allPublished;
    }
    catch (Exception ex)
    {
      logger.LogWarning(
        ex, "Publishing {Topic} failed for cameras [{CameraIds}]",
        Topic, string.Join(", ", cameraIds));
      return false;
    }
  }

  protected virtual Task WriteVersionAsync(CancellationToken ct) =>
    daprClient.SaveStateAsync(
      settings.StateStoreName, VersionKey, Guid.NewGuid().ToString("N"), cancellationToken: ct);

  protected virtual Task PublishEventAsync(CameraRuntimeChanged payload, CancellationToken ct) =>
    daprClient.PublishEventAsync(settings.PubSubName, Topic, payload, ct);
}
