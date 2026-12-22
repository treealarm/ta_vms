using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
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

  [Fact]
  public async Task CandidatesAreOrderedUnretainedThenRetainedAndExcludeIneligibleClips()
  {
    if (string.IsNullOrWhiteSpace(Dsn))
      return;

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

  [Fact]
  public async Task KeysetPagingReturnsEachCandidateOnceInOrder()
  {
    if (string.IsNullOrWhiteSpace(Dsn))
      return;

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

  [Fact]
  public async Task DeletingAClipCascadesItsMetadataChunks()
  {
    if (string.IsNullOrWhiteSpace(Dsn))
      return;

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

  [Fact]
  public async Task ClipRemoverRetriesRemainingSidecarsAfterTheVideoIsGoneAndThenDeletesTheRow()
  {
    if (string.IsNullOrWhiteSpace(Dsn))
      return;

    var (source, factory, storage) = await CreateStorageAsync();
    await using var _ = source;

    var storageId = Guid.NewGuid().ToString();
    var cameraId = Guid.NewGuid().ToString();
    var clipUid = Guid.NewGuid();
    var now = DateTime.UtcNow;
    var temp = Directory.CreateTempSubdirectory("ta-vms-clip-remover-");
    try
    {
      // The video file was already deleted by an earlier partial pass; its sidecar remains.
      var sidecar = Path.Combine(temp.FullName, "clip-1.idx");
      await File.WriteAllTextAsync(sidecar, "{}");

      await using (var db = await factory.CreateDbContextAsync())
      {
        db.Clips.Add(NewClip(clipUid, storageId, cameraId, retained: true,
          start: now.AddMinutes(-10), end: now.AddMinutes(-5), filePath: "clip-1.mp4"));
        await db.SaveChangesAsync();
      }

      var activityLog = new FsActivityLog();
      var remover = new ClipRemover(storage, activityLog, NullLogger<ClipRemover>.Instance);

      var removed = await remover.TryRemoveAsync(
        clipUid, cameraId, temp.FullName, "clip-1.mp4", now.AddMinutes(-5), retained: true,
        CancellationToken.None);

      Assert.True(removed);
      Assert.False(File.Exists(sidecar));
      Assert.False(await storage.ExistsAsync(clipUid, CancellationToken.None));
      var entry = Assert.Single(activityLog.GetRecent(10));
      Assert.Equal("deleted", entry.EventType);
    }
    finally
    {
      try { temp.Delete(recursive: true); } catch { }
    }
  }

  [Fact]
  public async Task StorageCleanupLockIsExclusivePerStorageAndReleasedOnDispose()
  {
    if (string.IsNullOrWhiteSpace(Dsn))
      return;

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
    var storage = new ClipStorage(factory, source, null!, null!, null!);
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
      FilePath = filePath ?? $"clip-{clipUid}.mp4",
      CameraId = cameraId,
      StreamName = "",
      StorageId = storageId,
      StartTs = start,
      EndTs = end,
      SizeBytes = 0,
      Retained = retained,
      Origin = "live",
    };
}
