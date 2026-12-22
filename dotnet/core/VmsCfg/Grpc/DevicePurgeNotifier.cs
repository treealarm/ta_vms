using System.Text.Json.Serialization;
using Dapr.Client;

namespace VmsCfg;

public interface IDevicePurgeNotifier
{
  /// <summary>
  /// A device entered <c>deleting</c> and its history owners should purge what remains. The event
  /// is only a signal: the device's status in VmsCfg is the source of truth, and the orchestrator
  /// polls pending devices as a backstop.
  /// </summary>
  Task NotifyAsync(string kind, string id, CancellationToken ct);
}

// Announces that a device was removed from the trash for good. Best effort after the status write:
// a missed event is recovered by DeviceHistoryPurgeService's periodic pending scan.
public class DevicePurgeNotifier(
  DaprClient daprClient,
  VmsCfgBusSettings settings,
  ILogger<DevicePurgeNotifier> logger) : IDevicePurgeNotifier
{
  public const string Topic = "device-purge-requested";

  public sealed record DevicePurgeRequested(
    [property: JsonPropertyName("kind")] string Kind,
    [property: JsonPropertyName("id")] string Id);

  internal static DevicePurgeRequested Payload(string kind, string id) => new(kind, id);

  public async Task NotifyAsync(string kind, string id, CancellationToken ct)
  {
    try
    {
      await PublishEventAsync(Payload(kind, id), ct);
    }
    catch (Exception ex)
    {
      logger.LogWarning(
        ex, "Publishing {Topic} failed for device '{DeviceId}' of kind '{Kind}'",
        Topic, id, kind);
    }
  }

  protected virtual Task PublishEventAsync(DevicePurgeRequested payload, CancellationToken ct) =>
    daprClient.PublishEventAsync(settings.PubSubName, Topic, payload, ct);
}
