using Dapr.Client;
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
  ILogger<CameraConfigSubscriber> logger,
  DaprClient? daprClient = null,
  string? stateStoreName = null) : IHostedService, IDisposable
{
  private const string DeviceConfigChangedTopic = "device-config-changed";
  private const string CameraRuntimeChangedTopic = "camera-runtime-changed";
  private const string CameraStateChangedTopic  = "camera-state-changed";
  // Separate runtime recovery key (plan 47e §1); never device-config-version.
  private const string RuntimeVersionKey = "camera-runtime-version";
  private static readonly TimeSpan RuntimeVersionProbeInterval = TimeSpan.FromSeconds(5);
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
      [
        new(DeviceConfigChangedTopic, HandleConfigChangedAsync),
        new(CameraRuntimeChangedTopic, HandleRuntimeChangedAsync),
        new(CameraStateChangedTopic, HandleStateChangedAsync),
      ],
      logger, _cts.Token);
    _ = FallbackInvalidateLoopAsync(_cts.Token);
    if (daprClient is not null && !string.IsNullOrWhiteSpace(stateStoreName))
      _ = RuntimeVersionProbeLoopAsync(daprClient, stateStoreName, _cts.Token);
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

  private sealed record CameraRuntimeChanged(string? ServerId, IReadOnlyList<string>? CameraIds);

  // camera-runtime-changed is a separate path from device-config-changed: a schedule boundary or
  // alarm lease changes effective runtime state without changing declarative config, and every
  // cache holding runtime observations (armed state included) must drop what it remembered.
  private Task<TopicResponseAction> HandleRuntimeChangedAsync(TopicMessage message, CancellationToken _)
  {
    try
    {
      var evt = JsonSerializer.Deserialize<CameraRuntimeChanged>(message.Data.Span, JsonOptions);
      if (evt is null)
        return Task.FromResult(TopicResponseAction.Drop);

      if (!string.IsNullOrEmpty(evt.ServerId)
          && !string.Equals(evt.ServerId, ownServerId, StringComparison.OrdinalIgnoreCase))
        return Task.FromResult(TopicResponseAction.Success);

      if (evt.CameraIds is not { Count: > 0 })
      {
        connCache.InvalidateAll();
        filterCache.InvalidateAll();
        armedCache.InvalidateAll();
        metadataGate.InvalidateAll();
        subscriptionService.NotifyAllCamerasChanged();
        return Task.FromResult(TopicResponseAction.Success);
      }

      foreach (var cameraId in evt.CameraIds)
      {
        connCache.Invalidate(cameraId);
        filterCache.Invalidate(cameraId);
        armedCache.Invalidate(cameraId);
        metadataGate.Invalidate(cameraId);
      }
      logger.LogDebug("ONVIF runtime caches invalidated for {Count} camera(s)", evt.CameraIds.Count);
      return Task.FromResult(TopicResponseAction.Success);
    }
    catch
    {
      return Task.FromResult(TopicResponseAction.Retry);
    }
  }

  private async Task RuntimeVersionProbeLoopAsync(
    DaprClient daprClient, string stateStoreName, CancellationToken ct)
  {
    string? lastSeen = null;
    var hasBaseline = false;
    try
    {
      while (!ct.IsCancellationRequested)
      {
        try
        {
          var version = await daprClient.GetStateAsync<string>(
            stateStoreName, RuntimeVersionKey, cancellationToken: ct);
          if (hasBaseline && !string.Equals(version, lastSeen, StringComparison.Ordinal))
          {
            connCache.InvalidateAll();
            filterCache.InvalidateAll();
            armedCache.InvalidateAll();
            metadataGate.InvalidateAll();
            logger.LogDebug("Runtime version moved; ONVIF caches invalidated");
          }
          lastSeen = version;
          hasBaseline = true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
          return;
        }
        catch (Exception ex)
        {
          logger.LogDebug(ex, "Reading {Key} failed; retrying", RuntimeVersionKey);
        }
        await Task.Delay(RuntimeVersionProbeInterval, ct);
      }
    }
    catch (OperationCanceledException) { }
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
