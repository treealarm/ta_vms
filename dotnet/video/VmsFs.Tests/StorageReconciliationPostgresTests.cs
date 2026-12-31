using Dapr.Client;
using Grpc.Core;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Vms.Cfg;
using VmsDb;
using VmsFs;

namespace VmsFs.Tests;

/// <summary>
/// Startup archive reconciliation against a real PostgreSQL and real directories: unindexed clip
/// files, unclosed segment rows, missing clip files, a missing volume and the ingest outbox tail
/// are all reported, and cleanup stays blocked until the scan completes.
/// </summary>
public sealed class StorageReconciliationPostgresTests
{
  private static readonly string? Dsn = Environment.GetEnvironmentVariable("VMS_FS_TEST_DSN");
  private const string ClipExtension = ".mp4";
  private const string OutboxName = StorageReconciliation.OutboxFileName;
  private const string PermanentName = StorageReconciliation.PermanentFailuresFileName;
  private const string OutboxLine = "{\"clip\":{\"file_path\":\"camera-1/segment.mp4\"}}\n";
  private const string UnindexedContent = "orphan";

  [PostgresFact]
  public async Task Reports_missing_and_unindexed_files_unclosed_segments_missing_volume_and_outbox_tail()
  {
    var (source, factory) = await CreateDatabaseAsync();
    await using var _ = source;
    var root = Directory.CreateTempSubdirectory("ta-vfs-reconcile-").FullName;
    try
    {
      var storageId = Guid.NewGuid().ToString();
      var missingStorageId = Guid.NewGuid().ToString();
      var cameraId = Guid.NewGuid().ToString();
      var run = Guid.NewGuid().ToString("N");
      var indexedFile = $"camera-1/{run}/indexed.mp4";
      var unclosedFile = $"camera-1/{run}/unclosed.mp4";
      var missingFile = $"camera-1/{run}/missing.mp4";
      var unindexedRelative = $"camera-1/{run}/orphan.mp4";
      WriteFile(Path.Combine(root, indexedFile), "indexed");
      WriteFile(Path.Combine(root, unclosedFile), "unclosed");
      WriteFile(Path.Combine(root, unindexedRelative), UnindexedContent);
      File.WriteAllText(Path.Combine(root, OutboxName), OutboxLine + OutboxLine);
      File.WriteAllText(Path.Combine(root, PermanentName), OutboxLine);

      var now = DateTime.UtcNow;
      var indexedUid = Guid.NewGuid();
      var unclosedUid = Guid.NewGuid();
      var missingUid = Guid.NewGuid();
      await using (var db = await factory.CreateDbContextAsync())
      {
        db.Clips.AddRange(
          NewClip(indexedUid, storageId, cameraId, indexedFile, now.AddHours(-1), now.AddMinutes(-30)),
          NewClip(unclosedUid, storageId, cameraId, unclosedFile, now.AddMinutes(-10), null),
          NewClip(missingUid, storageId, cameraId, missingFile, now.AddHours(-2), now.AddHours(-1)));
        await db.SaveChangesAsync();
      }

      var storages = new List<Storage>
      {
        new() { StorageId = storageId, RootPath = root, Disabled = false },
        new() { StorageId = missingStorageId, RootPath = Path.Combine(root, "unmounted"), Disabled = false },
      };
      var reconciliation = new StorageReconciliation(
        _ => Task.FromResult<IReadOnlyList<Storage>>(storages), factory,
        NullLogger<StorageReconciliation>.Instance);
      Assert.False(reconciliation.HasCompletedScan);

      var report = await reconciliation.RunOnceAsync(CancellationToken.None);
      Assert.True(reconciliation.HasCompletedScan);
      Assert.True(report.HasAnomalies);

      var missingVolume = Assert.Single(report.Volumes, v => v.StorageId == missingStorageId);
      Assert.False(missingVolume.Exists);
      var present = Assert.Single(report.Volumes, v => v.StorageId == storageId);
      Assert.True(present.Exists);

      Assert.Contains(report.MissingFiles, f => f.ClipUid == missingUid && f.FilePath == missingFile);
      Assert.DoesNotContain(report.MissingFiles, f => f.ClipUid == indexedUid);
      Assert.DoesNotContain(report.MissingFiles, f => f.ClipUid == unclosedUid);

      Assert.Contains(report.UnindexedFiles, f => f.FilePath == unindexedRelative && f.SizeBytes == UnindexedContent.Length);
      Assert.DoesNotContain(report.UnindexedFiles, f => f.FilePath == indexedFile);

      Assert.Contains(report.UnclosedSegments, s => s.ClipUid == unclosedUid && s.FilePath == unclosedFile);
      Assert.DoesNotContain(report.UnclosedSegments, s => s.ClipUid == indexedUid);

      var tail = Assert.Single(report.OutboxTails, t => t.StorageId == storageId);
      Assert.Equal(2, tail.PendingRecords);
      Assert.Equal(1, tail.PermanentFailures);
    }
    finally
    {
      try { Directory.Delete(root, recursive: true); } catch (IOException) { }
    }
  }

  [Fact]
  public async Task Cleaners_do_not_delete_before_the_startup_reconciliation_completes()
  {
    var backend = new RecordingClipCleanerBackend();
    var reconciliation = new StorageReconciliation(
      _ => Task.FromResult<IReadOnlyList<Storage>>([]),
      new UnusedDbFactory(), NullLogger<StorageReconciliation>.Instance);
    var cleaner = new ClipCleaner(backend, NullLogger<ClipCleaner>.Instance, reconciliation);
    await cleaner.CleanupAsync(CancellationToken.None);
    Assert.Equal(0, backend.CandidateCalls);

    var spaceBackend = new RecordingSpaceCleanerBackend();
    var spaceCleaner = new StorageSpaceCleaner(spaceBackend, NullLogger<StorageSpaceCleaner>.Instance, reconciliation);
    await spaceCleaner.CleanupAsync(CancellationToken.None);
    Assert.Equal(0, spaceBackend.StorageCalls);
  }

  private static void WriteFile(string path, string content)
  {
    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
    File.WriteAllText(path, content);
  }

  private static DbClip NewClip(
    Guid clipUid, string storageId, string cameraId, string filePath, DateTime start, DateTime? end) =>
    new()
    {
      ClipUid = clipUid,
      FilePath = filePath,
      CameraId = cameraId,
      StreamName = "",
      StorageId = storageId,
      StartTs = start,
      EndTs = end,
      SizeBytes = 0,
      Retained = true,
      Origin = "live",
    };

  private static async Task<(NpgsqlDataSource Source, IDbContextFactory<ClipsDbContext> Factory)>
    CreateDatabaseAsync()
  {
    await using (var migrationSource = new NpgsqlDataSourceBuilder(Dsn!).Build())
    {
      await new VmsDbMigrator(migrationSource, "VmsFsTest", AppContext.BaseDirectory, "7743512879")
        .MigrateAsync();
    }
    var source = new NpgsqlDataSourceBuilder(Dsn!).Build();
    var options = new DbContextOptionsBuilder<ClipsDbContext>().UseNpgsql(source).Options;
    return (source, new PooledDbContextFactory<ClipsDbContext>(options));
  }

  private sealed class UnusedDbFactory : IDbContextFactory<ClipsDbContext>
  {
    public ClipsDbContext CreateDbContext() => throw new InvalidOperationException("not used");
  }

  private sealed class RecordingClipCleanerBackend : IClipCleanerBackend
  {
    public int CandidateCalls { get; private set; }

    public Task<IReadOnlyList<ClipCleanupCandidate>> GetCandidatesAsync(
      int minOlderThanSeconds, ClipCleanupCursor? after, int batchSize, CancellationToken ct)
    {
      CandidateCalls++;
      return Task.FromResult<IReadOnlyList<ClipCleanupCandidate>>([]);
    }

    public Task<CameraConfig?> GetCameraConfigAsync(
      string cameraId, string streamName, CancellationToken ct) =>
      Task.FromResult<CameraConfig?>(null);

    public Task<IAsyncDisposable?> TryLockCameraAsync(string cameraId, CancellationToken ct) =>
      Task.FromResult<IAsyncDisposable?>(null);

    public Task<bool> HasActiveRetentionWindowAsync(string cameraId, CancellationToken ct) =>
      Task.FromResult(false);

    public Task<bool> IsClipUnretainedAsync(Guid clipUid, CancellationToken ct) =>
      Task.FromResult(false);

    public string? GetStorageRootPath(string storageId) => null;

    public Task<bool> TryRemoveAsync(
      ClipCleanupCandidate clip, string basePath, CancellationToken ct) =>
      Task.FromResult(false);
  }

  private sealed class RecordingSpaceCleanerBackend : ISpaceCleanerBackend
  {
    public int StorageCalls { get; private set; }

    public Task<IReadOnlyList<Storage>> GetStoragesAsync(CancellationToken ct)
    {
      StorageCalls++;
      return Task.FromResult<IReadOnlyList<Storage>>([]);
    }

    public bool TryGetFreeBytes(string rootPath, out ulong freeBytes)
    {
      freeBytes = 0;
      return false;
    }

    public Task<IAsyncDisposable?> TryLockStorageAsync(string storageId, CancellationToken ct) =>
      Task.FromResult<IAsyncDisposable?>(null);

    public Task<List<ClipEvictionCandidate>> GetCandidatesAsync(
      string storageId, DateTime closedBefore, ClipEvictionCursor? after, int batchSize,
      CancellationToken ct) => Task.FromResult(new List<ClipEvictionCandidate>());

    public Task<IAsyncDisposable?> TryLockCameraAsync(string cameraId, CancellationToken ct) =>
      Task.FromResult<IAsyncDisposable?>(null);

    public Task<bool> HasActiveRetentionWindowAsync(string cameraId, CancellationToken ct) =>
      Task.FromResult(false);

    public Task<bool> RemoveClipAsync(
      Storage storage, ClipEvictionCandidate clip, CancellationToken ct) =>
      Task.FromResult(false);
  }
}
