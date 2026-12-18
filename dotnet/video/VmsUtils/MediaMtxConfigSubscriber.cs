using System.Text.Json;
using Dapr.Messaging.PublishSubscribe;
using VmsLog;

namespace VmsUtils;

/// Keeps MediaMtxServerCache honest by listening to the config-change events VmsCfg already
/// publishes, rather than re-reading the assignment on every poll.
///
/// device-config-changed names the devices that changed, so only camera entries are dropped. An
/// empty device list means a whole kind — a MediaMTX row added, edited or removed, where a new host
/// or api_port invalidates every entry pointing at that server — so there the whole cache goes.
/// The subscriber is the fast path for the replica that receives the event; the state-store version
/// check in MediaMtxServerCache brings the other replicas along.
public sealed class MediaMtxConfigSubscriber(
  DaprPublishSubscribeClient pubSubClient,
  MediaMtxServerCache serverCache,
  ILogger<MediaMtxConfigSubscriber> logger) : IHostedService, IDisposable
{
  private const string DeviceConfigChangedTopic = "device-config-changed";

  private static readonly string PubSubName =
    Environment.GetEnvironmentVariable("PUBSUB_NAME")
      ?? throw new InvalidOperationException("Required environment variable 'PUBSUB_NAME' is not set");

  private readonly CancellationTokenSource _cts = new();

  public Task StartAsync(CancellationToken cancellationToken)
  {
    var options = new DaprSubscriptionOptions(
      new MessageHandlingPolicy(TimeSpan.FromSeconds(10), TopicResponseAction.Drop));
    _ = StreamingSubscriptions.KeepAsync(pubSubClient, PubSubName, options,
      [new(DeviceConfigChangedTopic, HandleDeviceConfigChangedAsync)], logger, _cts.Token);
    return Task.CompletedTask;
  }

  // Wire shape of device-config-changed; VmsCfg owns it. An empty device list means the whole
  // kind/integration, which is what invalidates the whole map.
  private sealed record DeviceConfigChanged(
    string? Kind,
    string? Integration,
    IReadOnlyList<string>? DeviceIds,
    IReadOnlyList<string>? ContainerIds);

  private static readonly JsonSerializerOptions JsonOptions =
    new() { PropertyNameCaseInsensitive = true, PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

  private Task<TopicResponseAction> HandleDeviceConfigChangedAsync(TopicMessage message, CancellationToken _)
  {
    var evt = ReadEvent(message);
    if (evt is null)
      return Task.FromResult(TopicResponseAction.Drop);

    if (!string.IsNullOrEmpty(evt.Kind)
        && !string.Equals(evt.Kind, "camera", StringComparison.Ordinal))
      return Task.FromResult(TopicResponseAction.Success);

    if (evt.DeviceIds is not { Count: > 0 })
      serverCache.Clear();
    else
      foreach (var cameraId in evt.DeviceIds)
        serverCache.Invalidate(cameraId);

    return Task.FromResult(TopicResponseAction.Success);
  }

  private DeviceConfigChanged? ReadEvent(TopicMessage message)
  {
    try
    {
      return JsonSerializer.Deserialize<DeviceConfigChanged>(message.Data.Span, JsonOptions);
    }
    catch (JsonException ex)
    {
      logger.LogWarning(ex, "Dropping malformed config-change message");
      return null;
    }
  }

  public Task StopAsync(CancellationToken _)
  {
    _cts.Cancel();
    return Task.CompletedTask;
  }

  public void Dispose() => _cts.Dispose();
}
