using Dapr.Messaging.PublishSubscribe;
using System.Text.Json;
using VmsLog;

namespace VmsFs;

public sealed class CameraStorageSubscriber(
  DaprPublishSubscribeClient pubSubClient,
  VmsFsNodeConfigReconcile reconciler,
  ILogger<CameraStorageSubscriber> logger) : IHostedService, IDisposable
{
  private const string CameraStorageChangedTopic = "camera-storage-changed";
  // A storage itself changed — path, reservation, taken out of service, removed. Which cameras
  // that affects is not in the payload, so both caches are dropped whole.
  private const string StorageConfigChangedTopic = "storage-config-changed";
  private static readonly string PubSubName =
    Environment.GetEnvironmentVariable("PUBSUB_NAME")
      ?? throw new InvalidOperationException("Required environment variable 'PUBSUB_NAME' is not set");

  private readonly CancellationTokenSource _cts = new();

  public Task StartAsync(CancellationToken cancellationToken)
  {
    var options = new DaprSubscriptionOptions(
      new MessageHandlingPolicy(TimeSpan.FromSeconds(10), TopicResponseAction.Retry));
    _ = StreamingSubscriptions.KeepAsync(pubSubClient, PubSubName, options,
      [new(CameraStorageChangedTopic, HandleAsync), new(StorageConfigChangedTopic, HandleStorageAsync)],
      logger, _cts.Token);
    _ = BootstrapAsync(_cts.Token);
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
      logger.LogWarning(ex, "VmsFs storage configuration reconcile failed");
    }
  }

  private async Task<TopicResponseAction> HandleAsync(TopicMessage message, CancellationToken _)
  {
    try
    {
      var cameraId = JsonSerializer.Deserialize<string>(message.Data.Span);
      await reconciler.ReconcileAsync(_cts.Token);
      if (!string.IsNullOrWhiteSpace(cameraId))
        logger.LogDebug("Camera '{CameraId}' storage cache invalidated", cameraId);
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

  private async Task<TopicResponseAction> HandleStorageAsync(TopicMessage message, CancellationToken _)
  {
    try
    {
      var storageId = JsonSerializer.Deserialize<string>(message.Data.Span);
      await reconciler.ReconcileAsync(_cts.Token);
      logger.LogInformation(
        "Storage '{StorageId}' changed — storage caches dropped", storageId);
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

  public Task StopAsync(CancellationToken _)
  {
    _cts.Cancel();
    return Task.CompletedTask;
  }

  public void Dispose() => _cts.Dispose();
}
