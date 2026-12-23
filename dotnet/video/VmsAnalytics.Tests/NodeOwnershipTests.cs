using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace VmsAnalytics.Tests;

public sealed class NodeScopingTests
{
  private const string OtherServer = "vms-other";
  private const string OwnServer = TestDetection.ServerId;
  private const int RetentionDays = 7;
  private static readonly long LargeMaxBytes = 1024L * 1024 * 1024;
  private static readonly ObjectSessionPolicy Policy = new(TimeSpan.FromMinutes(5));

  [Theory]
  [InlineData(null, true)]
  [InlineData(new string[0], true)]
  [InlineData(new[] { "vms-hall" }, true)]
  [InlineData(new[] { "VMS-HALL" }, true)]
  [InlineData(new[] { "vms-a", "vms-hall" }, true)]
  [InlineData(new[] { "vms-a" }, false)]
  public void DeviceConfigEventTargetsThisNodeOnlyWhenItsContainerIsListed(
    string[]? containerIds, bool expected)
  {
    Assert.Equal(expected, AnalyticsWatchSubscriber.TargetsNode(containerIds, "vms-hall"));
  }

  [Fact]
  public async Task CropJanitorDeletesOnlyOwnRowsAndFiles()
  {
    var db = new AnalyticsTestDb();
    using var temp = new TempDirectory();
    var roots = new FakeStorageRoots();
    roots.Roots[TestDetection.StorageA] = temp.FullPath;
    var expired = DateTime.UtcNow.AddDays(-(RetentionDays + 1));
    var ownFile = DetectionSeed.WriteCrop(temp.FullPath, TestDetection.CameraA, "own.jpg");
    var otherFile = DetectionSeed.WriteCrop(temp.FullPath, TestDetection.CameraA, "other.jpg");
    var ownId = await DetectionSeed.AddAsync(
      db, TestDetection.CameraA, TestDetection.StorageA, ownFile,
      detectedAt: expired, serverId: OwnServer);
    var otherId = await DetectionSeed.AddAsync(
      db, TestDetection.CameraA, TestDetection.StorageA, otherFile,
      detectedAt: expired, serverId: OtherServer);

    var janitor = new CropJanitor(
      db, roots, NullLogger<CropJanitor>.Instance, new AnalyticsNode(OwnServer),
      RetentionDays, LargeMaxBytes);

    await janitor.SweepAsync(default);

    await using var check = db.CreateDbContext();
    Assert.False(await check.Detections.AnyAsync(d => d.Id == ownId));
    Assert.True(await check.Detections.AnyAsync(d => d.Id == otherId));
    Assert.False(File.Exists(Path.Combine(temp.FullPath, ownFile)));
    Assert.True(File.Exists(Path.Combine(temp.FullPath, otherFile)));
  }

  [Fact]
  public async Task AbandonedDeliveryCleanupDeletesOnlyDeliveriesOfThisNode()
  {
    var now = new DateTime(2026, 12, 23, 12, 0, 0, DateTimeKind.Utc);
    var db = new AnalyticsTestDb();
    using var temp = new TempDirectory();
    var roots = new FakeStorageRoots();
    roots.Roots[TestDetection.StorageA] = temp.FullPath;
    var ownRelative = DetectionSeed.WriteCrop(temp.FullPath, TestDetection.CameraA, "own-orphan.jpg");
    var otherRelative = DetectionSeed.WriteCrop(temp.FullPath, TestDetection.CameraA, "other-orphan.jpg");
    await SeedDeliveryAsync(db, 1, OwnServer, now.AddHours(-25), TestDetection.StorageA, ownRelative);
    await SeedDeliveryAsync(db, 2, OtherServer, now.AddHours(-25), TestDetection.StorageA, otherRelative);

    var cleanup = new AnalyticsOperationCleanup(
      db, Policy, roots, new CropFileCleanup(), new AnalyticsNode(OwnServer),
      NullLogger<AnalyticsOperationCleanup>.Instance, () => now);
    await cleanup.SweepAsync(default);

    await using var check = db.CreateDbContext();
    Assert.False(await check.DetectionDeliveries.AnyAsync(d => d.TrackId == 1));
    Assert.True(await check.DetectionDeliveries.AnyAsync(d => d.TrackId == 2));
    Assert.False(File.Exists(Path.Combine(temp.FullPath, ownRelative)));
    Assert.True(File.Exists(Path.Combine(temp.FullPath, otherRelative)));
  }

  [Fact]
  public async Task HistoryPurgerRemovesOnlyThisNodesRows()
  {
    var db = new AnalyticsTestDb();
    using var temp = new TempDirectory();
    var roots = new FakeStorageRoots();
    roots.Roots[TestDetection.StorageA] = temp.FullPath;
    var ownFile = DetectionSeed.WriteCrop(temp.FullPath, TestDetection.CameraA, "own-purge.jpg");
    var otherFile = DetectionSeed.WriteCrop(temp.FullPath, TestDetection.CameraA, "other-purge.jpg");
    var ownId = await DetectionSeed.AddAsync(
      db, TestDetection.CameraA, TestDetection.StorageA, ownFile, serverId: OwnServer);
    var otherId = await DetectionSeed.AddAsync(
      db, TestDetection.CameraA, TestDetection.StorageA, otherFile, serverId: OtherServer);

    var purger = new DetectionHistoryPurger(
      db, roots, new CameraProcessingGate(), new AnalyticsNode(OwnServer),
      NullLogger<DetectionHistoryPurger>.Instance);

    Assert.False(await purger.PurgeBatchAsync(TestDetection.CameraA, 100, default));

    await using var check = db.CreateDbContext();
    Assert.False(await check.Detections.AnyAsync(d => d.Id == ownId));
    Assert.True(await check.Detections.AnyAsync(d => d.Id == otherId));
    Assert.False(File.Exists(Path.Combine(temp.FullPath, ownFile)));
    Assert.True(File.Exists(Path.Combine(temp.FullPath, otherFile)));
  }

  [Fact]
  public async Task EventPublisherSweepsOnlyThisNodesUnpublishedRows()
  {
    var options = new DbContextOptionsBuilder<AnalyticsDbContext>()
      .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
      .Options;
    var factory = new LocalFactory(options);
    var sink = new LocalSink();
    var ownUid = Guid.NewGuid();
    await using (var db = factory.CreateDbContext())
    {
      db.Detections.AddRange(
        new DbDetection
        {
          Uid = ownUid, CameraId = TestDetection.CameraA, ServerId = OwnServer,
          TrackId = 1, Kind = "person", Confidence = 0.9f,
          DetectedAt = DateTime.UtcNow.AddSeconds(-5),
        },
        new DbDetection
        {
          Uid = Guid.NewGuid(), CameraId = TestDetection.CameraA, ServerId = OtherServer,
          TrackId = 2, Kind = "person", Confidence = 0.9f,
          DetectedAt = DateTime.UtcNow.AddSeconds(-5),
        });
      await db.SaveChangesAsync();
    }

    var publisher = new AnalyticsEventPublisher(
      factory, sink, new AnalyticsNode(OwnServer), NullLogger<AnalyticsEventPublisher>.Instance);
    await publisher.SweepAsync(default);

    var sent = Assert.Single(sink.Sent);
    Assert.Equal(ownUid, sent.DetectionUid);
    await using (var db = factory.CreateDbContext())
    {
      var other = await db.Detections.SingleAsync(d => d.TrackId == 2);
      Assert.Null(other.MapEventAt);
      Assert.NotNull((await db.Detections.SingleAsync(d => d.TrackId == 1)).MapEventAt);
    }
  }

  private static async Task SeedDeliveryAsync(
    AnalyticsTestDb db, long trackId, string serverId, DateTime detectedAt,
    string storageId, string cropPath)
  {
    await using var context = db.CreateDbContext();
    context.DetectionDeliveries.Add(new DbDetectionDelivery
    {
      CameraId = TestDetection.CameraA,
      ServerId = serverId,
      TrackId = trackId,
      Kind = TestDetection.PersonKind,
      DetectedAt = detectedAt,
      CropState = DeliveryStates.Started,
      StorageId = storageId,
      CropPath = cropPath,
      RetainState = DeliveryStates.Skipped,
    });
    await context.SaveChangesAsync();
  }

  private sealed class LocalFactory(DbContextOptions<AnalyticsDbContext> options)
    : IDbContextFactory<AnalyticsDbContext>
  {
    public AnalyticsDbContext CreateDbContext() => new(options);
    public Task<AnalyticsDbContext> CreateDbContextAsync(CancellationToken ct = default) =>
      Task.FromResult(CreateDbContext());
  }

  private sealed class LocalSink : IAnalyticsEventSink
  {
    public List<AnalyticsEventPublisher.Message> Sent { get; } = [];
    public Task PublishAsync(AnalyticsEventPublisher.Message message, CancellationToken ct)
    {
      Sent.Add(message);
      return Task.CompletedTask;
    }
  }
}
