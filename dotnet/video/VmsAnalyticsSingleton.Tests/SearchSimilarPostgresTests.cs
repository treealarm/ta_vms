using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using Grpc.Core.Testing;
using Vms.Analytics;

namespace VmsAnalyticsSingleton.Tests;

[Collection("analytics-postgres")]
public sealed class SearchSimilarPostgresTests
{
  private const string CameraA = "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa";
  private const string CameraB = "bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb";
  private const string CameraC = "cccccccc-cccc-cccc-cccc-cccccccccccc";
  private const string PersonKind = "person";
  private const string Model = "reid";
  private const int Limit = 10;
  private const float MinScore = 0.7f;

  private static AnalyticsServiceImpl Service(AnalyticsPostgres.Fixture fixture) =>
    new(fixture.Factory, new AnalyticsActivityLog(), new LiveDetectionBroadcaster(),
      new LiveEventBroadcaster(), null!, null!);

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

  [PostgresFact]
  public async Task SearchWorksOnVectorColumnWithTimeAndCameraFilters()
  {
    await using var fixture = await AnalyticsPostgres.OpenAsync();
    if (fixture is null) return;
    var now = DateTime.UtcNow;

    var probeUid = await AnalyticsPostgres.InsertDetectionAsync(
      fixture.Factory, CameraA, 10, PersonKind, now.AddMinutes(-5), [1f, 0f], Model, "obj-a");
    var hitUid = await AnalyticsPostgres.InsertDetectionAsync(
      fixture.Factory, CameraB, 20, PersonKind, now.AddMinutes(-4), [0.95f, 0.05f], Model, "obj-b");
    await AnalyticsPostgres.InsertDetectionAsync(
      fixture.Factory, CameraC, 30, PersonKind, now.AddMinutes(-3), [-1f, 0f], Model, "obj-c");

    var service = Service(fixture);

    var all = await service.SearchSimilarDetections(new SearchSimilarDetectionsRequest
    {
      DetectionProbe = new DetectionIdProbe { DetectionUid = probeUid.ToString() },
      FromTs = Timestamp.FromDateTime(now.AddHours(-1)),
      ToTs = Timestamp.FromDateTime(now),
      MinScore = MinScore,
      Limit = Limit,
    }, CreateContext());
    Assert.Contains(all.Hits, h => h.Detection.Uid == probeUid.ToString());
    Assert.Contains(all.Hits, h => h.Detection.Uid == hitUid.ToString());
    Assert.DoesNotContain(all.Hits, h => h.Detection.CameraId == CameraC);

    var cameraFiltered = await service.SearchSimilarDetections(new SearchSimilarDetectionsRequest
    {
      DetectionProbe = new DetectionIdProbe { DetectionUid = probeUid.ToString() },
      FromTs = Timestamp.FromDateTime(now.AddHours(-1)),
      ToTs = Timestamp.FromDateTime(now),
      MinScore = MinScore,
      Limit = Limit,
      CameraIds = { CameraB },
    }, CreateContext());
    var cameraHit = Assert.Single(cameraFiltered.Hits);
    Assert.Equal(hitUid.ToString(), cameraHit.Detection.Uid);

    var timeFiltered = await service.SearchSimilarDetections(new SearchSimilarDetectionsRequest
    {
      DetectionProbe = new DetectionIdProbe { DetectionUid = probeUid.ToString() },
      FromTs = Timestamp.FromDateTime(now.AddMinutes(-4).AddSeconds(-30)),
      ToTs = Timestamp.FromDateTime(now),
      MinScore = MinScore,
      Limit = Limit,
    }, CreateContext());
    var timeHit = Assert.Single(timeFiltered.Hits);
    Assert.Equal(hitUid.ToString(), timeHit.Detection.Uid);
  }
}
