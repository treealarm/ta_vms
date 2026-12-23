using System.Globalization;

namespace VmsAnalyticsSingleton;

/// <summary>Where a crop is written: storage id and path relative to that storage's root.</summary>
public sealed record CropWriteTarget(string StorageId, string RelativePath);

/// <summary>
/// Writes a detection's crop onto the camera's storage volume. An interface so the save service's
/// retry path can be tested with a fake.
/// </summary>
public interface IDetectionCropWriter
{
  /// <summary>
  /// Resolves the camera's primary storage and the deterministic relative path for
  /// <paramref name="key"/>; null when the camera has no storage assigned.
  /// </summary>
  Task<CropWriteTarget?> PlanAsync(
    string cameraId, DetectionDeliveryKey key, CancellationToken ct);

  /// <summary>
  /// Writes the JPEG to <paramref name="relativePath"/> via a temporary sibling and an atomic
  /// rename. Returns false on failure (the temporary file is removed best-effort).
  /// </summary>
  Task<bool> WriteAsync(
    string storageId, string relativePath, byte[] jpeg, CancellationToken ct);
}

public sealed class DetectionCropWriter(
  ICameraStorageLookup storages, ILogger<DetectionCropWriter> logger) : IDetectionCropWriter
{
  public async Task<CropWriteTarget?> PlanAsync(
    string cameraId, DetectionDeliveryKey key, CancellationToken ct)
  {
    var storage = await storages.GetPrimaryAsync(cameraId, ct);
    if (storage is null)
    {
      logger.LogWarning(
        "Camera '{CameraId}' has no storage assigned — detection crop not saved", cameraId);
      return null;
    }
    return new CropWriteTarget(storage.StorageId, BuildRelativePath(key));
  }

  public async Task<bool> WriteAsync(
    string storageId, string relativePath, byte[] jpeg, CancellationToken ct)
  {
    var root = await storages.GetRootPathAsync(storageId, ct);
    if (root is null)
    {
      logger.LogWarning(
        "Storage root for '{StorageId}' is unavailable — detection crop not saved", storageId);
      return false;
    }

    var fullPath = Path.Combine(root, relativePath);
    var tempPath = fullPath + ".tmp";
    try
    {
      Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
      await File.WriteAllBytesAsync(tempPath, jpeg, ct);
      File.Move(tempPath, fullPath, overwrite: true);
      return true;
    }
    catch (OperationCanceledException) when (ct.IsCancellationRequested)
    {
      TryDeleteFile(tempPath);
      TryDeleteFile(fullPath);
      throw;
    }
    catch (Exception ex)
    {
      // The caller records "no crop" on failure, so a final file left by an earlier attempt
      // must not survive as an orphan either.
      TryDeleteFile(tempPath);
      TryDeleteFile(fullPath);
      logger.LogWarning(ex, "Failed to write detection crop '{Path}'", fullPath);
      return false;
    }
  }

  /// <summary>
  /// Deterministic path from the delivery key: a retry always targets the same file, and kind is
  /// part of the name because face/plate detections share their parent's track_id.
  /// </summary>
  public static string BuildRelativePath(DetectionDeliveryKey key)
  {
    // Invariant culture is load-bearing: in custom DateTime formats '/' is the culture's date
    // separator placeholder, so without it the directory layout would vary per host locale.
    var directory = key.DetectedAtUtc.ToString("yyyy/MM/dd/HH", CultureInfo.InvariantCulture);
    var timestamp = key.DetectedAtUtc.ToString("yyyyMMddTHHmmssffffff", CultureInfo.InvariantCulture);
    return string.Join('/',
      "crops", key.CameraId, directory, $"{key.TrackId}_{key.Kind}_{timestamp}.jpg");
  }

  private void TryDeleteFile(string path)
  {
    try
    {
      if (File.Exists(path))
        File.Delete(path);
    }
    catch (Exception ex)
    {
      logger.LogDebug(ex, "Could not remove crop file '{Path}' after a failed write", path);
    }
  }
}
