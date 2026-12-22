namespace VmsFs;

/// <summary>
/// Reads the free and total space of the volume holding a path. Shared by the directory browser
/// and the storage-space cleaner so both ask the filesystem the same question.
/// </summary>
public static class FreeSpaceProbe
{
  /// <summary>
  /// On Unix any path resolves to the volume holding it (statvfs); on Windows DriveInfo only
  /// accepts a root, and a UNC path has none it will take — hence false there.
  /// </summary>
  public static bool TryGetSpace(string path, out ulong availableBytes, out ulong totalBytes)
  {
    try
    {
      var drive = new DriveInfo(OperatingSystem.IsWindows() ? Path.GetPathRoot(path) ?? path : path);
      availableBytes = (ulong)Math.Max(0, drive.AvailableFreeSpace);
      totalBytes = (ulong)Math.Max(0, drive.TotalSize);
      return true;
    }
    catch (Exception)
    {
      availableBytes = 0;
      totalBytes = 0;
      return false;
    }
  }

  public static bool TryGetAvailableBytes(string path, out ulong availableBytes) =>
    TryGetSpace(path, out availableBytes, out _);
}
