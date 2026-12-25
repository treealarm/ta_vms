using Dapr.Client;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Vms.Cfg;
using Vms.Fs;
using VmsDb;
using VmsFs;

namespace VmsFs.Tests;

// Eviction queries, the storage cleanup advisory lock, cascade deletion and the partial-deletion
// retry of ClipRemover against a real PostgreSQL.
public sealed class StorageEvictionPostgresTests
{
  private static readonly string? Dsn = Environment.GetEnvironmentVariable("VMS_FS_TEST_DSN");
  private const int BatchSize = 100;
  private const int PageSize = 2;
  private const string ClipPrefix = "clip-";
  private const string TempPrefix = "ta-vms-clip-remover-";
  private const string VideoExtension = ".mp4";
  private const string SidecarExtension = ".idx";
  private const string VideoContent = "video";
  private const string SidecarContent = "{}";
  private const string DeletedEventType = "deleted";

  [PostgresFact]
  public async Task CandidatesAreOrderedUnretainedThenRetainedAndExcludeIneligibleClips()
  {
    var (source, factory, storage) = await CreateStorageAsync();
    await using var _ = source;

    var storageId = Guid.NewGuid().ToString();
    var otherStorageId = Guid.NewGuid().ToString();
    var cameraId = Guid.NewGuid().ToString();
    var closedBefore = DateTime.UtcNow.AddMinutes(-5);

    var retainedOldest = Guid.NewGuid();
    var unretainedOlder = Guid.NewGuid();
    var unretainedNewer = Guid.NewGuid();
    var open = Guid.NewGuid();
    var fresh = Guid.NewGuid();
    var otherStorage = Guid.NewGuid();
    var boundary = Guid.NewGuid();

    await using (var db = await factory.CreateDbContextAsync())
    {
      db.Clips.AddRange(
        NewClip(retainedOldest, storageId, cameraId, retained: true,
          start: closedBefore.AddHours(-3), end: closedBefore.AddMinutes(-1)),
        NewClip(unretainedOlder, storageId, cameraId, retained: false,
          start: closedBefore.AddHours(-2), end: closedBefore.AddMinutes(-1)),
        NewClip(unretainedNewer, storageId, cameraId, retained: false,
          start: closedBefore.AddHours(-1), end: closedBefore.AddMinutes(-1)),
        NewClip(open, storageId, cameraId, retained: false,
          start: closedBefore.AddHours(-4), end: null),
        NewClip(fresh, storageId, cameraId, retained: false,
          start: closedBefore.AddMinutes(4), end: closedBefore.AddMinutes(5)),
        NewClip(otherStorage, otherStorageId, cameraId, retained: false,
          start: closedBefore.AddHours(-5), end: closedBefore.AddMinutes(-1)),
        NewClip(boundary, storageId, cameraId, retained: false,
          start: closedBefore.AddHours(-6), end: closedBefore));
      await db.SaveChangesAsync();
    }

    var candidates = await storage.GetSpaceEvictionCandidatesAsync(
      storageId, closedBefore, null, BatchSize, CancellationToken.None);

    Assert.Equal(
      [unretainedOlder, unretainedNewer, retainedOldest],
      candidates.Select(c => c.ClipUid).ToArray());
    Assert.All(candidates, c => Assert.Equal(cameraId, c.CameraId));
  }

  [PostgresFact]
  public async Task KeysetPagingReturnsEachCandidateOnceInOrder()
  {
    var (source, factory, storage) = await CreateStorageAsync();
    await using var _ = source;

    var storageId = Guid.NewGuid().ToString();
    var cameraId = Guid.NewGuid().ToString();
    var closedBefore = DateTime.UtcNow.AddMinutes(-5);
    // Two clips share a start_ts to exercise the clip_uid tie-break.
    var sharedStart = closedBefore.AddHours(-2);
    var clips = new[]
    {
      NewClip(Guid.NewGuid(), storageId, cameraId, retained: false,
        start: closedBefore.AddHours(-3), end: closedBefore.AddMinutes(-1)),
      NewClip(Guid.NewGuid(), storageId, cameraId, retained: false,
        start: sharedStart, end: closedBefore.AddMinutes(-1)),
      NewClip(Guid.NewGuid(), storageId, cameraId, retained: false,
        start: sharedStart, end: closedBefore.AddMinutes(-1)),
      NewClip(Guid.NewGuid(), storageId, cameraId, retained: true,
        start: closedBefore.AddHours(-4), end: closedBefore.AddMinutes(-1)),
      NewClip(Guid.NewGuid(), storageId, cameraId, retained: true,
        start: closedBefore.AddHours(-1), end: closedBefore.AddMinutes(-1)),
    };

    await using (var db = await factory.CreateDbContextAsync())
    {
      db.Clips.AddRange(clips);
      await db.SaveChangesAsync();
    }

    var all = await storage.GetSpaceEvictionCandidatesAsync(
      storageId, closedBefore, null, BatchSize, CancellationToken.None);
    Assert.Equal(clips.Length, all.Count);

    var paged = new List<Guid>();
    ClipEvictionCursor? cursor = null;
    for (var pageNumber = 0; pageNumber <= all.Count; pageNumber++)
    {
      var page = await storage.GetSpaceEvictionCandidatesAsync(
        storageId, closedBefore, cursor, PageSize, CancellationToken.None);
      if (page.Count == 0)
        break;
      paged.AddRange(page.Select(c => c.ClipUid));
      var last = page[^1];
      cursor = new ClipEvictionCursor(last.Retained, last.StartTs, last.ClipUid);
    }

    Assert.Equal(all.Select(c => c.ClipUid), paged);
  }

  [PostgresFact]
  public async Task DeletingAClipCascadesItsMetadataChunks()
  {
    var (source, factory, storage) = await CreateStorageAsync();
    await using var _ = source;

    var storageId = Guid.NewGuid().ToString();
    var cameraId = Guid.NewGuid().ToString();
    var clipUid = Guid.NewGuid();
    var now = DateTime.UtcNow;

    await using (var db = await factory.CreateDbContextAsync())
    {
      db.Clips.Add(NewClip(clipUid, storageId, cameraId, retained: true,
        start: now.AddMinutes(-10), end: now.AddMinutes(-5)));
      await db.SaveChangesAsync();
      db.MetadataChunks.Add(new DbClipMetadataChunk
      {
        ClipUid = clipUid,
        CameraId = cameraId,
        StreamName = "",
        Source = "cv",
        FromTs = now.AddMinutes(-9),
        ToTs = now.AddMinutes(-8),
        Samples = "[]",
      });
      await db.SaveChangesAsync();
    }

    Assert.True(await storage.DeleteClipRecordAsync(clipUid, CancellationToken.None));
    Assert.False(await storage.DeleteClipRecordAsync(clipUid, CancellationToken.None));

    await using (var db = await factory.CreateDbContextAsync())
    {
      Assert.False(await db.MetadataChunks.AnyAsync(c => c.ClipUid == clipUid));
    }
  }

  [PostgresFact]
  public async Task ClipRemoverRetriesRemainingSidecarsAfterTheVideoIsGoneAndThenDeletesTheRow()
  {
    var (source, factory, storage) = await CreateStorageAsync();
    await using var _ = source;

    var storageId = Guid.NewGuid().ToString();
    var cameraId = Guid.NewGuid().ToString();
    var clipUid = Guid.NewGuid();
    var now = DateTime.UtcNow;
    var baseName = $"{ClipPrefix}{clipUid:N}";
    var videoFileName = baseName + VideoExtension;
    var temp = Directory.CreateTempSubdirectory(TempPrefix);
    try
    {
      // The video file was already deleted by an earlier partial pass; its sidecar remains.
      var sidecar = Path.Combine(temp.FullName, baseName + SidecarExtension);
      await File.WriteAllTextAsync(sidecar, SidecarContent);

      await using (var db = await factory.CreateDbContextAsync())
      {
        db.Clips.Add(NewClip(clipUid, storageId, cameraId, retained: true,
          start: now.AddMinutes(-10), end: now.AddMinutes(-5), filePath: videoFileName));
        await db.SaveChangesAsync();
      }

      var activityLog = new FsActivityLog();
      var remover = new ClipRemover(storage, activityLog, NullLogger<ClipRemover>.Instance);

      var removed = await remover.TryRemoveAsync(
        clipUid, cameraId, temp.FullName, videoFileName, now.AddMinutes(-5), retained: true,
        CancellationToken.None);

      Assert.True(removed);
      Assert.False(File.Exists(sidecar));
      Assert.False(await storage.ExistsAsync(clipUid, CancellationToken.None));
      var entry = Assert.Single(activityLog.GetRecent(10));
      Assert.Equal(DeletedEventType, entry.EventType);
    }
    finally
    {
      try { temp.Delete(recursive: true); } catch { }
    }
  }

  [PostgresFact]
  public async Task ClipRemoverDeletesExistingVideoSidecarsAndRow()
  {
    var (source, factory, storage) = await CreateStorageAsync();
    await using var _ = source;

    var storageId = Guid.NewGuid().ToString();
    var cameraId = Guid.NewGuid().ToString();
    var clipUid = Guid.NewGuid();
    var now = DateTime.UtcNow;
    var baseName = $"{ClipPrefix}{clipUid:N}";
    var videoFileName = baseName + VideoExtension;
    var temp = Directory.CreateTempSubdirectory(TempPrefix);
    try
    {
      var video = Path.Combine(temp.FullName, videoFileName);
      var sidecar = Path.Combine(temp.FullName, baseName + SidecarExtension);
      await File.WriteAllTextAsync(video, VideoContent);
      await File.WriteAllTextAsync(sidecar, SidecarContent);

      await using (var db = await factory.CreateDbContextAsync())
      {
        db.Clips.Add(NewClip(clipUid, storageId, cameraId, retained: true,
          start: now.AddMinutes(-10), end: now.AddMinutes(-5), filePath: videoFileName));
        await db.SaveChangesAsync();
      }

      var remover = new ClipRemover(storage, new FsActivityLog(), NullLogger<ClipRemover>.Instance);

      var removed = await remover.TryRemoveAsync(
        clipUid, cameraId, temp.FullName, videoFileName, now.AddMinutes(-5), retained: true,
        CancellationToken.None);

      Assert.True(removed);
      Assert.False(File.Exists(video));
      Assert.False(File.Exists(sidecar));
      Assert.False(await storage.ExistsAsync(clipUid, CancellationToken.None));
    }
    finally
    {
      try { temp.Delete(recursive: true); } catch { }
    }
  }

  [PostgresFact]
  public async Task ClipRemoverKeepsRowWhenSidecarDeletionFailsAndRetriesNextPass()
  {
    var (source, factory, storage) = await CreateStorageAsync();
    await using var _ = source;

    var storageId = Guid.NewGuid().ToString();
    var cameraId = Guid.NewGuid().ToString();
    var clipUid = Guid.NewGuid();
    var now = DateTime.UtcNow;
    var baseName = $"{ClipPrefix}{clipUid:N}";
    var videoFileName = baseName + VideoExtension;
    var temp = Directory.CreateTempSubdirectory(TempPrefix);
    try
    {
      var video = Path.Combine(temp.FullName, videoFileName);
      var sidecar = Path.Combine(temp.FullName, baseName + SidecarExtension);
      await File.WriteAllTextAsync(video, VideoContent);
      await File.WriteAllTextAsync(sidecar, SidecarContent);

      await using (var db = await factory.CreateDbContextAsync())
      {
        db.Clips.Add(NewClip(clipUid, storageId, cameraId, retained: true,
          start: now.AddMinutes(-10), end: now.AddMinutes(-5), filePath: videoFileName));
        await db.SaveChangesAsync();
      }

      var activityLog = new FsActivityLog();
      var failing = new TestClipFileOperations(failingDeletePath: sidecar, videoFirst: true);
      var remover = new ClipRemover(storage, activityLog, NullLogger<ClipRemover>.Instance, failing);

      var removed = await remover.TryRemoveAsync(
        clipUid, cameraId, temp.FullName, videoFileName, now.AddMinutes(-5), retained: true,
        CancellationToken.None);

      Assert.False(removed);
      Assert.False(File.Exists(video));
      Assert.True(File.Exists(sidecar));
      Assert.True(await storage.ExistsAsync(clipUid, CancellationToken.None));

      var retry = new ClipRemover(storage, activityLog, NullLogger<ClipRemover>.Instance);
      Assert.True(await retry.TryRemoveAsync(
        clipUid, cameraId, temp.FullName, videoFileName, now.AddMinutes(-5), retained: true,
        CancellationToken.None));
      Assert.False(File.Exists(sidecar));
      Assert.False(await storage.ExistsAsync(clipUid, CancellationToken.None));
      var entry = Assert.Single(activityLog.GetRecent(10));
      Assert.Equal(DeletedEventType, entry.EventType);
    }
    finally
    {
      try { temp.Delete(recursive: true); } catch { }
    }
  }

  [PostgresFact]
  public async Task ClipRemoverKeepsRowWhenDirectoryCannotBeListed()
  {
    var (source, factory, storage) = await CreateStorageAsync();
    await using var _ = source;

    var storageId = Guid.NewGuid().ToString();
    var cameraId = Guid.NewGuid().ToString();
    var clipUid = Guid.NewGuid();
    var now = DateTime.UtcNow;
    var videoFileName = $"{ClipPrefix}{clipUid:N}{VideoExtension}";
    var temp = Directory.CreateTempSubdirectory(TempPrefix);
    try
    {
      await using (var db = await factory.CreateDbContextAsync())
      {
        db.Clips.Add(NewClip(clipUid, storageId, cameraId, retained: true,
          start: now.AddMinutes(-10), end: now.AddMinutes(-5), filePath: videoFileName));
        await db.SaveChangesAsync();
      }

      var unreadable = new TestClipFileOperations(
        listError: new UnauthorizedAccessException("simulated inaccessible directory"));
      var remover = new ClipRemover(
        storage, new FsActivityLog(), NullLogger<ClipRemover>.Instance, unreadable);

      var removed = await remover.TryRemoveAsync(
        clipUid, cameraId, temp.FullName, videoFileName, now.AddMinutes(-5), retained: true,
        CancellationToken.None);

      Assert.False(removed);
      Assert.True(await storage.ExistsAsync(clipUid, CancellationToken.None));
    }
    finally
    {
      try { temp.Delete(recursive: true); } catch { }
    }
  }

  [PostgresFact]
  public async Task ClipRemoverDeletesRowWhenDirectoryIsAbsent()
  {
    var (source, factory, storage) = await CreateStorageAsync();
    await using var _ = source;

    var storageId = Guid.NewGuid().ToString();
    var cameraId = Guid.NewGuid().ToString();
    var clipUid = Guid.NewGuid();
    var now = DateTime.UtcNow;
    var videoFileName = $"{ClipPrefix}{clipUid:N}{VideoExtension}";
    var missingDirectory = Path.Combine(
      Path.GetTempPath(), "ta-vms-missing-" + Guid.NewGuid().ToString("N"));

    await using (var db = await factory.CreateDbContextAsync())
    {
      db.Clips.Add(NewClip(clipUid, storageId, cameraId, retained: true,
        start: now.AddMinutes(-10), end: now.AddMinutes(-5), filePath: videoFileName));
      await db.SaveChangesAsync();
    }

    var remover = new ClipRemover(storage, new FsActivityLog(), NullLogger<ClipRemover>.Instance);

    Assert.True(await remover.TryRemoveAsync(
      clipUid, cameraId, missingDirectory, videoFileName, now.AddMinutes(-5), retained: true,
      CancellationToken.None));
    Assert.False(await storage.ExistsAsync(clipUid, CancellationToken.None));
  }

  // ClipCleaner removes only unretained rows. Re-checking that under the camera lock and before
  // touching the file is what keeps a clip retained after the candidate query from losing its file.
  [PostgresFact]
  public async Task ClipRemoverWithUnretainedOnlyKeepsARetainedClipAndItsFile()
  {
    var (source, factory, storage) = await CreateStorageAsync();
    await using var _ = source;

    var storageId = Guid.NewGuid().ToString();
    var cameraId = Guid.NewGuid().ToString();
    var clipUid = Guid.NewGuid();
    var now = DateTime.UtcNow;
    var videoFileName = $"{ClipPrefix}{clipUid:N}{VideoExtension}";
    var temp = Directory.CreateTempSubdirectory(TempPrefix);
    try
    {
      var video = Path.Combine(temp.FullName, videoFileName);
      await File.WriteAllTextAsync(video, VideoContent);
      await using (var db = await factory.CreateDbContextAsync())
      {
        db.Clips.Add(NewClip(clipUid, storageId, cameraId, retained: true,
          start: now.AddMinutes(-10), end: now.AddMinutes(-5), filePath: videoFileName));
        await db.SaveChangesAsync();
      }

      var remover = new ClipRemover(storage, new FsActivityLog(), NullLogger<ClipRemover>.Instance);
      var removed = await remover.TryRemoveAsync(
        clipUid, cameraId, temp.FullName, videoFileName, now.AddMinutes(-5), retained: true,
        CancellationToken.None, unretainedOnly: true);

      Assert.False(removed);
      Assert.True(File.Exists(video));
      Assert.True(await storage.ExistsAsync(clipUid, CancellationToken.None));
    }
    finally
    {
      try { temp.Delete(recursive: true); } catch { }
    }
  }

  [PostgresFact]
  public async Task StorageCleanupLockIsExclusivePerStorageAndReleasedOnDispose()
  {
    var (source, _, storage) = await CreateStorageAsync();
    await using var _ = source;

    var storageId = Guid.NewGuid().ToString();
    var otherStorageId = Guid.NewGuid().ToString();

    await using (var first = await storage.TryAcquireStorageCleanupLockAsync(storageId, CancellationToken.None))
    {
      Assert.NotNull(first);
      Assert.Null(await storage.TryAcquireStorageCleanupLockAsync(storageId, CancellationToken.None));
      await using (var other = await storage.TryAcquireStorageCleanupLockAsync(
        otherStorageId, CancellationToken.None))
      {
        Assert.NotNull(other);
      }
    }

    await using var reacquired = await storage.TryAcquireStorageCleanupLockAsync(
      storageId, CancellationToken.None);
    Assert.NotNull(reacquired);
  }

  [PostgresFact]
  public async Task CameraCleanupLockIsExclusivePerCameraAndReleasedOnDispose()
  {
    var (source, _, storage) = await CreateStorageAsync();
    await using var _ = source;

    var cameraId = Guid.NewGuid().ToString();
    var otherCameraId = Guid.NewGuid().ToString();

    await using (var first = await storage.TryAcquireCameraCleanupLockAsync(cameraId, CancellationToken.None))
    {
      Assert.NotNull(first);
      Assert.Null(await storage.TryAcquireCameraCleanupLockAsync(cameraId, CancellationToken.None));
      await using (var other = await storage.TryAcquireCameraCleanupLockAsync(
        otherCameraId, CancellationToken.None))
      {
        Assert.NotNull(other);
      }
    }

    await using var reacquired = await storage.TryAcquireCameraCleanupLockAsync(
      cameraId, CancellationToken.None);
    Assert.NotNull(reacquired);
  }

  [PostgresFact]
  public async Task RetainEventWaitsForCameraCleanupLock()
  {
    var (source, _, storage) = await CreateStorageAsync();
    await using var _ = source;

    var cameraId = Guid.NewGuid().ToString();
    var cameraLock = await storage.TryAcquireCameraCleanupLockAsync(cameraId, CancellationToken.None);
    Assert.NotNull(cameraLock);

    Task<(Guid EventUuid, DateTime OverrideUntil, bool RaiseAlarm, bool Applied)>? retainTask = null;
    try
    {
      retainTask = storage.RetainEventAsync(new RetainEventRequest
      {
        EventId = "motion",
        CameraId = cameraId,
        AlarmStartTs = Timestamp.FromDateTime(DateTime.UtcNow),
        TimeoutSeconds = 30,
      }, CancellationToken.None);

      // The event waits for the cleaner's lock instead of committing a window the cleaner has
      // already checked for.
      await Assert.ThrowsAnyAsync<TimeoutException>(
        () => retainTask.WaitAsync(TimeSpan.FromMilliseconds(200)));

      await cameraLock.DisposeAsync();
      cameraLock = null;

      var retained = await retainTask.WaitAsync(TimeSpan.FromSeconds(5));
      Assert.NotEqual(Guid.Empty, retained.EventUuid);
    }
    finally
    {
      if (cameraLock is not null)
        await cameraLock.DisposeAsync();
    }
  }

  private static async Task<(NpgsqlDataSource Source, IDbContextFactory<ClipsDbContext> Factory, ClipStorage Storage)>
    CreateStorageAsync()
  {
    await using (var migrationSource = new NpgsqlDataSourceBuilder(Dsn!).Build())
    {
      await new VmsDbMigrator(migrationSource, "VmsFsTest", AppContext.BaseDirectory, "7743512879")
        .MigrateAsync();
    }

    var source = new NpgsqlDataSourceBuilder(Dsn!).Build();
    var options = new DbContextOptionsBuilder<ClipsDbContext>().UseNpgsql(source).Options;
    var factory = new PooledDbContextFactory<ClipsDbContext>(options);
    var storage = new ClipStorage(
      factory, source, new CameraConfigCache(new UnknownCameraCfg()), null!, null!);
    return (source, factory, storage);
  }

  private static DbClip NewClip(
    Guid clipUid,
    string storageId,
    string cameraId,
    bool retained,
    DateTime start,
    DateTime? end,
    string? filePath = null) =>
    new()
    {
      ClipUid = clipUid,
      FilePath = filePath ?? $"{ClipPrefix}{clipUid}{VideoExtension}",
      CameraId = cameraId,
      StreamName = "",
      StorageId = storageId,
      StartTs = start,
      EndTs = end,
      SizeBytes = 0,
      Retained = retained,
      Origin = "live",
    };

  private sealed class UnknownCameraCfg() : CfgService.CfgServiceClient(
    DaprClient.CreateInvocationInvoker("no-such-cfg"))
  {
    public override AsyncUnaryCall<GetDeviceResponse> GetDeviceAsync(
      GetDeviceRequest request, CallOptions options)
    {
      var answer = new GetDeviceResponse { Found = false };
      return new AsyncUnaryCall<GetDeviceResponse>(
        Task.FromResult(answer), Task.FromResult(new Metadata()),
        () => Status.DefaultSuccess, () => [], () => { });
    }
  }

  private sealed class TestClipFileOperations : IClipFileOperations
  {
    private readonly string? _failingDeletePath;
    private readonly Exception? _listError;
    private readonly bool _videoFirst;

    public TestClipFileOperations(
      string? failingDeletePath = null,
      Exception? listError = null,
      bool videoFirst = false)
    {
      _failingDeletePath = failingDeletePath;
      _listError = listError;
      _videoFirst = videoFirst;
    }

    public string[] GetFiles(string directory, string searchPattern)
    {
      if (_listError is not null)
        throw _listError;

      var files = Directory.GetFiles(directory, searchPattern);
      if (_videoFirst)
        files = files.OrderBy(f => Path.GetExtension(f) == VideoExtension ? 0 : 1).ToArray();
      return files;
    }

    public void Delete(string path)
    {
      if (string.Equals(path, _failingDeletePath, StringComparison.Ordinal))
        throw new IOException("simulated sidecar deletion failure");
      File.Delete(path);
    }
  }
}
