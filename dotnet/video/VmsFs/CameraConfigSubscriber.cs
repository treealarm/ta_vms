using Dapr.Messaging.PublishSubscribe;
using System.Text.Json;
using VmsLog;

namespace VmsFs;

public sealed class CameraConfigSubscriber(
  DaprPublishSubscribeClient pubSubClient,
  VmsFsNodeConfigReconcile reconciler,
  ILogger<CameraConfigSubscriber> logger) : IHostedService, IDisposable
{
  private const string DeviceConfigChangedTopic = "device-config-changed";
  // Runtime changes — a schedule boundary, a manual/alarm override — travel separately so they do
  // not re-read declarative configuration. Declarative configuration is on device-config-changed.
  private const string CameraRuntimeChangedTopic = "camera-runtime-changed";

  private static readonly string PubSubName =
    Environment.GetEnvironmentVariable("PUBSUB_NAME")
      ?? throw new InvalidOperationException("Required environment variable 'PUBSUB_NAME' is not set");

  // The caches have no TTL of their own; a lost event must not leave them stale forever.
  private static readonly TimeSpan FallbackInvalidateInterval = TimeSpan.FromMinutes(5);

  private readonly CancellationTokenSource _cts = new();

  public Task StartAsync(CancellationToken cancellationToken)
  {
    var options = new DaprSubscriptionOptions(
      new MessageHandlingPolicy(TimeSpan.FromSeconds(10), TopicResponseAction.Retry));
    _ = StreamingSubscriptions.KeepAsync(pubSubClient, PubSubName, options,
      [
        new(DeviceConfigChangedTopic, HandleDeviceConfigAsync),
        new(CameraRuntimeChangedTopic, HandleCameraRuntimeConfigAsync),
      ], logger, _cts.Token);
    _ = BootstrapAsync(_cts.Token);
    _ = FallbackInvalidateLoopAsync(_cts.Token);
    return Task.CompletedTask;
  }

  private async Task BootstrapAsync(CancellationToken ct)
  {
    try
    {
      await reconciler.ReconcileAsync(ct);
    }
    catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    catch (Exception ex)
    {
      logger.LogWarning(ex, "VmsFs startup configuration reconcile failed");
    }
  }

  private static readonly JsonSerializerOptions JsonOptions =
    new() { PropertyNameCaseInsensitive = true, PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

  private sealed record DeviceConfigChanged(
    string? Kind,
    string? Integration,
    IReadOnlyList<string>? DeviceIds,
    IReadOnlyList<string>? ContainerIds);

  // Wire shape of camera-runtime-changed; VmsCfg owns it. Empty CameraIds means everything on the
  // node. Not filtered by server here: dropping a cache entry for a camera this instance does not
  // own costs nothing, and the archive follows the camera when one is reassigned.
  private sealed record CameraRuntimeChanged(string? ServerId, IReadOnlyList<string>? CameraIds);

  private async Task<TopicResponseAction> HandleDeviceConfigAsync(
    TopicMessage message, CancellationToken _)
  {
    try
    {
      var evt = JsonSerializer.Deserialize<DeviceConfigChanged>(message.Data.Span, JsonOptions);
      if (evt is null)
        return TopicResponseAction.Drop;

      if (!string.IsNullOrEmpty(evt.Kind)
          && !string.Equals(evt.Kind, "camera", StringComparison.Ordinal))
        return TopicResponseAction.Success;

      await reconciler.ReconcileAsync(_cts.Token);
      return TopicResponseAction.Success;
    }
    catch (OperationCanceledException) when (_cts.IsCancellationRequested)
    {
      return TopicResponseAction.Drop;
    }
    catch
    {
      return TopicResponseAction.Retry;
    }
  }

  private async Task<TopicResponseAction> HandleCameraRuntimeConfigAsync(
    TopicMessage message, CancellationToken _)
  {
    try
    {
      var evt = JsonSerializer.Deserialize<CameraRuntimeChanged>(message.Data.Span, JsonOptions);
      if (evt is null)
        return TopicResponseAction.Drop;

      await reconciler.ReconcileAsync(_cts.Token);
      logger.LogDebug(
        "Config caches invalidated for server '{ServerId}' ({Count} camera ids)",
        evt.ServerId, evt.CameraIds?.Count ?? 0);
      return TopicResponseAction.Success;
    }
    catch (OperationCanceledException) when (_cts.IsCancellationRequested)
    {
      return TopicResponseAction.Drop;
    }
    catch
    {
      return TopicResponseAction.Retry;
    }
  }

  private async Task FallbackInvalidateLoopAsync(CancellationToken ct)
  {
    try
    {
      while (!ct.IsCancellationRequested)
      {
        await Task.Delay(FallbackInvalidateInterval, ct);
        await reconciler.ReconcileAsync(ct);
      }
    }
    catch (OperationCanceledException) { }
  }

  public Task StopAsync(CancellationToken _)
  {
    _cts.Cancel();
    return Task.CompletedTask;
  }

  public void Dispose() => _cts.Dispose();
}
