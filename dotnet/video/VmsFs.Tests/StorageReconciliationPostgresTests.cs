using Dapr.Client;
using Google.Protobuf.WellKnownTypes;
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
    var baseRoot = Directory.CreateTempSubdirectory("ta-vfs-reconcile-").FullName;
    try
    {
      var storageRoot = Path.Combine(baseRoot, "storage-a");
      var secondStorageRoot = Path.Combine(baseRoot, "storage-b");
      var storageId = Guid.NewGuid().ToString();
      var secondStorageId = Guid.NewGuid().ToString();
      var missingStorageId = Guid.NewGuid().ToString();
      var cameraId = Guid.NewGuid().ToString();
      var run = Guid.NewGuid().ToString("N");
      var indexedFile = $"camera-1/{run}/indexed.mp4";
      var unclosedFile = $"camera-1/{run}/unclosed.mp4";
      var missingFile = $"camera-1/{run}/missing.mp4";
      var unindexedRelative = $"camera-1/{run}/orphan.mp4";
      var sharedRelative = $"camera-1/{run}/shared.mp4";
      WriteFile(Path.Combine(storageRoot, indexedFile), "indexed");
      WriteFile(Path.Combine(storageRoot, sharedRelative), "shared-a");
      WriteFile(Path.Combine(storageRoot, unclosedFile), "unclosed");
      WriteFile(Path.Combine(storageRoot, unindexedRelative), UnindexedContent);
      WriteFile(Path.Combine(secondStorageRoot, sharedRelative), "shared-b");
      File.WriteAllText(Path.Combine(baseRoot, OutboxName), OutboxLine + OutboxLine);
      File.WriteAllText(Path.Combine(baseRoot, PermanentName), OutboxLine);

      var now = DateTime.UtcNow;
      var indexedUid = Guid.NewGuid();
      var sharedUid = Guid.NewGuid();
      var unclosedUid = Guid.NewGuid();
      var missingUid = Guid.NewGuid();
      await using (var db = await factory.CreateDbContextAsync())
      {
        db.Clips.AddRange(
          NewClip(indexedUid, storageId, cameraId, indexedFile, now.AddHours(-1), now.AddMinutes(-30)),
          NewClip(sharedUid, storageId, cameraId, sharedRelative, now.AddHours(-1), now.AddMinutes(-30)),
          NewClip(unclosedUid, storageId, cameraId, unclosedFile, now.AddMinutes(-10), null),
          NewClip(missingUid, storageId, cameraId, missingFile, now.AddHours(-2), now.AddHours(-1)));
        await db.SaveChangesAsync();
      }

      var storages = new List<Storage>
      {
        new() { StorageId = storageId, RootPath = storageRoot, Disabled = false },
        new() { StorageId = secondStorageId, RootPath = secondStorageRoot, Disabled = false },
        new() { StorageId = missingStorageId, RootPath = Path.Combine(baseRoot, "unmounted"), Disabled = false },
      };
      var reconciliation = new StorageReconciliation(
        _ => Task.FromResult<IReadOnlyList<Storage>>(storages), factory,
        NullLogger<StorageReconciliation>.Instance, storageBasePath: baseRoot);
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

      Assert.Contains(report.UnindexedFiles,
        f => f.StorageId == storageId && f.FilePath == unindexedRelative && f.SizeBytes == UnindexedContent.Length);
      Assert.DoesNotContain(report.UnindexedFiles,
        f => f.StorageId == storageId && f.FilePath == indexedFile);
      Assert.DoesNotContain(report.UnindexedFiles,
        f => f.StorageId == storageId && f.FilePath == sharedRelative);
      Assert.Contains(report.UnindexedFiles,
        f => f.StorageId == secondStorageId && f.FilePath == sharedRelative);

      Assert.Contains(report.UnclosedSegments, s => s.ClipUid == unclosedUid && s.FilePath == unclosedFile);
      Assert.DoesNotContain(report.UnclosedSegments, s => s.ClipUid == indexedUid);

      var tail = Assert.Single(report.OutboxTails);
      Assert.Equal(Path.GetFullPath(baseRoot), tail.BasePath);
      Assert.Equal(Path.Combine(Path.GetFullPath(baseRoot), OutboxName), tail.OutboxPath);
      Assert.Equal(2, tail.PendingRecords);
      Assert.Equal(1, tail.PermanentFailures);

      // The tail belongs to the Node storage base, not to any registered volume: it is read
      // once even when no volume is registered at all.
      var noVolumes = new StorageReconciliation(
        _ => Task.FromResult<IReadOnlyList<Storage>>([]), factory,
        NullLogger<StorageReconciliation>.Instance, storageBasePath: baseRoot);
      var noVolumeReport = await noVolumes.RunOnceAsync(CancellationToken.None);
      var baseTail = Assert.Single(noVolumeReport.OutboxTails);
      Assert.Equal(Path.GetFullPath(baseRoot), baseTail.BasePath);
      Assert.Equal(2, baseTail.PendingRecords);
      Assert.Equal(1, baseTail.PermanentFailures);
    }
    finally
    {
      try { Directory.Delete(baseRoot, recursive: true); } catch (IOException) { }
    }
  }

  [PostgresFact]
  public async Task Replaying_outbox_record_after_restore_keeps_one_closed_clip_with_original_path_and_revision()
  {
    var (source, factory) = await CreateDatabaseAsync();
    await using var _ = source;
    const uint originalRevision = 7;
    const string streamName = "main";
    var cameraId = Guid.NewGuid().ToString();
    var clipUid = Guid.NewGuid();
    var filePath = $"camera-1/{Guid.NewGuid():N}/restored.mp4";
    var start = DateTime.UtcNow.AddMinutes(-2);
    var restored = new Vms.Fs.Recording
    {
      ClipUid = clipUid.ToString(),
      CameraId = cameraId,
      StreamName = streamName,
      FilePath = filePath,
      StartTs = Timestamp.FromDateTime(start),
      EndTs = Timestamp.FromDateTime(start.AddMinutes(1)),
      SizeBytes = 12,
      Origin = "live",
      AssignmentRevision = originalRevision,
    };
    var storage = new ClipStorage(factory, source, null!, null!, new FsActivityLog());
    var firstUid = await storage.IngestAsync(restored, default, forceRetained: true);

    // The restored outbox line is replayed by video_srv without a clip_uid: the same path must
    // update the existing clip instead of adding a second one, keeping its identity and revision.
    var replay = restored.Clone();
    replay.ClipUid = "";
    var replayUid = await storage.IngestAsync(replay, default, forceRetained: true);

    Assert.Equal(firstUid, replayUid);
    Assert.Equal(clipUid.ToString(), firstUid);
    await using var cmd = source.CreateCommand(
      "SELECT count(*), max(assignment_revision), bool_and(end_ts IS NOT NULL) FROM clips WHERE file_path = $1");
    cmd.Parameters.AddWithValue(filePath);
    await using var reader = await cmd.ExecuteReaderAsync();
    Assert.True(await reader.ReadAsync());
    Assert.Equal(1L, reader.GetInt64(0));
    Assert.Equal((long)originalRevision, reader.GetInt64(1));
    Assert.True(reader.GetBoolean(2));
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
