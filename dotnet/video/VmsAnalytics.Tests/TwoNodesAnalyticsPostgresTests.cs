using Grpc.Core;
using Grpc.Core.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace VmsAnalytics.Tests;

/// <summary>
/// Integration scenario of two analytics instances with different OWN_SERVER_ID sharing one
/// PostgreSQL: each saves only its own node's camera, rows carry the right server_id, one node's
/// cleanup leaves the other's rows and files alone, and a camera move keeps the old crop readable
/// through the row's server_id while new detections are written by the new node.
/// </summary>
[Collection("analytics-postgres")]
public sealed class TwoNodesAnalyticsPostgresTests
{
  private const string NodeA = "vms-a";
  private const string NodeB = "vms-b";
  private const string StorageA = TestDetection.StorageA;
  private const string StorageB = "22222222-2222-2222-2222-222222222222";
  private const uint TimeoutSeconds = 30;
  private static readonly byte[] Jpeg = [1, 2, 3, 4];
  private static readonly ObjectSessionPolicy Policy = new(TimeSpan.FromMinutes(5));

  private sealed class Node
  {
    public AnalyticsNode Identity { get; }
    public FakeCameraStorageLookup Storages { get; } = new();
    public DetectionSaveService Save { get; }

    public Node(AnalyticsPostgres.Fixture fixture, string serverId, string rootPath)
    {
      Identity = new AnalyticsNode(serverId);
      Storages.Roots[StorageA] = rootPath;
      Storages.Roots[StorageB] = rootPath;
      var writer = new DetectionEmbeddingWriter(fixture.Factory, new EmbeddingSpaceRegistry());
      var deliveries = new PostgresDetectionDeliveryStore(fixture.DataSource, fixture.Factory, writer);
      var sessions = new ObjectSessionService(
        new PostgresObjectSessionStore(fixture.Factory, Policy), Policy,
        NullLogger<ObjectSessionService>.Instance, () => DateTime.UtcNow);
      Save = new DetectionSaveService(
        deliveries,
        new FakeObjectIdentityResolver { ObjectId = "obj-" + serverId },
        sessions,
        new DetectionCropWriter(Storages, NullLogger<DetectionCropWriter>.Instance),
        new FakeRetainSender(),
        Identity,
        NullLogger<DetectionSaveService>.Instance);
    }

    public Task<DetectionSaveResult> SaveAsync(
      string cameraId, long trackId, DateTime at)
    {
      var evt = TestDetection.Event(cameraId, trackId, at, cropJpeg: Jpeg);
      return Save.SaveAsync(
        evt, TestDetection.Effective(evt), cameraId, TestDetection.PersonKind, at,
        retain: false, storeEmbeddings: true, TimeoutSeconds, default);
    }
  }

  [PostgresFact]
  public async Task TwoNodesShareTheDatabaseButOwnTheirRowsAndCrops()
  {
    await using var fixture = await AnalyticsPostgres.OpenAsync();
    if (fixture is null) return;

    using var tempA = new TempDirectory();
    using var tempB = new TempDirectory();
    var nodeA = new Node(fixture, NodeA, tempA.FullPath);
    var nodeB = new Node(fixture, NodeB, tempB.FullPath);
    nodeA.Storages.Primaries[TestDetection.CameraA] = StorageA;
    nodeB.Storages.Primaries[TestDetection.CameraB] = StorageB;
    nodeA.Storages.Primaries[TestDetection.CameraB] = StorageA;
    nodeB.Storages.Primaries[TestDetection.CameraA] = StorageB;

    var t1 = DetectionDeliveryKey.CanonicalUtc(DateTime.UtcNow.AddSeconds(-20));
    var t2 = DetectionDeliveryKey.CanonicalUtc(DateTime.UtcNow.AddSeconds(-19));
    var firstA = await nodeA.SaveAsync(TestDetection.CameraA, 1, t1);
    var firstB = await nodeB.SaveAsync(TestDetection.CameraB, 2, t2);

    await using (var db = await fixture.Factory.CreateDbContextAsync())
    {
      var rowA = await db.Detections.SingleAsync(d => d.Uid == firstA.DetectionUid);
      var rowB = await db.Detections.SingleAsync(d => d.Uid == firstB.DetectionUid);
      Assert.Equal(NodeA, rowA.ServerId);
      Assert.Equal(NodeB, rowB.ServerId);
      Assert.NotNull(rowA.CropPath);
      Assert.NotNull(rowB.CropPath);
      Assert.Equal(2, await db.DetectionEmbeddings.CountAsync());
    }
    var cropA = Path.Combine(tempA.FullPath, rowCropPath(fixture, firstA.DetectionUid));
    var cropB = Path.Combine(tempB.FullPath, rowCropPath(fixture, firstB.DetectionUid));
    Assert.True(File.Exists(cropA));
    Assert.True(File.Exists(cropB));

    // The crop is served only by the node that wrote it; metadata identifies the owner node.
    var serviceA = Service(fixture, nodeA.Storages);
    var serviceB = Service(fixture, nodeB.Storages);
    var fromA = await serviceA.GetDetectionCrop(
      new Vms.Analytics.GetDetectionCropRequest { DetectionUid = firstA.DetectionUid.ToString() },
      Context());
    Assert.Equal(NodeA, fromA.ServerId);
    Assert.Equal(TestDetection.CameraA, fromA.CameraId);
    Assert.False(fromA.Jpeg.IsEmpty);
    var fromB = await serviceB.GetDetectionCrop(
      new Vms.Analytics.GetDetectionCropRequest { DetectionUid = firstA.DetectionUid.ToString() },
      Context());
    Assert.Equal(NodeA, fromB.ServerId);
    Assert.Equal(TestDetection.CameraA, fromB.CameraId);
    Assert.True(fromB.Jpeg.IsEmpty);

    // Camera moves A -> B: a new detection is written by B; the old row and crop stay on A.
    var t3 = DetectionDeliveryKey.CanonicalUtc(DateTime.UtcNow.AddSeconds(-18));
    var afterMove = await nodeB.SaveAsync(TestDetection.CameraA, 3, t3);
    await using (var db = await fixture.Factory.CreateDbContextAsync())
    {
      var oldRow = await db.Detections.SingleAsync(d => d.Uid == firstA.DetectionUid);
      var newRow = await db.Detections.SingleAsync(d => d.Uid == afterMove.DetectionUid);
      Assert.Equal(NodeA, oldRow.ServerId);
      Assert.Equal(NodeB, newRow.ServerId);
    }
    Assert.True(File.Exists(cropA));
    Assert.False(File.Exists(Path.Combine(tempB.FullPath, rowCropPath(fixture, firstA.DetectionUid))));

    // Cleanup on A removes A's rows and files only; B's rows (cameraB and the moved cameraA) stay.
    var janitorA = new CropJanitor(
      fixture.Factory, nodeA.Storages, NullLogger<CropJanitor>.Instance, nodeA.Identity,
      retentionDays: 0, maxBytes: long.MaxValue);
    await janitorA.SweepAsync(default);

    await using (var db = await fixture.Factory.CreateDbContextAsync())
    {
      Assert.False(await db.Detections.AnyAsync(d => d.Uid == firstA.DetectionUid));
      Assert.True(await db.Detections.AnyAsync(d => d.Uid == firstB.DetectionUid));
      Assert.True(await db.Detections.AnyAsync(d => d.Uid == afterMove.DetectionUid));
    }
    Assert.False(File.Exists(cropA));
    Assert.True(File.Exists(cropB));
  }

  private static string rowCropPath(AnalyticsPostgres.Fixture fixture, Guid uid)
  {
    using var db = fixture.Factory.CreateDbContext();
    return db.Detections.AsNoTracking().Single(d => d.Uid == uid).CropPath!;
  }

  private static AnalyticsServiceImpl Service(
    AnalyticsPostgres.Fixture fixture, FakeCameraStorageLookup storages) =>
    new(fixture.Factory, null!, null!, null!, null!, storages);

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
