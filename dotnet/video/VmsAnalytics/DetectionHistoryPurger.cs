using Microsoft.EntityFrameworkCore;

namespace VmsAnalytics;

/// <summary>
/// Removes one bounded batch of a camera's analytics history: crop files first, then the rows
/// whose crops are gone (or were already missing), together with their embeddings.
/// </summary>
/// <remarks>
/// An owner has no stored progress: "what is left" is answered by reading the remaining rows.
/// Before touching any row the camera's watch must have left the cache and its processing gate
/// must be closed with no HandleAsync in flight; a live watch, a timed-out wait, an unavailable
/// storage root or a failed crop deletion all leave the rows for the next call and report
/// <c>remaining = true</c>.
/// </remarks>
public sealed class DetectionHistoryPurger(
  IDbContextFactory<AnalyticsDbContext> dbFactory,
  IStorageRootResolver storageResolver,
  CameraProcessingGate processingGate,
  AnalyticsNode node,
  ILogger<DetectionHistoryPurger> logger,
  IAnalyticsWatchStop? watchStop = null,
  ICropFileCleanup? cropFiles = null,
  DeviceHistoryTombstoneStore? tombstones = null)
{
  private readonly ICropFileCleanup _cropFiles = cropFiles ?? new CropFileCleanup();
  private readonly DeviceHistoryTombstoneStore _tombstones =
    tombstones ?? new DeviceHistoryTombstoneStore(dbFactory);
  private readonly string _ownServerId = node.OwnServerId;

  internal const int DefaultBatchSize = 500;
  internal const int MaxBatchSize = 5000;
  private static readonly TimeSpan DefaultProcessingIdleTimeout = TimeSpan.FromSeconds(2);

  internal TimeSpan ProcessingIdleTimeout { get; set; } = DefaultProcessingIdleTimeout;

  /// <summary>Purges at most one batch and answers whether anything is left for the camera.</summary>
  public async Task<bool> PurgeBatchAsync(
    string cameraId, int batchSize, CancellationToken ct)
  {
    batchSize = batchSize <= 0 ? DefaultBatchSize : Math.Min(batchSize, MaxBatchSize);

    // The durable tombstone goes first: a delayed detection for this camera is dropped from the
    // moment its history purge starts, even if a later crop deletion fails and is retried.
    await _tombstones.MarkAsync(cameraId, ct);

    if (watchStop is not null)
    {
      if (watchStop.IsWatching(cameraId))
      {
        // Still in the watch cache: re-pull (the camera may have left VmsCfg) and let the
        // reconciler stop the worker watch. A later call sees the cache updated; this one leaves
        // the history untouched.
        await watchStop.RefreshAndReconcileAsync(ct);
        return true;
      }

      // The cache is authoritative for desired state; this also stops a worker watch the
      // reconciler has not caught up with yet.
      await watchStop.StopRemainingWatchAsync(cameraId, ct);
    }

    // From here no new HandleAsync for this camera starts, and once the active count reaches zero
    // nothing can write a detection row or crop for it anymore.
    processingGate.Close(cameraId);
    if (!await processingGate.WaitForIdleAsync(cameraId, ProcessingIdleTimeout, ct))
      return true;

    await using var db = await dbFactory.CreateDbContextAsync(ct);
    var rows = await db.Detections.AsNoTracking()
      .Where(d => d.CameraId == cameraId && d.ServerId == _ownServerId)
      .OrderBy(d => d.Id)
      .Take(batchSize)
      .Select(d => new PurgeRow(d.Id, d.StorageId, d.CropPath))
      .ToListAsync(ct);

    if (rows.Count == 0)
      return false;

    var roots = new Dictionary<string, string?>(StringComparer.Ordinal);
    var removable = new List<long>(rows.Count);
    foreach (var row in rows)
    {
      var outcome = await _cropFiles.TryDeleteAsync(
        row.Id, row.StorageId, row.CropPath,
        storageResolver, logger, "DeviceHistoryPurge", ct, roots);
      if (!outcome.Success)
        continue;

      removable.Add(row.Id);
    }

    if (removable.Count > 0)
      await DetectionRowCleanup.DeleteAsync(db, removable, logger, "DeviceHistoryPurge", ct);

    return await db.Detections.AsNoTracking()
      .AnyAsync(d => d.CameraId == cameraId && d.ServerId == _ownServerId, ct);
  }

  private sealed record PurgeRow(long Id, string? StorageId, string? CropPath);
}
