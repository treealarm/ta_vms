using VmsLog;

namespace VmsFs;

/// <summary>
/// Resolves this FS instance's node pair once, after VmsCfg lists it. A single FS without APP_ID
/// has no node and therefore no configuration confirmation to send.
/// </summary>
public sealed class VmsFsNodePairing
{
  private readonly TaskCompletionSource<string?> _serverId =
    new(TaskCreationOptions.RunContinuationsAsynchronously);

  public void Publish(string? serverId) =>
    _serverId.TrySetResult(string.IsNullOrWhiteSpace(serverId) ? null : serverId);

  public Task<string?> GetServerIdAsync(CancellationToken ct) => _serverId.Task.WaitAsync(ct);
}

/// <summary>
/// One reconciliation group for the whole VmsFs process: any configuration signal drops every
/// cache this service keeps and confirms the applied generation once the cache snapshot is
/// coherent with one generation. The caches are lazy, so invalidation makes each next read pull
/// the applied configuration; an unavailable local VmsCfg still drops the caches and retries
/// confirmation on the next signal or fallback.
/// </summary>
public sealed class VmsFsNodeConfigReconcile(
  CameraConfigCache configCache,
  CameraSetupCache setupCache,
  StorageListCache storageListCache,
  CameraStorageCache storageCache,
  NodeConfigConsumerTracker tracker,
  NodeCameraAssignmentStopReporter? assignmentStops = null,
  NodeDevicePurgeStopReporter? devicePurgeStops = null)
{
  public void InvalidateAll()
  {
    configCache.InvalidateAll();
    setupCache.InvalidateAll();
    storageListCache.Invalidate();
    storageCache.InvalidateAll();
  }

  public async Task<bool> ReconcileAsync(CancellationToken ct)
  {
    var confirmed = await tracker.ReconcileAsync(_ =>
    {
      InvalidateAll();
      return Task.FromResult<string?>(null);
    }, ct);
    if (!confirmed)
      InvalidateAll();
    else
    {
      if (assignmentStops is not null)
        await assignmentStops.ConfirmPendingAsync(ct);
      if (devicePurgeStops is not null)
        await devicePurgeStops.ConfirmPendingAsync(ct);
    }
    return confirmed;
  }
}
