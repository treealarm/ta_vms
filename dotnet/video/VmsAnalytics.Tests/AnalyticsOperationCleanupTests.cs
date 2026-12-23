using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace VmsAnalytics.Tests;

public sealed class AnalyticsOperationCleanupTests
{
  private const string ObjectA = "obj-a";
  private const string ObjectB = "obj-b";
  private const int TrackId = 7;
  private static readonly DateTime Now = new(2026, 12, 23, 12, 0, 0, DateTimeKind.Utc);
  private static readonly ObjectSessionPolicy Policy = new(TimeSpan.FromMinutes(5));

  private static AnalyticsOperationCleanup Cleanup(
    AnalyticsTestDb db, FakeStorageRoots roots, DateTime? now = null,
    ICropFileCleanup? files = null) =>
    new(db, Policy, roots, files ?? new CropFileCleanup(),
      new AnalyticsNode(TestDetection.ServerId),
      NullLogger<AnalyticsOperationCleanup>.Instance, () => now ?? Now);

  private static async Task SeedSessionAsync(
    AnalyticsTestDb db, string objectId, DateTime lastSeen)
  {
    await using var context = db.CreateDbContext();
    context.ObjectSessions.Add(new DbObjectSession
    {
      ObjectId = objectId,
      EventId = "evt-" + objectId,
      StartedAt = lastSeen.AddSeconds(-10),
      LastSeen = lastSeen,
    });
    await context.SaveChangesAsync();
  }

  private static async Task SeedDeliveryAsync(
    AnalyticsTestDb db, long trackId, DateTime detectedAt, string? storageId = null,
    string? cropPath = null, long? detectionId = null)
  {
    await using var context = db.CreateDbContext();
    context.DetectionDeliveries.Add(new DbDetectionDelivery
    {
      CameraId = TestDetection.CameraA,
      ServerId = TestDetection.ServerId,
      TrackId = trackId,
      Kind = TestDetection.PersonKind,
      DetectedAt = detectedAt,
      ObjectId = "obj-test",
      EventId = "evt-test",
      CropState = cropPath is null ? DeliveryStates.Done : DeliveryStates.Started,
      StorageId = storageId,
      CropPath = cropPath,
      RetainState = DeliveryStates.Skipped,
      DetectionId = detectionId,
    });
    await context.SaveChangesAsync();
  }

  [Fact]
  public async Task CleanupRemovesStaleSessionsAndOldAbandonedDeliveriesWithTheirFiles()
  {
    var db = new AnalyticsTestDb();
    using var temp = new TempDirectory();
    var roots = new FakeStorageRoots();
    roots.Roots[TestDetection.StorageA] = temp.FullPath;

    var cutoff = Now - (Policy.StaleWindow + Policy.Gap);
    await SeedSessionAsync(db, ObjectA, cutoff - TimeSpan.FromMinutes(1));
    await SeedSessionAsync(db, ObjectB, cutoff);
    await SeedSessionAsync(db, "obj-active", Now - TimeSpan.FromMinutes(1));

    var relative = "crops/camera/2026/12/22/16/abandoned.jpg";
    var finalPath = Path.Combine(temp.FullPath, relative);
    Directory.CreateDirectory(Path.GetDirectoryName(finalPath)!);
    await File.WriteAllBytesAsync(finalPath, [1, 2, 3]);
    await File.WriteAllBytesAsync(finalPath + ".tmp", [4, 5]);
    await SeedDeliveryAsync(
      db, TrackId, Now.AddHours(-25), TestDetection.StorageA, relative);

    await SeedDeliveryAsync(db, TrackId + 1, Now.AddHours(-1), TestDetection.StorageA, relative + ".fresh");
    var detectionId = await DetectionSeed.AddAsync(db, TestDetection.CameraA);
    await SeedDeliveryAsync(
      db, TrackId + 2, Now.AddHours(-25), detectionId: detectionId);

    var cleanup = Cleanup(db, roots);
    await cleanup.SweepAsync(default);

    await using (var check = db.CreateDbContext())
    {
      Assert.False(await check.ObjectSessions.AnyAsync(s => s.ObjectId == ObjectA));
      Assert.True(await check.ObjectSessions.AnyAsync(s => s.ObjectId == ObjectB));
      Assert.True(await check.ObjectSessions.AnyAsync(s => s.ObjectId == "obj-active"));
      Assert.False(await check.DetectionDeliveries.AnyAsync(d => d.TrackId == TrackId));
      Assert.True(await check.DetectionDeliveries.AnyAsync(d => d.TrackId == TrackId + 1));
      Assert.True(await check.DetectionDeliveries.AnyAsync(d => d.TrackId == TrackId + 2));
    }
    Assert.False(File.Exists(finalPath));
    Assert.False(File.Exists(finalPath + ".tmp"));
  }

  [Fact]
  public async Task AbandonedDeliveryStaysWhenStorageRootIsUnavailable()
  {
    var db = new AnalyticsTestDb();
    using var temp = new TempDirectory();
    var roots = new FakeStorageRoots();
    var relative = "crops/camera/2026/12/22/16/kept.jpg";
    var finalPath = Path.Combine(temp.FullPath, relative);
    Directory.CreateDirectory(Path.GetDirectoryName(finalPath)!);
    await File.WriteAllBytesAsync(finalPath, [1, 2, 3]);
    await SeedDeliveryAsync(
      db, TrackId, Now.AddHours(-25), TestDetection.StorageA, relative);

    var cleanup = Cleanup(db, roots);
    await cleanup.SweepAsync(default);

    await using (var check = db.CreateDbContext())
      Assert.True(await check.DetectionDeliveries.AnyAsync(d => d.TrackId == TrackId));
    Assert.True(File.Exists(finalPath));

    roots.Roots[TestDetection.StorageA] = temp.FullPath;
    await cleanup.SweepAsync(default);

    await using (var check = db.CreateDbContext())
      Assert.False(await check.DetectionDeliveries.AnyAsync(d => d.TrackId == TrackId));
    Assert.False(File.Exists(finalPath));
  }

  [Fact]
  public async Task DetectionRowCleanupRemovesLinkedDeliveries()
  {
    var db = new AnalyticsTestDb();
    var detectionId = await DetectionSeed.AddAsync(db, TestDetection.CameraA);
    await SeedDeliveryAsync(db, TrackId, Now, detectionId: detectionId);
    await using var context = db.CreateDbContext();

    await DetectionRowCleanup.DeleteAsync(
      context, [detectionId], NullLogger.Instance, "test", default);

    await using var check = db.CreateDbContext();
    Assert.False(await check.DetectionDeliveries.AnyAsync());
    Assert.False(await check.Detections.AnyAsync());
  }
}
