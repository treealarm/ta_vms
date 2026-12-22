using Vms.Cfg;

namespace VmsFs;

/// <summary>
/// Keeps each storage's volume above its reserved_bytes floor by deleting that storage's oldest
/// finished clips. Separate from ClipCleaner: that one enforces per-clip retention, this one
/// enforces free space, and in continuous recording — where every clip is retained — only this
/// one ever deletes anything.
/// </summary>
public sealed class StorageSpaceCleaner : IHostedService, IDisposable
{
  internal const int BatchSize = 100;
  private static readonly TimeSpan Interval = TimeSpan.FromSeconds(10);
  // Same conservative lower bound as ClipCleaner: only clips closed longer ago than this are
  // candidates, so a segment still being written or just closed is never touched.
  private static readonly TimeSpan ClosedGrace = TimeSpan.FromSeconds(60);
  private static readonly TimeSpan WarnInterval = TimeSpan.FromMinutes(1);

  private readonly ISpaceCleanerBackend _backend;
  private readonly ILogger<StorageSpaceCleaner> _logger;
  private readonly Dictionary<string, DateTime> _storageWarnedAt = new();
  private readonly Dictionary<string, DateTime> _shortfallWarnedAt = new();

  // Until the node is known every camera looks like one of ours. The two VmsFs instances share one
  // database, so deleting then would remove clips over the other node's filesystem. SetScope
  // (even with null, when there is no APP_ID and hence a single instance) opens the gate.
  private volatile bool _scopeReady;

  public string? OwnServerId { get; private set; }

  public StorageSpaceCleaner(
    ClipStorage clips,
    StorageListCache storageListCache,
    CameraSetupCache setupCache,
    ClipRemover remover,
    ILogger<StorageSpaceCleaner> logger)
    : this(new ClipSpaceCleanerBackend(clips, storageListCache, setupCache, remover), logger)
  {
  }

  internal StorageSpaceCleaner(ISpaceCleanerBackend backend, ILogger<StorageSpaceCleaner> logger)
  {
    _backend = backend;
    _logger = logger;
  }

  /// <summary>
  /// Declares which node this instance serves; cleanup does not delete anything until it is
  /// called. Pass null when the deployment has no APP_ID and there is only one FS instance.
  /// </summary>
  public void SetScope(string? serverId)
  {
    OwnServerId = serverId;
    _scopeReady = true;
  }

  private readonly CancellationTokenSource _cts = new();
  private Task? _task;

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
      _logger.LogError(ex, "StorageSpaceCleaner fatal error");
    }
  }

  internal async Task CleanupAsync(CancellationToken ct)
  {
    if (!_scopeReady)
      return;

    try
    {
      var storages = await _backend.GetStoragesAsync(ct);
      foreach (var storage in storages)
      {
        if (ct.IsCancellationRequested) return;
        if (storage.Disabled || storage.ReservedBytes == 0) continue;
        await CleanStorageAsync(storage, ct);
      }
    }
    catch (Exception ex) when (!ct.IsCancellationRequested)
    {
      _logger.LogError(ex, "StorageSpaceCleaner cleanup cycle error");
    }
  }

  private async Task CleanStorageAsync(Storage storage, CancellationToken ct)
  {
    if (string.IsNullOrWhiteSpace(storage.RootPath) || !Directory.Exists(storage.RootPath))
    {
      WarnStorageSkipped(storage, "root path is missing or unavailable");
      return;
    }

    if (!_backend.TryGetFreeBytes(storage.RootPath, out var freeBefore))
    {
      WarnStorageSkipped(storage, "free space is unavailable");
      return;
    }

    if (freeBefore >= storage.ReservedBytes)
      return;

    // One pass per storage across every VmsFs instance sharing this database: a second instance
    // skips a storage that is already being cleaned instead of racing it for the same clips.
    await using var storageLock = await _backend.TryLockStorageAsync(storage.StorageId, ct);
    if (storageLock is null)
      return;

    // Re-read under the lock: the previous holder may have freed enough space just before
    // releasing it, and there is no point scanning candidates then.
    if (!_backend.TryGetFreeBytes(storage.RootPath, out freeBefore))
    {
      WarnStorageSkipped(storage, "free space is unavailable");
      return;
    }

    if (freeBefore >= storage.ReservedBytes)
      return;

    var closedBefore = DateTime.UtcNow - ClosedGrace;
    // Camera ownership is asked at most once per camera in this pass; otherwise a 100k-camera
    // storage would issue one extra query per clip. Retention windows are NOT cached: a new alarm
    // can open one mid-pass, so each clip is checked under its camera lock before removal.
    var cameraOwnership = new Dictionary<string, bool>(StringComparer.Ordinal);
    var freeAfter = await EvictAsync(storage, closedBefore, cameraOwnership, freeBefore, ct);
    if (ct.IsCancellationRequested)
      return;

    if (freeAfter is null)
    {
      WarnStorageSkipped(storage, "free space became unavailable during cleanup");
      return;
    }

    if (freeAfter.Value < storage.ReservedBytes)
    {
      WarnShortfall(storage, freeAfter.Value);
      return;
    }

    _shortfallWarnedAt.Remove(storage.StorageId);
  }

  private async Task<ulong?> EvictAsync(
    Storage storage,
    DateTime closedBefore,
    Dictionary<string, bool> cameraOwnership,
    ulong free,
    CancellationToken ct)
  {
    var blockedCameras = new HashSet<string>(StringComparer.Ordinal);
    ClipEvictionCursor? cursor = null;
    while (!ct.IsCancellationRequested && free < storage.ReservedBytes)
    {
      var batch = await _backend.GetCandidatesAsync(
        storage.StorageId, closedBefore, cursor, BatchSize, ct);
      if (batch.Count == 0)
        break;

      foreach (var clip in batch)
      {
        if (ct.IsCancellationRequested || free >= storage.ReservedBytes)
          break;

        // Advance before any check so a skipped or failed row cannot be returned forever.
        cursor = new ClipEvictionCursor(clip.Retained, clip.StartTs, clip.ClipUid);

        if (!cameraOwnership.TryGetValue(clip.CameraId, out var owned))
        {
          owned = await _backend.IsCameraOwnedAsync(clip.CameraId, OwnServerId, ct);
          cameraOwnership[clip.CameraId] = owned;
        }
        if (!owned || blockedCameras.Contains(clip.CameraId))
          continue;

        try
        {
          if (!await TryRemoveUnderCameraLockAsync(storage, clip, blockedCameras, ct))
            continue;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
          throw;
        }
        catch (Exception ex)
        {
          _logger.LogWarning(
            ex,
            "StorageSpaceCleaner: cannot remove clip {ClipUid} camera='{CameraId}' file='{FilePath}'; continuing",
            clip.ClipUid, clip.CameraId, clip.FilePath);
          continue;
        }

        if (!_backend.TryGetFreeBytes(storage.RootPath, out free))
          return null;

        _logger.LogInformation(
          "Clip deleted for free space: storage='{StorageId}' clip={ClipUid} camera='{CameraId}' file='{FilePath}' free={FreeBytes} reserved={ReservedBytes}",
          storage.StorageId, clip.ClipUid, clip.CameraId, clip.FilePath, free, storage.ReservedBytes);
      }
    }

    return free;
  }

  private async Task<bool> TryRemoveUnderCameraLockAsync(
    Storage storage,
    ClipEvictionCandidate clip,
    HashSet<string> blockedCameras,
    CancellationToken ct)
  {
    await using var cameraLock = await _backend.TryLockCameraAsync(clip.CameraId, ct);
    if (cameraLock is null)
    {
      // A retention event or another pass holds this camera. It may stay busy for the rest of
      // this pass; skip it here rather than opening a connection per remaining clip and retry
      // on the next pass.
      blockedCameras.Add(clip.CameraId);
      return false;
    }

    // Re-check under the camera lock. Holding it blocks RetainEvent for this camera until the
    // removal finishes, so a window cannot open between this check and the row deletion.
    if (await _backend.HasActiveRetentionWindowAsync(clip.CameraId, ct))
    {
      blockedCameras.Add(clip.CameraId);
      return false;
    }

    return await _backend.RemoveClipAsync(storage, clip, ct);
  }

  private void WarnStorageSkipped(Storage storage, string reason)
  {
    var now = DateTime.UtcNow;
    if (_storageWarnedAt.TryGetValue(storage.StorageId, out var last) && now - last < WarnInterval)
      return;
    _storageWarnedAt[storage.StorageId] = now;
    _logger.LogWarning(
      "StorageSpaceCleaner: skipping storage '{StorageId}' ({RootPath}): {Reason}",
      storage.StorageId, storage.RootPath, reason);
  }

  private void WarnShortfall(Storage storage, ulong freeBytes)
  {
    var now = DateTime.UtcNow;
    if (_shortfallWarnedAt.TryGetValue(storage.StorageId, out var last) && now - last < WarnInterval)
      return;
    _shortfallWarnedAt[storage.StorageId] = now;
    _logger.LogWarning(
      "StorageSpaceCleaner: storage '{StorageId}' still has no eligible clips to free space: free={FreeBytes} reserved={ReservedBytes}",
      storage.StorageId, freeBytes, storage.ReservedBytes);
  }

  public async Task StopAsync(CancellationToken _)
  {
    _cts.Cancel();
    if (_task is not null)
      try { await _task; } catch (OperationCanceledException) { }
  }

  // Same disposal contract as ClipCleaner: disposed twice, after the loop already stopped, so
  // Dispose only releases the token source.
  public void Dispose() => _cts.Dispose();
}

/// <summary>
/// The I/O side of StorageSpaceCleaner, kept behind a small seam so the eviction loop can be
/// tested without a database, gRPC or a real filesystem volume.
/// </summary>
internal interface ISpaceCleanerBackend
{
  Task<IReadOnlyList<Storage>> GetStoragesAsync(CancellationToken ct);
  bool TryGetFreeBytes(string rootPath, out ulong freeBytes);
  Task<IAsyncDisposable?> TryLockStorageAsync(string storageId, CancellationToken ct);
  Task<List<ClipEvictionCandidate>> GetCandidatesAsync(
    string storageId,
    DateTime closedBefore,
    ClipEvictionCursor? after,
    int batchSize,
    CancellationToken ct);
  Task<bool> IsCameraOwnedAsync(string cameraId, string? ownServerId, CancellationToken ct);
  Task<IAsyncDisposable?> TryLockCameraAsync(string cameraId, CancellationToken ct);
  Task<bool> HasActiveRetentionWindowAsync(string cameraId, CancellationToken ct);
  Task<bool> RemoveClipAsync(Storage storage, ClipEvictionCandidate clip, CancellationToken ct);
}

internal sealed class ClipSpaceCleanerBackend(
  ClipStorage clips,
  StorageListCache storageListCache,
  CameraSetupCache setupCache,
  ClipRemover remover) : ISpaceCleanerBackend
{
  public Task<IReadOnlyList<Storage>> GetStoragesAsync(CancellationToken ct) =>
    storageListCache.GetAsync(ct);

  public bool TryGetFreeBytes(string rootPath, out ulong freeBytes) =>
    FreeSpaceProbe.TryGetAvailableBytes(rootPath, out freeBytes);

  public Task<IAsyncDisposable?> TryLockStorageAsync(string storageId, CancellationToken ct) =>
    clips.TryAcquireStorageCleanupLockAsync(storageId, ct);

  public Task<List<ClipEvictionCandidate>> GetCandidatesAsync(
    string storageId,
    DateTime closedBefore,
    ClipEvictionCursor? after,
    int batchSize,
    CancellationToken ct) =>
    clips.GetSpaceEvictionCandidatesAsync(storageId, closedBefore, after, batchSize, ct);

  public async Task<bool> IsCameraOwnedAsync(string cameraId, string? ownServerId, CancellationToken ct)
  {
    var setup = await setupCache.GetAsync(cameraId, ct);
    if (setup is null)
      return false;
    return ownServerId is null || setup.ServerId == ownServerId;
  }

  public Task<IAsyncDisposable?> TryLockCameraAsync(string cameraId, CancellationToken ct) =>
    clips.TryAcquireCameraCleanupLockAsync(cameraId, ct);

  public Task<bool> HasActiveRetentionWindowAsync(string cameraId, CancellationToken ct) =>
    clips.HasActiveRetentionWindowAsync(cameraId, ct);

  public Task<bool> RemoveClipAsync(Storage storage, ClipEvictionCandidate clip, CancellationToken ct) =>
    remover.TryRemoveAsync(
      clip.ClipUid, clip.CameraId, storage.RootPath, clip.FilePath, clip.EndTs, clip.Retained, ct);
}
