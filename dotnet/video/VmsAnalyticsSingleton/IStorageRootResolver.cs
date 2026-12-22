namespace VmsAnalyticsSingleton;

/// <summary>
/// Resolves a storage id to its current root path. Narrowed from
/// <see cref="CameraStorageResolver"/> so crop cleanup can be driven by a fake in tests.
/// </summary>
public interface IStorageRootResolver
{
  Task<string?> GetRootPathAsync(string storageId, CancellationToken ct);
}
