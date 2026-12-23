using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace VmsAnalytics.Tests;

public class CropJanitorTests
{
  private const string CameraA = "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa";
  private const string StorageA = "11111111-1111-1111-1111-111111111111";
  private const int RetentionDays = 7;
  private const int LargeRetentionDays = 30;
  private const long LargeMaxBytes = 1024L * 1024 * 1024;
  private const long TightMaxBytes = 1;
  private const int BatchSize = 2;
  private const int CropSizeBytes = 16;

  [Fact]
  public async Task ExpiredRowIsKeptWhenItsCropFileCannotBeDeleted()
  {
    var db = new AnalyticsTestDb();
    using var temp = new TempDirectory();
    var roots = new FakeStorageRoots();
    roots.Roots[StorageA] = temp.FullPath;
    var relative = DetectionSeed.WriteCrop(temp.FullPath, CameraA, "expired.jpg");
    var id = await DetectionSeed.AddAsync(
      db, CameraA, StorageA, relative,
      detectedAt: DateTime.UtcNow.AddDays(-(RetentionDays + 1)));

    var files = new ControlledCropFileCleanup(CropReal())
    {
      ShouldFail = _ => true,
    };
    var janitor = CreateJanitor(db, roots, RetentionDays, LargeMaxBytes, files);

    await janitor.SweepAsync(default);

    await using (var check = db.CreateDbContext())
    {
      var row = await check.Detections.SingleAsync(d => d.Id == id);
      Assert.Equal(StorageA, row.StorageId);
      Assert.Equal(relative, row.CropPath);
    }
    Assert.True(File.Exists(Path.Combine(temp.FullPath, relative)));
    Assert.True(files.FailureCount > 0);
  }

  [Fact]
  public async Task ExpiredRowIsRemovedWhenItsCropFileIsMissing()
  {
    var db = new AnalyticsTestDb();
    using var temp = new TempDirectory();
    var roots = new FakeStorageRoots();
    roots.Roots[StorageA] = temp.FullPath;
    var relative = "crops/camera/2026/12/22/missing.jpg";
    var id = await DetectionSeed.AddAsync(
      db, CameraA, StorageA, relative,
      detectedAt: DateTime.UtcNow.AddDays(-(RetentionDays + 1)));

    var janitor = CreateJanitor(db, roots, RetentionDays, LargeMaxBytes);

    await janitor.SweepAsync(default);

    await using (var check = db.CreateDbContext())
      Assert.False(await check.Detections.AnyAsync(d => d.Id == id));
  }

  [Fact]
  public async Task ExpiredRowIsRemovedWithItsFileAfterSuccessfulDeletion()
  {
    var db = new AnalyticsTestDb();
    using var temp = new TempDirectory();
    var roots = new FakeStorageRoots();
    roots.Roots[StorageA] = temp.FullPath;
    var relative = DetectionSeed.WriteCrop(temp.FullPath, CameraA, "expired-ok.jpg");
    var id = await DetectionSeed.AddAsync(
      db, CameraA, StorageA, relative, withEmbedding: true,
      detectedAt: DateTime.UtcNow.AddDays(-(RetentionDays + 1)));

    var janitor = CreateJanitor(db, roots, RetentionDays, LargeMaxBytes);

    await janitor.SweepAsync(default);

    await using (var check = db.CreateDbContext())
    {
      Assert.False(await check.Detections.AnyAsync(d => d.Id == id));
      Assert.False(await check.DetectionEmbeddings.AnyAsync(e => e.DetectionId == id));
    }
    Assert.False(File.Exists(Path.Combine(temp.FullPath, relative)));
  }

  [Fact]
  public async Task SizeRingKeepsFieldsWhenCropDeleteFails()
  {
    var db = new AnalyticsTestDb();
    using var temp = new TempDirectory();
    var roots = new FakeStorageRoots();
    roots.Roots[StorageA] = temp.FullPath;
    var bytes = Enumerable.Repeat((byte)1, CropSizeBytes).ToArray();
    var relative = DetectionSeed.WriteCrop(temp.FullPath, CameraA, "over-cap.jpg", bytes);
    var id = await DetectionSeed.AddAsync(db, CameraA, StorageA, relative);

    var files = new ControlledCropFileCleanup(CropReal())
    {
      ShouldFail = _ => true,
    };
    var janitor = CreateJanitor(db, roots, LargeRetentionDays, TightMaxBytes, files);

    await janitor.SweepAsync(default);

    await using (var check = db.CreateDbContext())
    {
      var row = await check.Detections.SingleAsync(d => d.Id == id);
      Assert.Equal(StorageA, row.StorageId);
      Assert.Equal(relative, row.CropPath);
    }
    Assert.True(File.Exists(Path.Combine(temp.FullPath, relative)));
    Assert.True(files.FailureCount > 0);
  }

  [Fact]
  public async Task SizeRingDeletesTheFileAndClearsFieldsOnSuccess()
  {
    var db = new AnalyticsTestDb();
    using var temp = new TempDirectory();
    var roots = new FakeStorageRoots();
    roots.Roots[StorageA] = temp.FullPath;
    var bytes = Enumerable.Repeat((byte)1, CropSizeBytes).ToArray();
    var relative = DetectionSeed.WriteCrop(temp.FullPath, CameraA, "over-cap.jpg", bytes);
    var id = await DetectionSeed.AddAsync(db, CameraA, StorageA, relative);

    var janitor = CreateJanitor(db, roots, LargeRetentionDays, TightMaxBytes);

    await janitor.SweepAsync(default);

    await using (var check = db.CreateDbContext())
    {
      var row = await check.Detections.SingleAsync(d => d.Id == id);
      Assert.Null(row.StorageId);
      Assert.Null(row.CropPath);
    }
    Assert.False(File.Exists(Path.Combine(temp.FullPath, relative)));
  }

  [Fact]
  public async Task JanitorAndPurgeOnTheSameRowBothFinishSafely()
  {
    var db = new AnalyticsTestDb();
    using var temp = new TempDirectory();
    var roots = new FakeStorageRoots();
    roots.Roots[StorageA] = temp.FullPath;
    var relative = DetectionSeed.WriteCrop(temp.FullPath, CameraA, "shared.jpg");
    var id = await DetectionSeed.AddAsync(
      db, CameraA, StorageA, relative, withEmbedding: true,
      detectedAt: DateTime.UtcNow.AddDays(-(RetentionDays + 1)));

    var barrier = new ControlledCropFileCleanup(CropReal(), barrierParties: 2);
    var janitor = CreateJanitor(db, roots, RetentionDays, LargeMaxBytes, barrier);
    var purger = new DetectionHistoryPurger(
      db, roots, new CameraProcessingGate(),
      new AnalyticsNode(TestDetection.ServerId),
      NullLogger<DetectionHistoryPurger>.Instance,
      cropFiles: barrier);

    var purge = purger.PurgeBatchAsync(CameraA, BatchSize, default);
    var sweep = janitor.SweepAsync(default);
    await Task.WhenAll(purge, sweep);

    await using (var check = db.CreateDbContext())
    {
      Assert.False(await check.Detections.AnyAsync(d => d.Id == id));
      Assert.False(await check.DetectionEmbeddings.AnyAsync(e => e.DetectionId == id));
    }
    Assert.False(File.Exists(Path.Combine(temp.FullPath, relative)));
  }

  [Fact]
  public async Task RowAlreadyRemovedByJanitorLooksAbsentToPurge()
  {
    var db = new AnalyticsTestDb();
    using var temp = new TempDirectory();
    var roots = new FakeStorageRoots();
    roots.Roots[StorageA] = temp.FullPath;
    var relative = DetectionSeed.WriteCrop(temp.FullPath, CameraA, "janitor-first.jpg");
    await DetectionSeed.AddAsync(
      db, CameraA, StorageA, relative, withEmbedding: true,
      detectedAt: DateTime.UtcNow.AddDays(-(RetentionDays + 1)));

    var janitor = CreateJanitor(db, roots, RetentionDays, LargeMaxBytes);
    await janitor.SweepAsync(default);

    var purger = new DetectionHistoryPurger(
      db, roots, new CameraProcessingGate(),
      new AnalyticsNode(TestDetection.ServerId),
      NullLogger<DetectionHistoryPurger>.Instance);
    Assert.False(await purger.PurgeBatchAsync(CameraA, BatchSize, default));
  }

  private static ICropFileCleanup CropReal() => new CropFileCleanup();

  private static CropJanitor CreateJanitor(
    AnalyticsTestDb db,
    FakeStorageRoots roots,
    int retentionDays,
    long maxBytes,
    ICropFileCleanup? cropFiles = null) =>
    new(db, roots, NullLogger<CropJanitor>.Instance, new AnalyticsNode(TestDetection.ServerId),
      retentionDays, maxBytes, cropFiles);
}
