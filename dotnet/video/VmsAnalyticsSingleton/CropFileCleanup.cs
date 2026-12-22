namespace VmsAnalyticsSingleton;

public readonly record struct CropDeleteOutcome(bool Success, bool Deleted, long FreedBytes);

/// <summary>
/// The file-system half of crop cleanup, narrow enough to be faked in tests that need a delete to
/// fail deterministically on any platform.
/// </summary>
public interface ICropFileCleanup
{
  Task<CropDeleteOutcome> TryDeleteAsync(
    long rowId,
    string? storageId,
    string? cropPath,
    IStorageRootResolver resolver,
    ILogger logger,
    string caller,
    CancellationToken ct,
    Dictionary<string, string?>? rootCache = null);

  Task<string?> ResolveRootAsync(
    long rowId,
    string? storageId,
    IStorageRootResolver resolver,
    ILogger logger,
    string caller,
    CancellationToken ct,
    Dictionary<string, string?>? rootCache = null);

  long SizeOrZero(string path);

  CropDeleteOutcome DeletePath(long rowId, string path, ILogger logger, string caller);
}

// Shared rule for removing a detection's crop from its storage volume. Both CropJanitor and the
// device-history purge use it: a row may be removed or have its crop fields cleared only when the
// file was deleted or was already absent. A root that cannot be resolved (VmsCfg down, storage
// removed) or a failed delete is a failure and keeps the row for the next attempt.
public sealed class CropFileCleanup : ICropFileCleanup
{
  public async Task<CropDeleteOutcome> TryDeleteAsync(
    long rowId,
    string? storageId,
    string? cropPath,
    IStorageRootResolver resolver,
    ILogger logger,
    string caller,
    CancellationToken ct,
    Dictionary<string, string?>? rootCache = null)
  {
    if (cropPath is null)
      return new CropDeleteOutcome(true, false, 0);

    var root = await ResolveRootAsync(
      rowId, storageId, resolver, logger, caller, ct, rootCache);
    if (root is null)
      return new CropDeleteOutcome(false, false, 0);

    return DeletePath(rowId, Path.Combine(root, cropPath), logger, caller);
  }

  public async Task<string?> ResolveRootAsync(
    long rowId,
    string? storageId,
    IStorageRootResolver resolver,
    ILogger logger,
    string caller,
    CancellationToken ct,
    Dictionary<string, string?>? rootCache = null)
  {
    if (storageId is null)
    {
      logger.LogWarning(
        "{Caller}: detection {RowId} has a crop path but no storage id; keeping it for later",
        caller, rowId);
      return null;
    }

    if (rootCache is not null && rootCache.TryGetValue(storageId, out var cached))
      return cached;

    var root = await resolver.GetRootPathAsync(storageId, ct);
    if (rootCache is not null)
      rootCache[storageId] = root;

    if (root is null)
    {
      logger.LogWarning(
        "{Caller}: storage root for '{StorageId}' is unavailable; keeping detection {RowId} for later",
        caller, storageId, rowId);
    }
    return root;
  }

  public long SizeOrZero(string path)
  {
    try
    {
      return File.Exists(path) ? new FileInfo(path).Length : 0;
    }
    catch
    {
      return 0;
    }
  }

  public CropDeleteOutcome DeletePath(
    long rowId, string path, ILogger logger, string caller)
  {
    try
    {
      if (!File.Exists(path))
        return new CropDeleteOutcome(true, false, 0);

      var size = new FileInfo(path).Length;
      File.Delete(path);
      PruneEmptyDirs(Path.GetDirectoryName(path));
      return new CropDeleteOutcome(true, true, size);
    }
    catch (FileNotFoundException)
    {
      return new CropDeleteOutcome(true, false, 0);
    }
    catch (DirectoryNotFoundException)
    {
      return new CropDeleteOutcome(true, false, 0);
    }
    catch (Exception ex)
    {
      logger.LogWarning(
        ex, "{Caller}: failed to delete crop file '{Path}'; keeping detection {RowId} for later",
        caller, path, rowId);
      return new CropDeleteOutcome(false, false, 0);
    }
  }

  // Walks up from a dated leaf dir (crops/{camera}/{yyyy/MM/dd/HH}) removing empty levels, but
  // never above the "crops" segment itself.
  public static void PruneEmptyDirs(string? dir)
  {
    while (dir is not null
           && Path.GetFileName(dir) != "crops"
           && Directory.Exists(dir)
           && !Directory.EnumerateFileSystemEntries(dir).Any())
    {
      try { Directory.Delete(dir); } catch { return; }
      dir = Path.GetDirectoryName(dir);
    }
  }
}
