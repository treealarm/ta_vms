namespace VmsFs;

/// <summary>One unretained, closed clip ClipCleaner may delete.</summary>
internal sealed record ClipCleanupCandidate(
  Guid ClipUid,
  string FilePath,
  string CameraId,
  string StreamName,
  string? StorageId,
  DateTime EndTs,
  DateTime StartTs);

public sealed class ClipCleaner : IHostedService, IDisposable
{
  // Conservative lower bound: SQL pre-filters clips older than this many seconds.
  // Per-camera pre_record_seconds is then applied in code as the authoritative check.
  private const int SqlMinOlderThanSeconds = 60;
  private const int BatchSize = 100;
  private static readonly TimeSpan Interval = TimeSpan.FromSeconds(5);
  private static readonly TimeSpan StorageNotFoundWarnInterval = TimeSpan.FromMinutes(1);
  private static readonly TimeSpan ConfigUnknownWarnInterval = TimeSpan.FromMinutes(1);

  private readonly IClipCleanerBackend _backend;
  private readonly ILogger<ClipCleaner> _logger;
  private readonly StorageReconciliation? _reconciliation;
  private readonly Dictionary<string, DateTime> _storageNotFoundWarnedAt = new();
  private readonly Dictionary<string, DateTime> _configUnknownWarnedAt = new();
  private ClipCleanupCursor? _cursor;

  private readonly CancellationTokenSource _cts = new();
  private Task? _task;

  public ClipCleaner(
    ClipStorage storage,
    CameraConfigCache configCache,
    StorageListCache storageListCache,
    ClipRemover remover,
    ILogger<ClipCleaner> logger,
    StorageReconciliation? reconciliation = null)
    : this(new ClipCleanerBackend(storage, configCache, storageListCache, remover), logger, reconciliation)
  {
  }

  internal ClipCleaner(
    IClipCleanerBackend backend, ILogger<ClipCleaner> logger,
    StorageReconciliation? reconciliation = null)
  {
    _backend = backend;
    _logger = logger;
    _reconciliation = reconciliation;
  }

  public Task StartAsync(CancellationToken cancellationToken)
  {
    _task = RunAsync(_cts.Token);
    return Task.CompletedTask;
  }

  private async Task RunAsync(CancellationToken ct)
  {
    try
    {
      while (!ct.IsCancellationRequested)
      {
        await Task.Delay(Interval, ct);
        await CleanupAsync(ct);
      }
    }
    catch (OperationCanceledException) { }
    catch (Exception ex)
    {
      _logger.LogError(ex, "ClipCleaner fatal error");
    }
  }

  internal async Task CleanupAsync(CancellationToken ct)
  {
    // Deletion waits for the startup reconciliation to have compared the index, the files on
    // every volume and the ingest tail: nothing is cleaned from an unverified archive.
    if (_reconciliation is not null && !await _reconciliation.CanStartCleanupAsync(ct))
      return;
    try
    {
      var candidates = await _backend.GetCandidatesAsync(
        SqlMinOlderThanSeconds, _cursor, BatchSize, ct);
      if (candidates.Count == 0)
      {
        _cursor = null;
        return;
      }

      // Group by (camera, stream): each stream has its own pre_record policy, while the camera
      // lock and the active retention window stay camera-wide.
      var byCameraStream = candidates.GroupBy(c => (c.CameraId, c.StreamName));
      foreach (var group in byCameraStream)
      {
        if (ct.IsCancellationRequested) return;

        var cameraId = group.Key.CameraId;
        var streamName = group.Key.StreamName;

        try
        {
          // The archive's metadata is all this node has after a camera moved away, was deleted or
          // VmsCfg is unreachable. Without the camera's policy pre_record_seconds is unknown, and
          // deleting by an arbitrary fallback could cut into what a real policy still retains: keep
          // the clips until the configuration is known again.
          var config = await _backend.GetCameraConfigAsync(cameraId, streamName, ct);
          if (config is null)
          {
            WarnConfigUnknown(cameraId);
            continue;
          }

          // A new alarm starting now would reach back pre_record_seconds into the past,
          // so only delete clips whose end_ts is older than that window.
          var safeCutoff = DateTime.UtcNow.AddSeconds(-config.PreRecordSeconds);

          foreach (var clip in group)
          {
            if (ct.IsCancellationRequested) return;
            try
            {
              if (clip.EndTs >= safeCutoff)
                continue;

              if (string.IsNullOrEmpty(clip.StorageId))
              {
                _logger.LogWarning("ClipCleaner: clip {ClipUid} has no storageId — skipping", clip.ClipUid);
                continue;
              }

              var basePath = _backend.GetStorageRootPath(clip.StorageId);
              if (basePath is null)
              {
                var now = DateTime.UtcNow;
                if (!_storageNotFoundWarnedAt.TryGetValue(clip.StorageId, out var lastWarnedAt) || now - lastWarnedAt >= StorageNotFoundWarnInterval)
                {
                  _logger.LogWarning("ClipCleaner: storage '{StorageId}' not found in cache — skipping clip {ClipUid}", clip.StorageId, clip.ClipUid);
                  _storageNotFoundWarnedAt[clip.StorageId] = now;
                }
                continue;
              }

              // RetainEvent takes the same camera cleanup lock while it marks clips retained. Check
              // the window and the row again under it, so a retention event can neither slip in
              // between the checks nor have its clip deleted after it commits.
              await using var cameraLock = await _backend.TryLockCameraAsync(cameraId, ct);
              if (cameraLock is null)
                break;
              if (await _backend.HasActiveRetentionWindowAsync(cameraId, ct))
                break;
              if (!await _backend.IsClipUnretainedAsync(clip.ClipUid, ct))
                continue;

              await _backend.TryRemoveAsync(clip, basePath, ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
              // One bad clip must not abort the batch and leave the cursor on it, repeating the
              // same failure every cycle and starving the clips behind it.
              _logger.LogWarning(ex, "ClipCleaner: clip {ClipUid} failed — skipping", clip.ClipUid);
            }
          }
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
          _logger.LogWarning(ex, "ClipCleaner: camera '{CameraId}' stream '{StreamName}' failed — skipping its batch",
            cameraId, streamName);
        }
      }

      // Advance past every candidate of this batch, including skipped ones, so unknown-policy
      // cameras at the head cannot refill every page forever.
      var last = candidates[^1];
      _cursor = candidates.Count < BatchSize ? null : new ClipCleanupCursor(last.StartTs, last.ClipUid);
    }
    catch (Exception ex) when (!ct.IsCancellationRequested)
    {
      _logger.LogError(ex, "ClipCleaner cleanup cycle error");
    }
  }

  private void WarnConfigUnknown(string cameraId)
  {
    var now = DateTime.UtcNow;
    if (_configUnknownWarnedAt.TryGetValue(cameraId, out var last) && now - last < ConfigUnknownWarnInterval)
      return;
    _configUnknownWarnedAt[cameraId] = now;
    _logger.LogWarning(
      "ClipCleaner: configuration for camera '{CameraId}' is unavailable — keeping its clips until it is known",
      cameraId);
  }

  public async Task StopAsync(CancellationToken _)
  {
    _cts.Cancel();
    if (_task is not null)
      try { await _task; } catch (OperationCanceledException) { }
  }

  // Disposed twice -- as the singleton and as the hosted service its factory returned -- and
  // after the host's StopAsync has already ended the loop. Cancelling here again threw on the
  // second call and crashed every shutdown; Dispose alone is idempotent.
  public void Dispose() => _cts.Dispose();
}

/// <summary>The I/O side of ClipCleaner, kept behind a small seam so the cleanup loop can be tested.</summary>
internal interface IClipCleanerBackend
{
  Task<IReadOnlyList<ClipCleanupCandidate>> GetCandidatesAsync(
    int minOlderThanSeconds, ClipCleanupCursor? after, int batchSize, CancellationToken ct);
  Task<CameraConfig?> GetCameraConfigAsync(string cameraId, string streamName, CancellationToken ct);
  Task<IAsyncDisposable?> TryLockCameraAsync(string cameraId, CancellationToken ct);
  Task<bool> HasActiveRetentionWindowAsync(string cameraId, CancellationToken ct);
  Task<bool> IsClipUnretainedAsync(Guid clipUid, CancellationToken ct);
  string? GetStorageRootPath(string storageId);
  Task<bool> TryRemoveAsync(ClipCleanupCandidate clip, string basePath, CancellationToken ct);
}

internal sealed class ClipCleanerBackend(
  ClipStorage storage,
  CameraConfigCache configCache,
  StorageListCache storageListCache,
  ClipRemover remover) : IClipCleanerBackend
{
  public async Task<IReadOnlyList<ClipCleanupCandidate>> GetCandidatesAsync(
    int minOlderThanSeconds, ClipCleanupCursor? after, int batchSize, CancellationToken ct) =>
    (await storage.GetUnretainedCandidatesAsync(minOlderThanSeconds, after, batchSize, ct))
      .Select(c => new ClipCleanupCandidate(c.ClipUid, c.FilePath, c.CameraId, c.StreamName, c.StorageId, c.EndTs, c.StartTs))
      .ToList();

  public Task<CameraConfig?> GetCameraConfigAsync(string cameraId, string streamName, CancellationToken ct) =>
    configCache.GetAsync(cameraId, ct, streamName);

  public Task<IAsyncDisposable?> TryLockCameraAsync(string cameraId, CancellationToken ct) =>
    storage.TryAcquireCameraCleanupLockAsync(cameraId, ct);

  public Task<bool> HasActiveRetentionWindowAsync(string cameraId, CancellationToken ct) =>
    storage.HasActiveRetentionWindowAsync(cameraId, ct);

  public Task<bool> IsClipUnretainedAsync(Guid clipUid, CancellationToken ct) =>
    storage.IsClipUnretainedAsync(clipUid, ct);

  public string? GetStorageRootPath(string storageId) =>
    storageListCache.TryGetRootPath(storageId);

  public Task<bool> TryRemoveAsync(ClipCleanupCandidate clip, string basePath, CancellationToken ct) =>
    remover.TryRemoveAsync(
      clip.ClipUid, clip.CameraId, basePath, clip.FilePath, clip.EndTs, retained: false, ct,
      unretainedOnly: true);
}
