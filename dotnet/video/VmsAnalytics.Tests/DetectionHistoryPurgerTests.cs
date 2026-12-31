using Grpc.Core;
using Grpc.Core.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace VmsAnalytics.Tests;

public class DetectionHistoryPurgerTests
{
  private const string CameraA = "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa";
  private const string CameraB = "bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb";
  private const string StorageA = "11111111-1111-1111-1111-111111111111";
  private const string Kind = "camera";
  private const string OtherKind = "sensor";
  private const int BatchSize = 2;
  private const int TotalRows = 3;
  private const int SingleRow = 1;
  private static readonly TimeSpan IdleTimeout = TimeSpan.FromMilliseconds(50);

  [Fact]
  public async Task PurgeDeletesCropsAndRowsInBatchesAndIsIdempotent()
  {
    var db = new AnalyticsTestDb();
    using var temp = new TempDirectory();
    var roots = new FakeStorageRoots();
    roots.Roots[StorageA] = temp.FullPath;

    var cameraRows = new List<(long Id, string Relative)>();
    for (var i = 0; i < TotalRows; i++)
    {
      var relative = DetectionSeed.WriteCrop(temp.FullPath, CameraA, $"camera-{i}.jpg");
      var id = await DetectionSeed.AddAsync(
        db, CameraA, StorageA, relative, withEmbedding: true);
      cameraRows.Add((id, relative));
    }
    var otherRelative = DetectionSeed.WriteCrop(temp.FullPath, CameraB, "other.jpg");
    var otherId = await DetectionSeed.AddAsync(
      db, CameraB, StorageA, otherRelative, withEmbedding: true);

    var purger = CreatePurger(db, roots, new CameraProcessingGate());
    var deleted = cameraRows.OrderBy(row => row.Id).Take(BatchSize).ToList();
    var remaining = cameraRows.Where(row => deleted.All(d => d.Id != row.Id)).ToList();

    Assert.True(await purger.PurgeBatchAsync(CameraA, BatchSize, default));

    await using (var check = db.CreateDbContext())
    {
      Assert.Equal(remaining.Count, await check.Detections.CountAsync(d => d.CameraId == CameraA));
      var deletedIds = deleted.Select(row => row.Id).ToList();
      Assert.False(await check.Detections.AnyAsync(d => deletedIds.Contains(d.Id)));
      Assert.False(await check.DetectionEmbeddings.AnyAsync(e => deletedIds.Contains(e.DetectionId)));
      var remainingIds = remaining.Select(row => row.Id).ToList();
      Assert.Equal(remaining.Count, await check.DetectionEmbeddings
        .CountAsync(e => remainingIds.Contains(e.DetectionId)));
    }

    Assert.All(deleted, row => Assert.False(
      File.Exists(Path.Combine(temp.FullPath, row.Relative))));
    Assert.All(remaining, row => Assert.True(
      File.Exists(Path.Combine(temp.FullPath, row.Relative))));

    Assert.False(await purger.PurgeBatchAsync(CameraA, BatchSize, default));

    var lastIds = remaining.Select(row => row.Id).ToList();
    await using (var check = db.CreateDbContext())
    {
      Assert.Equal(0, await check.Detections.CountAsync(d => d.CameraId == CameraA));
      Assert.False(await check.DetectionEmbeddings.AnyAsync(e => lastIds.Contains(e.DetectionId)));
    }
    Assert.All(cameraRows, row => Assert.False(
      File.Exists(Path.Combine(temp.FullPath, row.Relative))));

    // Another device's history is untouched throughout.
    await using (var check = db.CreateDbContext())
    {
      Assert.True(await check.Detections.AnyAsync(d => d.Id == otherId));
      Assert.Equal(1, await check.DetectionEmbeddings.CountAsync(e => e.DetectionId == otherId));
    }
    Assert.True(File.Exists(Path.Combine(temp.FullPath, otherRelative)));

    Assert.False(await purger.PurgeBatchAsync(CameraA, BatchSize, default));
  }

  [Fact]
  public async Task FailedCropDeletionKeepsTheRowAndReportsRemaining()
  {
    var db = new AnalyticsTestDb();
    using var temp = new TempDirectory();
    var roots = new FakeStorageRoots();
    roots.Roots[StorageA] = temp.FullPath;
    var relative = DetectionSeed.WriteCrop(temp.FullPath, CameraA, "blocked.jpg");
    var id = await DetectionSeed.AddAsync(db, CameraA, StorageA, relative, withEmbedding: true);

    var files = new ControlledCropFileCleanup(new CropFileCleanup())
    {
      ShouldFail = path => path.EndsWith(relative, StringComparison.Ordinal),
    };
    var purger = CreatePurger(db, roots, new CameraProcessingGate(), cropFiles: files);

    Assert.True(await purger.PurgeBatchAsync(CameraA, BatchSize, default));
    Assert.Equal(SingleRow, files.FailureCount);
    await using (var check = db.CreateDbContext())
    {
      var row = await check.Detections.SingleAsync(d => d.Id == id);
      Assert.Equal(relative, row.CropPath);
      Assert.True(await check.DetectionEmbeddings.AnyAsync(e => e.DetectionId == id));
    }
    Assert.True(File.Exists(Path.Combine(temp.FullPath, relative)));

    files.ShouldFail = null;
    Assert.False(await purger.PurgeBatchAsync(CameraA, BatchSize, default));
    await using (var check = db.CreateDbContext())
    {
      Assert.False(await check.Detections.AnyAsync(d => d.Id == id));
      Assert.False(await check.DetectionEmbeddings.AnyAsync(e => e.DetectionId == id));
    }
    Assert.False(File.Exists(Path.Combine(temp.FullPath, relative)));
  }

  [Fact]
  public async Task UnavailableStorageRootKeepsTheRowAndReportsRemaining()
  {
    var db = new AnalyticsTestDb();
    using var temp = new TempDirectory();
    var relative = DetectionSeed.WriteCrop(temp.FullPath, CameraA, "stored.jpg");
    var id = await DetectionSeed.AddAsync(db, CameraA, StorageA, relative);

    var roots = new FakeStorageRoots();
    var purger = CreatePurger(db, roots, new CameraProcessingGate());

    Assert.True(await purger.PurgeBatchAsync(CameraA, BatchSize, default));
    await using (var check = db.CreateDbContext())
      Assert.True(await check.Detections.AnyAsync(d => d.Id == id));
    Assert.True(File.Exists(Path.Combine(temp.FullPath, relative)));

    roots.Roots[StorageA] = temp.FullPath;
    Assert.False(await purger.PurgeBatchAsync(CameraA, BatchSize, default));
    await using (var check = db.CreateDbContext())
      Assert.False(await check.Detections.AnyAsync(d => d.Id == id));
    Assert.False(File.Exists(Path.Combine(temp.FullPath, relative)));
  }

  [Fact]
  public async Task MissingCropFileCountsAsSuccess()
  {
    var db = new AnalyticsTestDb();
    using var temp = new TempDirectory();
    var roots = new FakeStorageRoots();
    roots.Roots[StorageA] = temp.FullPath;
    var relative = "crops/camera/2026/12/22/missing.jpg";
    var id = await DetectionSeed.AddAsync(db, CameraA, StorageA, relative, withEmbedding: true);

    var purger = CreatePurger(db, roots, new CameraProcessingGate());

    Assert.False(await purger.PurgeBatchAsync(CameraA, BatchSize, default));
    await using (var check = db.CreateDbContext())
    {
      Assert.False(await check.Detections.AnyAsync(d => d.Id == id));
      Assert.False(await check.DetectionEmbeddings.AnyAsync(e => e.DetectionId == id));
    }
  }

  [Fact]
  public async Task LiveWatchIsRefreshedAndTheHistoryIsLeftUntouched()
  {
    var db = new AnalyticsTestDb();
    var id = await DetectionSeed.AddAsync(db, CameraA);
    var watch = new FakeWatchStop();
    watch.Watching.Add(CameraA);
    var gate = new CameraProcessingGate();
    var purger = CreatePurger(db, new FakeStorageRoots(), gate, watchStop: watch);

    Assert.True(await purger.PurgeBatchAsync(CameraA, BatchSize, default));
    Assert.Equal(SingleRow, watch.RefreshCalls);
    Assert.Equal(0, watch.StopRemainingCalls);
    await using (var check = db.CreateDbContext())
      Assert.True(await check.Detections.AnyAsync(d => d.Id == id));
    Assert.True(gate.IsOpen(CameraA));
  }

  [Fact]
  public async Task WatchRefreshRemovingTheCameraLetsTheNextCallPurge()
  {
    var db = new AnalyticsTestDb();
    var id = await DetectionSeed.AddAsync(db, CameraA);
    var watch = new FakeWatchStop { StopOnRefresh = true };
    watch.Watching.Add(CameraA);
    var purger = CreatePurger(db, new FakeStorageRoots(), new CameraProcessingGate(), watchStop: watch);

    Assert.True(await purger.PurgeBatchAsync(CameraA, BatchSize, default));
    Assert.Equal(SingleRow, watch.RefreshCalls);
    await using (var check = db.CreateDbContext())
      Assert.True(await check.Detections.AnyAsync(d => d.Id == id));

    Assert.False(await purger.PurgeBatchAsync(CameraA, BatchSize, default));
    Assert.Equal(SingleRow, watch.StopRemainingCalls);
    await using (var check = db.CreateDbContext())
      Assert.False(await check.Detections.AnyAsync(d => d.Id == id));
  }

  [Fact]
  public async Task PurgeClosesTheGateAndWaitsForInFlightHandling()
  {
    var db = new AnalyticsTestDb();
    var id = await DetectionSeed.AddAsync(db, CameraA);
    var gate = new CameraProcessingGate();
    var lease = gate.TryEnter(CameraA);
    Assert.NotNull(lease);
    var purger = CreatePurger(db, new FakeStorageRoots(), gate);
    purger.ProcessingIdleTimeout = IdleTimeout;

    Assert.True(await purger.PurgeBatchAsync(CameraA, BatchSize, default));
    Assert.True(gate.IsClosed(CameraA));
    Assert.Null(gate.TryEnter(CameraA));
    await using (var check = db.CreateDbContext())
      Assert.True(await check.Detections.AnyAsync(d => d.Id == id));

    lease!.Dispose();
    Assert.False(await purger.PurgeBatchAsync(CameraA, BatchSize, default));
    await using (var check = db.CreateDbContext())
      Assert.False(await check.Detections.AnyAsync(d => d.Id == id));
  }

  [Fact]
  public async Task CameraPurgeRpcValidatesTheDeviceIdentityAndActivatesThePurger()
  {
    var db = new AnalyticsTestDb();
    var id = await DetectionSeed.AddAsync(db, CameraA);
    var purger = CreatePurger(db, new FakeStorageRoots(), new CameraProcessingGate());
    var service = new AnalyticsServiceImpl(
      db,
      new AnalyticsActivityLog(),
      new LiveDetectionBroadcaster(),
      new LiveEventBroadcaster(),
      null!,
      null!,
      historyPurger: purger);

    var nonCamera = await service.PurgeDeviceHistoryBatch(
      new Vms.Analytics.PurgeDeviceHistoryBatchRequest
      {
        SourceKind = OtherKind,
        SourceId = "not-a-uuid",
      }, Context());
    Assert.False(nonCamera.Remaining);

    var invalid = await Assert.ThrowsAsync<RpcException>(() => service.PurgeDeviceHistoryBatch(
      new Vms.Analytics.PurgeDeviceHistoryBatchRequest
      {
        SourceKind = Kind,
        SourceId = "not-a-uuid",
      }, Context()));
    Assert.Equal(StatusCode.InvalidArgument, invalid.StatusCode);

    var response = await service.PurgeDeviceHistoryBatch(
      new Vms.Analytics.PurgeDeviceHistoryBatchRequest
      {
        SourceKind = Kind,
        SourceId = CameraA,
        BatchSize = BatchSize,
      }, Context());
    Assert.False(response.Remaining);
    await using (var check = db.CreateDbContext())
      Assert.False(await check.Detections.AnyAsync(d => d.Id == id));
  }

  [Fact]
  public async Task PurgeWritesADurableTombstoneBeforeDeletingAndANewIncarnationLiftsIt()
  {
    var db = new AnalyticsTestDb();
    using var temp = new TempDirectory();
    var roots = new FakeStorageRoots();
    roots.Roots[StorageA] = temp.FullPath;
    var relative = DetectionSeed.WriteCrop(temp.FullPath, CameraA, "tombstoned.jpg");
    var id = await DetectionSeed.AddAsync(db, CameraA, StorageA, relative, withEmbedding: true);

    var tombstones = new DeviceHistoryTombstoneStore(db);
    var purger = CreatePurger(db, roots, new CameraProcessingGate(), tombstones: tombstones);
    Assert.False(await tombstones.IsTombstonedAsync(CameraA, default));

    Assert.False(await purger.PurgeBatchAsync(CameraA, BatchSize, default));

    // The tombstone was written before the rows disappeared and is durable across a process
    // restart (a fresh store reading the same database still sees it).
    Assert.True(await tombstones.IsTombstonedAsync(CameraA, default));
    var restarted = new DeviceHistoryTombstoneStore(db);
    Assert.True(await restarted.IsTombstonedAsync(CameraA, default));
    Assert.False(await restarted.IsTombstonedAsync(CameraB, default));
    await using (var check = db.CreateDbContext())
    {
      Assert.False(await check.Detections.AnyAsync(d => d.Id == id));
      Assert.True(await check.DeviceHistoryTombstones.AnyAsync(t => t.CameraId == CameraA));
    }

    // Only a genuinely new incarnation starting its watch again lifts the barrier.
    await restarted.ClearAsync(CameraA, default);
    Assert.False(await restarted.IsTombstonedAsync(CameraA, default));
    Assert.False(await new DeviceHistoryTombstoneStore(db).IsTombstonedAsync(CameraA, default));
  }

  [Fact]
  public async Task FailedPurgeStillLeavesTheDurableTombstone()
  {
    var db = new AnalyticsTestDb();
    using var temp = new TempDirectory();
    var roots = new FakeStorageRoots();
    roots.Roots[StorageA] = temp.FullPath;
    var relative = DetectionSeed.WriteCrop(temp.FullPath, CameraA, "retry.jpg");
    var id = await DetectionSeed.AddAsync(db, CameraA, StorageA, relative, withEmbedding: true);
    var files = new ControlledCropFileCleanup(new CropFileCleanup())
    {
      ShouldFail = path => path.EndsWith(relative, StringComparison.Ordinal),
    };
    var purger = CreatePurger(db, roots, new CameraProcessingGate(), cropFiles: files);

    Assert.True(await purger.PurgeBatchAsync(CameraA, BatchSize, default));

    var tombstones = new DeviceHistoryTombstoneStore(db);
    Assert.True(await tombstones.IsTombstonedAsync(CameraA, default));
    await using (var check = db.CreateDbContext())
      Assert.True(await check.Detections.AnyAsync(d => d.Id == id));
  }

  private static DetectionHistoryPurger CreatePurger(
    AnalyticsTestDb db,
    FakeStorageRoots roots,
    CameraProcessingGate gate,
    FakeWatchStop? watchStop = null,
    ControlledCropFileCleanup? cropFiles = null,
    DeviceHistoryTombstoneStore? tombstones = null) =>
    new(db, roots, gate, new AnalyticsNode(TestDetection.ServerId),
      NullLogger<DetectionHistoryPurger>.Instance, watchStop, cropFiles, tombstones)
    {
      ProcessingIdleTimeout = IdleTimeout,
    };

  private static ServerCallContext Context() =>
    TestServerCallContext.Create(
      method: "test",
      host: "localhost",
      deadline: DateTime.UtcNow.AddMinutes(1),
      requestHeaders: new Metadata(),
      cancellationToken: CancellationToken.None,
      peer: "peer",
      authContext: null,
      contextPropagationToken: null,
      writeHeadersFunc: _ => Task.CompletedTask,
      writeOptionsGetter: () => new WriteOptions(),
      writeOptionsSetter: _ => { });
}
