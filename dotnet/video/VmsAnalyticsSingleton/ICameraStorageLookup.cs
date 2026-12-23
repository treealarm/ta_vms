namespace VmsAnalyticsSingleton;

/// <summary>
/// Resolves a camera's primary storage and a storage id's current root — narrowed from
/// <see cref="CameraStorageResolver"/> so the crop writer can be driven by a fake in unit tests.
/// </summary>
public interface ICameraStorageLookup : IStorageRootResolver
{
  Task<CameraStorage?> GetPrimaryAsync(string cameraId, CancellationToken ct);
}
