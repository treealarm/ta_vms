using System.Text.Json;
using Dapr.Messaging.PublishSubscribe;
using VmsLog;

namespace VmsAnalytics;

// On startup and whenever analytics-watch-changed or camera-state-changed fires, refreshes
// AnalyticsWatchCache wholesale and re-runs WatchReconciler — mirrors the full-reconciliation
// style of video_srv/config_subscriber.h rather than patching a single entity.
public sealed class AnalyticsWatchSubscriber(
  DaprPublishSubscribeClient pubSubClient,
  AnalyticsWatchCache cache,
  WatchReconciler reconciler,
  CameraStorageResolver storageResolver,
  CameraServerCache serverCache,
  AnalyticsNode node,
  NodeConfigConsumerTracker consumerTracker,
  ILogger<AnalyticsWatchSubscriber> logger,
  NodeCameraAssignmentStopReporter? assignmentStops = null,
  NodeDevicePurgeStopReporter? devicePurgeStops = null) : IHostedService, IDisposable
{
  private const string AnalyticsWatchChangedTopic = "analytics-watch-changed";
  private const string CameraStateChangedTopic    = "camera-state-changed";
  private const string StorageConfigChangedTopic  = "storage-config-changed";
  private const string DeviceConfigChangedTopic   = "device-config-changed";
  private static readonly string PubSubName =
    Environment.GetEnvironmentVariable("PUBSUB_NAME")
      ?? throw new InvalidOperationException("Required environment variable 'PUBSUB_NAME' is not set");

  private readonly CancellationTokenSource _cts = new();

  public Task StartAsync(CancellationToken cancellationToken)
  {
    _ = RunAsync(_cts.Token);
    return Task.CompletedTask;
  }

  // Safety net for events that never arrive: a first refresh at startup that failed (VmsCfg or its
  // sidecar not up yet) with no event after it, or a stream the sidecar closed cleanly, which
  // Dapr.Messaging 1.18.7 does not report (a failed one is opened again by StreamingSubscriptions).
  private static readonly TimeSpan FallbackResyncInterval = TimeSpan.FromMinutes(2);

  private async Task RunAsync(CancellationToken ct)
  {
    try
    {
      // New launch reads the applied generation from the local VmsCfg database before the first
      // reconcile; every reconcile then confirms or reports the generation it stayed on.
      await consumerTracker.InitializeAsync(ct);

      // Startup: VmsCfg (or its sidecar) may not be up yet — retry quickly until the first
      // successful refresh instead of leaving the initial reconcile to the slow fallback tick
      // (same "retry in 5s" startup pattern as DbMigrator / ServerPairRegistry init).
      while (!ct.IsCancellationRequested && !await RefreshAndReconcileAsync(ct))
        await Task.Delay(TimeSpan.FromSeconds(5), ct);

      var options = new DaprSubscriptionOptions(
        new MessageHandlingPolicy(TimeSpan.FromSeconds(10), TopicResponseAction.Retry));
      await Task.WhenAll(
        StreamingSubscriptions.KeepAsync(pubSubClient, PubSubName, options,
          [
            new(AnalyticsWatchChangedTopic, HandleAsync),
            new(CameraStateChangedTopic, HandleAsync),
            new(StorageConfigChangedTopic, HandleStorageChangedAsync),
            new(DeviceConfigChangedTopic, HandleDeviceChangedAsync),
          ], logger, ct),
        FallbackResyncLoopAsync(ct));
    }
    catch (OperationCanceledException) { }
    catch (Exception ex)
    {
      logger.LogError(ex, "AnalyticsWatchSubscriber error");
    }
  }

  private async Task FallbackResyncLoopAsync(CancellationToken ct)
  {
    while (!ct.IsCancellationRequested)
    {
      await Task.Delay(FallbackResyncInterval, ct);
      await RefreshAndReconcileAsync(ct);
    }
  }

  // The refresh runs past the handler, so on the service's own token: the one passed in is the
  // message's, and the receiver disposes of it as soon as this returns.
  private Task<TopicResponseAction> HandleAsync(TopicMessage message, CancellationToken messageToken)
  {
    _ = RefreshAndReconcileAsync(_cts.Token);
    return Task.FromResult(TopicResponseAction.Success);
  }

  // Wire shape of device-config-changed; VmsCfg owns it. Empty DeviceIds means the whole
  // kind/integration, and an empty kind means everything. ContainerIds addresses nodes: this
  // instance serves only its OWN_SERVER_ID.
  private sealed record DeviceConfigChanged(
    string? Kind,
    string? Integration,
    IReadOnlyList<string>? DeviceIds,
    IReadOnlyList<string>? ContainerIds);

  private static readonly JsonSerializerOptions JsonOptions =
    new() { PropertyNameCaseInsensitive = true, PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

  private Task<TopicResponseAction> HandleDeviceChangedAsync(
    TopicMessage message, CancellationToken messageToken)
  {
    // A camera moving to another node changes which VmsFs its detections and metadata belong to.
    // The event is only a signal to re-pull (CLAUDE.md pub/sub rule) — drop the entries and let the
    // next detection resolve the current owner.
    try
    {
      var evt = JsonSerializer.Deserialize<DeviceConfigChanged>(message.Data.Span, JsonOptions);
      if (evt is null)
        return Task.FromResult(TopicResponseAction.Drop);

      if (!string.IsNullOrEmpty(evt.Kind)
          && !string.Equals(evt.Kind, "camera", StringComparison.Ordinal))
        return Task.FromResult(TopicResponseAction.Success);

      // Addressing, not state: a non-empty container_ids names the affected node(s) (on a move
      // both the old and the new one); a foreign event is dropped before any work.
      if (!TargetsNode(evt.ContainerIds, node.OwnServerId))
        return Task.FromResult(TopicResponseAction.Success);

      serverCache.Invalidate(evt.DeviceIds ?? []);
      // A camera moved to the trash (or was restored) changes the watch set, not only the node it
      // runs on: refresh and reconcile now instead of waiting for the two-minute fallback.
      _ = RefreshAndReconcileAsync(_cts.Token);
      return Task.FromResult(TopicResponseAction.Success);
    }
    catch
    {
      return Task.FromResult(TopicResponseAction.Retry);
    }
  }

  /// <summary>
  /// Whether a device-config-changed event addresses this node. An empty container_ids is
  /// unscoped and therefore applies; otherwise the node id must be listed (case-insensitive, as
  /// the node caches compare ids).
  /// </summary>
  internal static bool TargetsNode(IReadOnlyList<string>? containerIds, string ownServerId) =>
    containerIds is not { Count: > 0 }
    || containerIds.Contains(ownServerId, StringComparer.OrdinalIgnoreCase);

  private Task<TopicResponseAction> HandleStorageChangedAsync(TopicMessage message, CancellationToken ct)
  {
    // Event is only a signal to re-pull (CLAUDE.md pub/sub rule) — drop the caches, the next
    // crop save / janitor pass re-fetches storage assignments from VmsCfg.
    storageResolver.InvalidateAll();
    return Task.FromResult(TopicResponseAction.Success);
  }

  private Task<bool> RefreshAndReconcileAsync(CancellationToken ct) =>
    consumerTracker.ReconcileAsync(async token =>
    {
      try
      {
        var refreshed = await cache.RefreshAsync(token);
        if (!refreshed)
          return "VmsCfg unavailable while refreshing analytics watches";
        await reconciler.ReconcileAsync(cache.Watches, token);
        if (assignmentStops is not null)
          await assignmentStops.ConfirmPendingAsync(token);
        if (devicePurgeStops is not null)
          await devicePurgeStops.ConfirmPendingAsync(token);
        return null;
      }
      catch (Exception ex)
      {
        logger.LogWarning(ex, "AnalyticsWatchSubscriber refresh/reconcile failed");
        return ex.Message;
      }
    }, ct);

  public Task StopAsync(CancellationToken _)
  {
    _cts.Cancel();
    return Task.CompletedTask;
  }

  public void Dispose() => _cts.Dispose();
}
