namespace VmsFs;

/// <summary>
/// Removes a clip's files and then its row — the one way both ClipCleaner and StorageSpaceCleaner
/// delete a clip. Idempotent: a file that is already gone counts as deleted, and the row is kept
/// until no associated file remains, so a partial deletion is retried on the next pass instead of
/// leaving orphaned sidecars behind.
/// </summary>
public sealed class ClipRemover(
  ClipStorage storage,
  FsActivityLog activityLog,
  ILogger<ClipRemover> logger)
{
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
    CancellationToken ct)
  {
    if (!TryDeleteAssociatedFiles(basePath, relativeFilePath))
      return false;

    var rowDeleted = await storage.DeleteClipRecordAsync(clipUid, ct);
    if (!rowDeleted)
      return true; // another cleaner got there first; the files are gone either way

    activityLog.Record(new FsActivityEntry(
      clipUid, relativeFilePath, cameraId, "", retained, 0, DateTime.UtcNow, "deleted", endTs));
    logger.LogInformation("Clip deleted: camera='{CameraId}' file='{FilePath}'", cameraId, relativeFilePath);
    return true;
  }

  // Deletes the video file and every sidecar file sharing the same base name
  // (e.g. .idx, .jpg, .meta) in the same directory. Missing files and directories count as done:
  // a partial deletion from an earlier pass leaves its remaining sidecars here, still matched by
  // the same pattern, and the row stays until all of them are gone.
  private bool TryDeleteAssociatedFiles(string basePath, string relativeFilePath)
  {
    string fullPath;
    try
    {
      fullPath = Path.GetFullPath(Path.Combine(basePath, relativeFilePath));
    }
    catch (Exception ex)
    {
      logger.LogWarning(ex, "ClipRemover: invalid clip path '{BasePath}/{FilePath}'", basePath, relativeFilePath);
      return false;
    }

    var dir = Path.GetDirectoryName(fullPath);
    var nameWithoutExt = Path.GetFileNameWithoutExtension(fullPath);

    if (string.IsNullOrEmpty(dir) || string.IsNullOrEmpty(nameWithoutExt))
      return true;

    if (!Directory.Exists(dir))
      return true;

    string[] files;
    try
    {
      files = Directory.GetFiles(dir, nameWithoutExt + ".*");
    }
    catch (Exception ex)
    {
      logger.LogWarning(ex, "ClipRemover: cannot list '{Directory}' for '{FilePath}'", dir, relativeFilePath);
      return false;
    }

    var allDeleted = true;
    foreach (var file in files)
    {
      try
      {
        File.Delete(file);
      }
      catch (Exception ex)
      {
        logger.LogWarning(ex, "ClipRemover: cannot delete '{File}'", file);
        allDeleted = false;
      }
    }

    return allDeleted;
  }
}
