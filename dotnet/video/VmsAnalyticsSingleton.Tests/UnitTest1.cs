using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using Grpc.Core.Testing;
using Microsoft.EntityFrameworkCore;
using Vms.Analytics;

namespace VmsAnalyticsSingleton.Tests;

public class SearchSimilarDetectionsTests
{
  private const string CameraA = "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa";
  private const string CameraB = "bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb";

  [Fact]
  public async Task EmptyProbe_ReturnsInvalidArgument()
  {
    var factory = CreateFactory();
    await using var db = await factory.CreateDbContextAsync();
    await db.Database.EnsureCreatedAsync();

    var service = CreateService(factory);
    var request = new SearchSimilarDetectionsRequest
    {
      FromTs = Timestamp.FromDateTime(DateTime.UtcNow.AddHours(-1)),
      ToTs = Timestamp.FromDateTime(DateTime.UtcNow),
      Limit = 10,
    };

    var ex = await Assert.ThrowsAsync<RpcException>(() => service.SearchSimilarDetections(request, CreateContext()));
    Assert.Equal(StatusCode.InvalidArgument, ex.StatusCode);
  }

  [Fact]
  public async Task ImageProbe_ReturnsUnavailable_UntilEmbedWorkersImplemented()
  {
    var factory = CreateFactory();
    var service = CreateService(factory);

    var ex = await Assert.ThrowsAsync<RpcException>(() => service.SearchSimilarDetections(new SearchSimilarDetectionsRequest
    {
      ImageProbe = new ImageProbe
      {
        Kind = DetectionKind.Person,
        Jpeg = Google.Protobuf.ByteString.CopyFrom([1, 2, 3]),
      },
      FromTs = Timestamp.FromDateTime(DateTime.UtcNow.AddHours(-1)),
      ToTs = Timestamp.FromDateTime(DateTime.UtcNow),
      Limit = 10,
    }, CreateContext()));

    Assert.Equal(StatusCode.Unavailable, ex.StatusCode);
  }

  [Fact]
  public void DiversifyHitsByCamera_InterleavesCameras_WhenOneCameraDominatesScore()
  {
    var hits = new List<(DbDetection Row, float Score)>();
    for (var i = 0; i < 50; i++)
    {
      hits.Add((new DbDetection { Id = i, CameraId = CameraA, DetectedAt = DateTime.UtcNow }, 0.99f - i * 0.001f));
    }
    hits.Add((new DbDetection { Id = 100, CameraId = CameraB, DetectedAt = DateTime.UtcNow }, 0.75f));
    hits.Add((new DbDetection { Id = 101, CameraId = CameraB, DetectedAt = DateTime.UtcNow }, 0.74f));

    // Global top-10 by score would be all cam-a (0.99..); diversification must surface cam-b.
    var selected = AnalyticsServiceImpl.DiversifyHitsByCamera(hits, limit: 10);

    Assert.Equal(10, selected.Count);
    Assert.Contains(selected, h => h.Row.CameraId == CameraB);
    Assert.Equal(8, selected.Count(h => h.Row.CameraId == CameraA));
    Assert.Equal(2, selected.Count(h => h.Row.CameraId == CameraB));
  }

  [Fact]
  public void SelectFaceProbeVectors_KeepsOnlySamplesSimilarToTheNearest()
  {
    float[] nearest = [1f, 0f];
    float[] same = [0.98f, 0.2f];
    float[] other = [0f, 1f];
    var selected = AnalyticsServiceImpl.SelectFaceProbeVectors([nearest, same, other]);
    Assert.Equal(2, selected.Count);
    Assert.Same(nearest, selected[0]);
    Assert.Same(same, selected[1]);
  }

  private static AnalyticsServiceImpl CreateService(IDbContextFactory<AnalyticsDbContext> factory)
    => new(factory, new AnalyticsActivityLog(), new LiveDetectionBroadcaster(), new LiveEventBroadcaster(), null!, null!);

  private static TestDbFactory CreateFactory()
  {
    var options = new DbContextOptionsBuilder<AnalyticsDbContext>()
      .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
      .Options;
    return new TestDbFactory(options);
  }

  private static ServerCallContext CreateContext()
    => TestServerCallContext.Create(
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

  private sealed class TestDbFactory(DbContextOptions<AnalyticsDbContext> options)
    : IDbContextFactory<AnalyticsDbContext>
  {
    public AnalyticsDbContext CreateDbContext() => new(options);
    public Task<AnalyticsDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default)
      => Task.FromResult(new AnalyticsDbContext(options));
  }
}
