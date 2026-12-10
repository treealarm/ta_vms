using Dapr.Messaging.PublishSubscribe;
using System.Text.Json;
using VmsLog;

namespace VmsOnvif;

public sealed class CameraConfigSubscriber(
  DaprPublishSubscribeClient pubSubClient,
  OnvifFilterCache filterCache,
  CameraArmedCache armedCache,
  CameraConnCache connCache,
  OnvifMetadataGateCache metadataGate,
  OnvifEventSubscriptionService subscriptionService,
  DeviceIoStateService deviceIoState,
  string ownServerId,
  ILogger<CameraConfigSubscriber> logger) : IHostedService, IDisposable
{
  private const string DeviceConfigChangedTopic = "device-config-changed";
  private const string CameraStateChangedTopic  = "camera-state-changed";
  private static readonly string PubSubName =
    Environment.GetEnvironmentVariable("PUBSUB_NAME")
      ?? throw new InvalidOperationException("Required environment variable 'PUBSUB_NAME' is not set");

  // Safety net for invalidation events that never arrive. A stream that fails is opened again
  // (StreamingSubscriptions), but one the sidecar closes cleanly goes unnoticed in Dapr.Messaging
  // 1.18.7, so caches are also dropped wholesale on this interval and staleness stays bounded by it.
  private static readonly TimeSpan FallbackInvalidateInterval = TimeSpan.FromMinutes(1);

  private readonly CancellationTokenSource _cts = new();

  public Task StartAsync(CancellationToken cancellationToken)
  {
    var options = new DaprSubscriptionOptions(
      new MessageHandlingPolicy(TimeSpan.FromSeconds(10), TopicResponseAction.Retry));
    _ = StreamingSubscriptions.KeepAsync(pubSubClient, PubSubName, options,
      [new(DeviceConfigChangedTopic, HandleConfigChangedAsync), new(CameraStateChangedTopic, HandleStateChangedAsync)],
      logger, _cts.Token);
    _ = FallbackInvalidateLoopAsync(_cts.Token);
    return Task.CompletedTask;
  }

  private async Task FallbackInvalidateLoopAsync(CancellationToken ct)
  {
    try
    {
      while (!ct.IsCancellationRequested)
      {
        await Task.Delay(FallbackInvalidateInterval, ct);
        connCache.InvalidateAll();
        filterCache.InvalidateAll();
        armedCache.InvalidateAll();
        metadataGate.InvalidateAll();
      }
    }
    catch (OperationCanceledException) { }
  }

  // Wire shape of device-config-changed; VmsCfg owns it. container_ids is addressing: a node-scoped
  // subscriber drops a foreign event before doing any work. An empty device_ids means the whole
  // kind/integration.
  private sealed record DeviceConfigChanged(
    string? Kind,
    string? Integration,
    IReadOnlyList<string>? DeviceIds,
    IReadOnlyList<string>? ContainerIds);

  private static readonly JsonSerializerOptions JsonOptions =
    new() { PropertyNameCaseInsensitive = true, PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

  private async Task<TopicResponseAction> HandleConfigChangedAsync(TopicMessage message, CancellationToken _)
  {
    try
    {
      var evt = JsonSerializer.Deserialize<DeviceConfigChanged>(message.Data.Span, JsonOptions);
      if (evt is null)
        return TopicResponseAction.Drop;

      if (!string.IsNullOrEmpty(evt.Kind)
          && !string.Equals(evt.Kind, "camera", StringComparison.Ordinal))
        return TopicResponseAction.Success;

      // Another node's change: dropped here, before any work. The old server is named too when a
      // camera moves, so the subscription it leaves behind is released without waiting for the
      // sweep.
      if (evt.ContainerIds is { Count: > 0 }
          && !evt.ContainerIds.Contains(ownServerId, StringComparer.OrdinalIgnoreCase))
        return TopicResponseAction.Success;

      // Nothing named: the periodic sweep reconciles the whole set anyway, so ask it to run now.
      if (evt.DeviceIds is not { Count: > 0 })
      {
        logger.LogDebug("Kind-wide config change — reconciling every camera");
        subscriptionService.NotifyAllCamerasChanged();
        await deviceIoState.ForgetAllAsync();
        return TopicResponseAction.Success;
      }

      foreach (var cameraId in evt.DeviceIds)
      {
        connCache.Invalidate(cameraId);
        filterCache.Invalidate(cameraId);
        metadataGate.Invalidate(cameraId);
        subscriptionService.NotifyConfigChanged(cameraId);
        // The I/O watcher holds a connection of its own; a changed address or credential would
        // leave it polling the old one forever. The next settings read opens a new subscription.
        // Nothing is announced as absent: a configuration edit is not a device fact, and the
        // parts it knows stay known so their events keep carrying a contact.
        await deviceIoState.ForgetSubscriptionAsync(cameraId);
      }
      logger.LogDebug("ONVIF caches invalidated for {Count} camera(s)", evt.DeviceIds.Count);
      return TopicResponseAction.Success;
    }
    catch
    {
      return TopicResponseAction.Retry;
    }
  }

  private Task<TopicResponseAction> HandleStateChangedAsync(TopicMessage message, CancellationToken _)
  {
    try
    {
      var cameraId = JsonSerializer.Deserialize<string>(message.Data.Span);
      if (!string.IsNullOrWhiteSpace(cameraId))
        armedCache.Invalidate(cameraId);
      return Task.FromResult(TopicResponseAction.Success);
    }
    catch
    {
      return Task.FromResult(TopicResponseAction.Retry);
    }
  }

  public Task StopAsync(CancellationToken _)
  {
    _cts.Cancel();
    return Task.CompletedTask;
  }

  public void Dispose() => _cts.Dispose();
}
