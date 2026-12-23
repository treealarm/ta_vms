using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Pgvector;

namespace VmsAnalytics.Tests;

internal sealed class AnalyticsTestDb : IDbContextFactory<AnalyticsDbContext>
{
  private readonly DbContextOptions<AnalyticsDbContext> _options;

  public AnalyticsTestDb()
  {
    _options = new DbContextOptionsBuilder<AnalyticsDbContext>()
      .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
      .Options;
  }

  public AnalyticsDbContext CreateDbContext() => new(_options);

  public Task<AnalyticsDbContext> CreateDbContextAsync(CancellationToken ct = default) =>
    Task.FromResult(CreateDbContext());
}

internal sealed class FakeStorageRoots : IStorageRootResolver
{
  public Dictionary<string, string?> Roots { get; } = new(StringComparer.Ordinal);

  public Task<string?> GetRootPathAsync(string storageId, CancellationToken ct) =>
    Task.FromResult(Roots.TryGetValue(storageId, out var root) ? root : null);
}

internal sealed class FakeWatchStop : IAnalyticsWatchStop
{
  private int _refreshCalls;
  private int _stopRemainingCalls;

  public HashSet<string> Watching { get; } = new(StringComparer.Ordinal);
  public bool StopOnRefresh { get; set; }
  public int RefreshCalls => Volatile.Read(ref _refreshCalls);
  public int StopRemainingCalls => Volatile.Read(ref _stopRemainingCalls);

  public bool IsWatching(string cameraId)
  {
    lock (Watching)
      return Watching.Contains(cameraId);
  }

  public Task RefreshAndReconcileAsync(CancellationToken ct)
  {
    Interlocked.Increment(ref _refreshCalls);
    if (StopOnRefresh)
    {
      lock (Watching)
        Watching.Clear();
    }
    return Task.CompletedTask;
  }

  public Task StopRemainingWatchAsync(string cameraId, CancellationToken ct)
  {
    Interlocked.Increment(ref _stopRemainingCalls);
    return Task.CompletedTask;
  }
}

// Wraps the real file cleanup so a test can make a specific path fail on any platform, and can
// hold both callers at the deletion point to exercise the concurrent case deterministically.
internal sealed class ControlledCropFileCleanup(ICropFileCleanup inner, int? barrierParties = null)
  : ICropFileCleanup
{
  private int _arrived;
  private int _failures;
  private readonly TaskCompletionSource _barrier =
    new(TaskCreationOptions.RunContinuationsAsynchronously);

  public Func<string, bool>? ShouldFail { get; set; }
  public int FailureCount => Volatile.Read(ref _failures);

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
    if (barrierParties is not null)
    {
      if (Interlocked.Increment(ref _arrived) >= barrierParties.Value)
        _barrier.TrySetResult();
      await _barrier.Task.WaitAsync(ct);
    }

    if (cropPath is not null)
    {
      var root = await inner.ResolveRootAsync(
        rowId, storageId, resolver, logger, caller, ct, rootCache);
      if (root is not null && ShouldFail?.Invoke(Path.Combine(root, cropPath)) == true)
      {
        Interlocked.Increment(ref _failures);
        return new CropDeleteOutcome(false, false, 0);
      }
    }

    return await inner.TryDeleteAsync(
      rowId, storageId, cropPath, resolver, logger, caller, ct, rootCache);
  }

  public Task<string?> ResolveRootAsync(
    long rowId,
    string? storageId,
    IStorageRootResolver resolver,
    ILogger logger,
    string caller,
    CancellationToken ct,
    Dictionary<string, string?>? rootCache = null) =>
    inner.ResolveRootAsync(rowId, storageId, resolver, logger, caller, ct, rootCache);

  public long SizeOrZero(string path) => inner.SizeOrZero(path);

  public CropDeleteOutcome DeletePath(long rowId, string path, ILogger logger, string caller)
  {
    if (ShouldFail?.Invoke(path) == true)
    {
      Interlocked.Increment(ref _failures);
      return new CropDeleteOutcome(false, false, 0);
    }
    return inner.DeletePath(rowId, path, logger, caller);
  }
}

internal sealed class TempDirectory : IDisposable
{
  public string FullPath { get; } = Path.Combine(
    Path.GetTempPath(), "vms-analytics-tests", Guid.NewGuid().ToString("N"));

  public TempDirectory() => Directory.CreateDirectory(FullPath);

  public void Dispose()
  {
    try
    {
      Directory.Delete(FullPath, recursive: true);
    }
    catch
    {
      // Best-effort temp cleanup.
    }
  }
}

internal static class DetectionSeed
{
  public static async Task<long> AddAsync(
    AnalyticsTestDb db,
    string cameraId,
    string? storageId = null,
    string? cropPath = null,
    bool withEmbedding = false,
    DateTime? detectedAt = null,
    string serverId = TestDetection.ServerId)
  {
    await using var context = db.CreateDbContext();
    var row = new DbDetection
    {
      Uid = Guid.NewGuid(),
      CameraId = cameraId,
      ServerId = serverId,
      TrackId = 1,
      Kind = "person",
      Confidence = 0.9f,
      DetectedAt = DateTime.SpecifyKind(detectedAt ?? DateTime.UtcNow, DateTimeKind.Utc),
      EventId = "event",
      EventUuid = Guid.NewGuid(),
      ObjectId = "obj-1",
      StorageId = storageId,
      CropPath = cropPath,
    };
    context.Detections.Add(row);
    await context.SaveChangesAsync();

    if (withEmbedding)
    {
      context.DetectionEmbeddings.Add(new DbDetectionEmbedding
      {
        DetectionId = row.Id,
        Kind = row.Kind,
        CameraId = row.CameraId,
        DetectedAt = row.DetectedAt,
        Dim = 2,
        Embedding = new Vector(new float[] { 1f, 0f }),
        Model = "model",
      });
      await context.SaveChangesAsync();
    }

    return row.Id;
  }

  public static string WriteCrop(string root, string cameraId, string fileName, byte[]? bytes = null)
  {
    var relative = string.Join('/', "crops", cameraId, fileName);
    var fullPath = Path.Combine(root, relative);
    Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
    File.WriteAllBytes(fullPath, bytes ?? [1, 2, 3]);
    return relative;
  }
}
