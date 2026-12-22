namespace VmsAnalyticsSingleton;

public sealed class AnalyticsWatchStop(
  AnalyticsWatchCache cache,
  WatchReconciler reconciler,
  ILogger<AnalyticsWatchStop> logger) : IAnalyticsWatchStop
{
  public bool IsWatching(string cameraId) => cache.Watches.ContainsKey(cameraId);

  public async Task RefreshAndReconcileAsync(CancellationToken ct)
  {
    try
    {
      await cache.RefreshAsync(ct);
      await reconciler.ReconcileAsync(cache.Watches, ct);
    }
    catch (OperationCanceledException) when (ct.IsCancellationRequested)
    {
      throw;
    }
    catch (Exception ex)
    {
      logger.LogWarning(ex, "Analytics watch refresh/reconcile failed during device purge");
    }
  }

  public async Task StopRemainingWatchAsync(string cameraId, CancellationToken ct)
  {
    try
    {
      await reconciler.StopWatchForCameraAsync(cameraId, ct);
    }
    catch (OperationCanceledException) when (ct.IsCancellationRequested)
    {
      throw;
    }
    catch (Exception ex)
    {
      logger.LogWarning(
        ex, "Stopping the analytics watch for camera '{CameraId}' failed during device purge",
        cameraId);
    }
  }
}
