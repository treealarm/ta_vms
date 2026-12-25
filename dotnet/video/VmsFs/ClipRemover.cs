namespace VmsFs;

/// <summary>
/// Removes a clip's files and then its row — the one way both ClipCleaner and StorageSpaceCleaner
/// delete a clip. Idempotent: a file that is already gone counts as deleted, and the row is kept
/// until no associated file remains, so a partial deletion is retried on the next pass instead of
/// leaving orphaned sidecars behind.
/// </summary>
public sealed class ClipRemover
{
  private readonly ClipStorage _storage;
  private readonly FsActivityLog _activityLog;
  private readonly ILogger<ClipRemover> _logger;
  private readonly IClipFileOperations _fileOperations;

  public ClipRemover(ClipStorage storage, FsActivityLog activityLog, ILogger<ClipRemover> logger)
    : this(storage, activityLog, logger, PhysicalClipFileOperations.Instance)
  {
  }

  internal ClipRemover(
    ClipStorage storage,
    FsActivityLog activityLog,
    ILogger<ClipRemover> logger,
    IClipFileOperations fileOperations)
  {
    _storage = storage;
    _activityLog = activityLog;
    _logger = logger;
    _fileOperations = fileOperations;
  }

  /// <returns>
  /// True when the clip's files and row are gone (including when another cleaner removed the row
  /// first); false when any file could not be deleted and the row was kept for a retry.
  /// </returns>
  public async Task<bool> TryRemoveAsync(
    Guid clipUid,
    string cameraId,
    string basePath,
    string relativeFilePath,
    DateTime? endTs,
    bool retained,
    CancellationToken ct,
    bool unretainedOnly = false)
  {
    // The caller holds the camera cleanup lock, so RetainEvent cannot flip the row while files
    // are deleted. Re-check before touching the disk: the candidate was read before that lock.
    if (unretainedOnly && !await _storage.IsClipUnretainedAsync(clipUid, ct))
      return false;

    if (!TryDeleteAssociatedFiles(basePath, relativeFilePath))
      return false;

    var rowDeleted = await _storage.DeleteClipRecordAsync(clipUid, ct, unretainedOnly);
    if (!rowDeleted)
      return true; // another cleaner got there first; the files are gone either way

    _activityLog.Record(new FsActivityEntry(
      clipUid, relativeFilePath, cameraId, "", retained, 0, DateTime.UtcNow, "deleted", endTs));
    _logger.LogInformation("Clip deleted: camera='{CameraId}' file='{FilePath}'", cameraId, relativeFilePath);
    return true;
  }

  // Deletes the video file and every sidecar file sharing the same base name
  // (e.g. .idx, .jpg, .meta) in the same directory. A missing directory counts as done: a partial
  // deletion from an earlier pass leaves its remaining sidecars here, still matched by the same
  // pattern, and the row stays until all of them are gone. A directory that exists but cannot be
  // listed or modified is not missing — the row must survive so the retry can find the files.
  private bool TryDeleteAssociatedFiles(string basePath, string relativeFilePath)
  {
    string fullPath;
    try
    {
      fullPath = Path.GetFullPath(Path.Combine(basePath, relativeFilePath));
    }
    catch (Exception ex)
    {
      _logger.LogWarning(ex, "ClipRemover: invalid clip path '{BasePath}/{FilePath}'", basePath, relativeFilePath);
      return false;
    }

    var dir = Path.GetDirectoryName(fullPath);
    var nameWithoutExt = Path.GetFileNameWithoutExtension(fullPath);

    if (string.IsNullOrEmpty(dir) || string.IsNullOrEmpty(nameWithoutExt))
      return true;

    string[] files;
    try
    {
      files = _fileOperations.GetFiles(dir, nameWithoutExt + ".*");
    }
    catch (DirectoryNotFoundException)
    {
      // The directory is genuinely absent (for example, storage removed externally): nothing
      // remains to delete there.
      return true;
    }
    catch (Exception ex)
    {
      // Directory.Exists cannot tell an absent directory from an unreadable one, so only the
      // list operation's own DirectoryNotFoundException counts as "already gone".
      _logger.LogWarning(ex, "ClipRemover: cannot list '{Directory}' for '{FilePath}'", dir, relativeFilePath);
      return false;
    }

    var allDeleted = true;
    foreach (var file in files)
    {
      try
      {
        _fileOperations.Delete(file);
      }
      catch (Exception ex)
      {
        _logger.LogWarning(ex, "ClipRemover: cannot delete '{File}'", file);
        allDeleted = false;
      }
    }

    return allDeleted;
  }
}

/// <summary>
/// The filesystem calls ClipRemover needs, behind a seam so a deletion failure can be tested
/// without depending on the host's filesystem permissions.
/// </summary>
internal interface IClipFileOperations
{
  string[] GetFiles(string directory, string searchPattern);
  void Delete(string path);
}

internal sealed class PhysicalClipFileOperations : IClipFileOperations
{
  public static readonly PhysicalClipFileOperations Instance = new();

  public string[] GetFiles(string directory, string searchPattern) =>
    Directory.GetFiles(directory, searchPattern);

  public void Delete(string path) => File.Delete(path);
}
