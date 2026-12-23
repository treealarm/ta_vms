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
  private const string CameraD = "eeeeeeee-eeee-eeee-eeee-eeeeeeeeeeee";
  private const string CameraZ = "ffffffff-ffff-ffff-ffff-ffffffffffff";
  private const string CameraLive = "dddddddd-dddd-dddd-dddd-dddddddddddd";
  private const string PersonKind = "person";
  private const string FaceKind = "face";
  private const string Model = "reid";
  private const string NewModel = "reid-new";
  private const string OldModel = "reid-old";
  private const int Limit = 10;
  private const float MinScore = 0.7f;
  private const int ExpiredTimeoutMs = 0;
  private static readonly SearchBudgetOptions Budget = new(100, 20_000, 30_000, 4);

  private static AnalyticsServiceImpl Service(
    AnalyticsPostgres.Fixture fixture, RecentLiveEmbeddingCache? recent = null) =>
    new(fixture.Factory, new AnalyticsActivityLog(), new LiveDetectionBroadcaster(),
      new LiveEventBroadcaster(), null!, null!, workers: null, recentEmbeddings: recent,
      searchStore: new PostgresEmbeddingSearchStore(fixture.Factory, Budget));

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

  [PostgresFact]
  public async Task DetectionProbe_FindsSimilarByEmbedding()
  {
    await using var fixture = await AnalyticsPostgres.OpenAsync();
    if (fixture is null) return;
    var now = DateTime.UtcNow;

    var probeId = await AnalyticsPostgres.InsertDetectionAsync(
      fixture.Factory, CameraA, 10, PersonKind, now.AddMinutes(-5), [1f, 0f], Model);
    var hitId = await AnalyticsPostgres.InsertDetectionAsync(
      fixture.Factory, CameraB, 20, PersonKind, now.AddMinutes(-4), [0.95f, 0.05f], Model);
    await AnalyticsPostgres.InsertDetectionAsync(
      fixture.Factory, CameraC, 30, PersonKind, now.AddMinutes(-3), [-1f, 0f], Model);

    var response = await Service(fixture).SearchSimilarDetections(new SearchSimilarDetectionsRequest
    {
      DetectionProbe = new DetectionIdProbe { DetectionUid = probeId.ToString() },
      FromTs = Timestamp.FromDateTime(now.AddHours(-1)),
      ToTs = Timestamp.FromDateTime(now),
      MinScore = MinScore,
      Limit = Limit,
    }, CreateContext());

    Assert.Equal(2, response.Hits.Count);
    Assert.Contains(response.Hits, h => h.Detection.Uid == probeId.ToString());
    Assert.Contains(response.Hits, h => h.Detection.Uid == hitId.ToString());
    Assert.DoesNotContain(response.Hits, h => h.Detection.CameraId == CameraC);
  }

  [PostgresFact]
  public async Task DetectionProbe_UsesTrackFallback_WhenExactVectorMissing()
  {
    await using var fixture = await AnalyticsPostgres.OpenAsync();
    if (fixture is null) return;
    var anchorTs = DateTime.UtcNow.AddMinutes(-10);

    var probeId = await AnalyticsPostgres.InsertDetectionAsync(
      fixture.Factory, CameraA, 111, PersonKind, anchorTs, null, Model);
    await AnalyticsPostgres.InsertDetectionAsync(
      fixture.Factory, CameraA, 111, PersonKind, anchorTs.AddSeconds(2), [1f, 0f], Model);
    var hitId = await AnalyticsPostgres.InsertDetectionAsync(
      fixture.Factory, CameraZ, 999, PersonKind, anchorTs.AddMinutes(1), [0.9f, 0.1f], Model);

    var response = await Service(fixture).SearchSimilarDetections(new SearchSimilarDetectionsRequest
    {
      DetectionProbe = new DetectionIdProbe { DetectionUid = probeId.ToString() },
      FromTs = Timestamp.FromDateTime(anchorTs.AddMinutes(-5)),
      ToTs = Timestamp.FromDateTime(anchorTs.AddMinutes(30)),
      MinScore = 0.6f,
      Limit = Limit,
    }, CreateContext());

    Assert.Contains(response.Hits, h => h.Detection.Uid == hitId.ToString());
  }

  [PostgresFact]
  public async Task ArchiveProbe_FindsNearestTrackEmbedding()
  {
    await using var fixture = await AnalyticsPostgres.OpenAsync();
    if (fixture is null) return;
    var baseTs = DateTime.UtcNow.AddMinutes(-20);

    await AnalyticsPostgres.InsertDetectionAsync(
      fixture.Factory, CameraA, 42, PersonKind, baseTs.AddSeconds(-3), [1f, 0f], Model);
    await AnalyticsPostgres.InsertDetectionAsync(
      fixture.Factory, CameraA, 42, PersonKind, baseTs.AddSeconds(8), [0.98f, 0.02f], Model);
    var hitId = await AnalyticsPostgres.InsertDetectionAsync(
      fixture.Factory, CameraB, 43, PersonKind, baseTs.AddMinutes(1), [0.9f, 0.1f], Model);

    var response = await Service(fixture).SearchSimilarDetections(new SearchSimilarDetectionsRequest
    {
      ArchiveProbe = new ArchiveTrackProbe
      {
        CameraId = CameraA,
        TrackId = 42,
        Ts = Timestamp.FromDateTime(baseTs),
        Kind = DetectionKind.Person,
      },
      FromTs = Timestamp.FromDateTime(baseTs.AddMinutes(-10)),
      ToTs = Timestamp.FromDateTime(baseTs.AddMinutes(30)),
      MinScore = 0.6f,
      Limit = Limit,
    }, CreateContext());

    Assert.Contains(response.Hits, h => h.Detection.Uid == hitId.ToString());
  }

  [PostgresFact]
  public async Task LiveArchiveProbe_UsesRecentVectorBeforeItHasADetectionRow()
  {
    await using var fixture = await AnalyticsPostgres.OpenAsync();
    if (fixture is null) return;
    var now = DateTime.UtcNow;
    var hitId = await AnalyticsPostgres.InsertDetectionAsync(
      fixture.Factory, CameraB, 43, PersonKind, now.AddMinutes(-1), [0.9f, 0.1f], model: "");

    var recent = new RecentLiveEmbeddingCache();
    recent.Offer(CameraLive, 7, PersonKind, now, [1f, 0f], model: null);

    var response = await Service(fixture, recent).SearchSimilarDetections(
      new SearchSimilarDetectionsRequest
      {
        ArchiveProbe = new ArchiveTrackProbe
        {
          CameraId = CameraLive,
          TrackId = 7,
          Ts = Timestamp.FromDateTime(now),
          Kind = DetectionKind.Person,
        },
        FromTs = Timestamp.FromDateTime(now.AddHours(-1)),
        ToTs = Timestamp.FromDateTime(now.AddMinutes(1)),
        MinScore = 0.6f,
        Limit = Limit,
      }, CreateContext());

    Assert.Contains(response.Hits, h => h.Detection.Uid == hitId.ToString());
  }

  [PostgresFact]
  public async Task DetectionProbe_ComparesOnlyEmbeddingsOfItsOwnModel()
  {
    await using var fixture = await AnalyticsPostgres.OpenAsync();
    if (fixture is null) return;
    var now = DateTime.UtcNow;

    var probeId = await AnalyticsPostgres.InsertDetectionAsync(
      fixture.Factory, CameraA, 10, PersonKind, now.AddMinutes(-5), [1f, 0f], NewModel);
    var hitId = await AnalyticsPostgres.InsertDetectionAsync(
      fixture.Factory, CameraB, 20, PersonKind, now.AddMinutes(-4), [0.95f, 0.05f], NewModel);
    // The same vector from another model, and from a row written before models were recorded: as
    // close as it gets numerically, and still not comparable.
    var otherId = await AnalyticsPostgres.InsertDetectionAsync(
      fixture.Factory, CameraC, 30, PersonKind, now.AddMinutes(-3), [1f, 0f], OldModel);
    var legacyId = await AnalyticsPostgres.InsertDetectionAsync(
      fixture.Factory, CameraD, 40, PersonKind, now.AddMinutes(-2), [1f, 0f], model: "");

    var response = await Service(fixture).SearchSimilarDetections(new SearchSimilarDetectionsRequest
    {
      DetectionProbe = new DetectionIdProbe { DetectionUid = probeId.ToString() },
      FromTs = Timestamp.FromDateTime(now.AddHours(-1)),
      ToTs = Timestamp.FromDateTime(now),
      MinScore = MinScore,
      Limit = Limit,
    }, CreateContext());

    Assert.Contains(response.Hits, h => h.Detection.Uid == hitId.ToString());
    Assert.DoesNotContain(response.Hits,
      h => h.Detection.Uid == otherId.ToString() || h.Detection.Uid == legacyId.ToString());
    Assert.Equal(2u, response.OtherModelCandidates);
  }

  [PostgresFact]
  public async Task DetectionProbe_WithoutAnyEmbedding_ReturnsFailedPrecondition()
  {
    await using var fixture = await AnalyticsPostgres.OpenAsync();
    if (fixture is null) return;
    var now = DateTime.UtcNow;
    var probeId = await AnalyticsPostgres.InsertDetectionAsync(
      fixture.Factory, CameraA, 10, PersonKind, now.AddMinutes(-5), null, Model);

    var ex = await Assert.ThrowsAsync<RpcException>(() =>
      Service(fixture).SearchSimilarDetections(new SearchSimilarDetectionsRequest
      {
        DetectionProbe = new DetectionIdProbe { DetectionUid = probeId.ToString() },
        FromTs = Timestamp.FromDateTime(now.AddHours(-1)),
        ToTs = Timestamp.FromDateTime(now),
        Limit = Limit,
      }, CreateContext()));

    Assert.Equal(StatusCode.FailedPrecondition, ex.StatusCode);
  }

  [PostgresFact]
  public async Task SearchSimilar_IncludesOtherCamera_WhenSameCameraHasDenserHighScores()
  {
    await using var fixture = await AnalyticsPostgres.OpenAsync();
    if (fixture is null) return;
    var now = DateTime.UtcNow;

    var probeId = await AnalyticsPostgres.InsertDetectionAsync(
      fixture.Factory, CameraA, 1, PersonKind, now.AddMinutes(-5), [1f, 0f], Model);
    // Dense near-duplicates on the probe camera — without diversification these fill Limit alone.
    for (var i = 0; i < 30; i++)
    {
      var angle = i * 0.002f;
      await AnalyticsPostgres.InsertDetectionAsync(
        fixture.Factory, CameraA, 1, PersonKind, now.AddMinutes(-4).AddSeconds(i),
        [MathF.Sqrt(1f - angle * angle), angle], Model);
    }
    var otherId = await AnalyticsPostgres.InsertDetectionAsync(
      fixture.Factory, CameraB, 9, PersonKind, now.AddMinutes(-3), [0.8f, 0.6f], Model);

    var response = await Service(fixture).SearchSimilarDetections(new SearchSimilarDetectionsRequest
    {
      DetectionProbe = new DetectionIdProbe { DetectionUid = probeId.ToString() },
      FromTs = Timestamp.FromDateTime(now.AddHours(-1)),
      ToTs = Timestamp.FromDateTime(now.AddMinutes(1)),
      MinScore = 0.5f,
      Limit = Limit,
    }, CreateContext());

    Assert.Contains(response.Hits, h => h.Detection.Uid == otherId.ToString());
    Assert.Contains(response.Hits, h => h.Detection.CameraId == CameraB);
  }

  [PostgresFact]
  public async Task ArchiveProbe_PersonScoresAgainstAllRecentTrackEmbeddings_NotOnlyNearest()
  {
    await using var fixture = await AnalyticsPostgres.OpenAsync();
    if (fixture is null) return;
    var click = DateTime.UtcNow.AddMinutes(-10);

    // Nearest-in-time sample is orthogonal to the true match; a body 8 s later on the same
    // track is the one that actually looks like the other camera.
    await AnalyticsPostgres.InsertDetectionAsync(
      fixture.Factory, CameraA, 12, PersonKind, click.AddSeconds(-1), [1f, 0f], Model);
    await AnalyticsPostgres.InsertDetectionAsync(
      fixture.Factory, CameraA, 12, PersonKind, click.AddSeconds(8), [0f, 1f], Model);
    var hitId = await AnalyticsPostgres.InsertDetectionAsync(
      fixture.Factory, CameraB, 29, PersonKind, click.AddSeconds(7), [0f, 1f], Model);

    var response = await Service(fixture).SearchSimilarDetections(new SearchSimilarDetectionsRequest
    {
      ArchiveProbe = new ArchiveTrackProbe
      {
        CameraId = CameraA,
        TrackId = 12,
        Ts = Timestamp.FromDateTime(click),
        Kind = DetectionKind.Person,
      },
      FromTs = Timestamp.FromDateTime(click.AddMinutes(-5)),
      ToTs = Timestamp.FromDateTime(click.AddMinutes(5)),
      MinScore = MinScore,
      Limit = Limit,
    }, CreateContext());

    Assert.Contains(response.Hits, h => h.Detection.Uid == hitId.ToString());
  }

  [PostgresFact]
  public async Task ArchiveProbe_FaceDoesNotSearchALaterInconsistentIdentityOnTheSameTrack()
  {
    await using var fixture = await AnalyticsPostgres.OpenAsync();
    if (fixture is null) return;
    var click = DateTime.UtcNow.AddMinutes(-10);

    // Clicked crop [1,0]; 15 s later the person-track picked up a different face [0,1].
    await AnalyticsPostgres.InsertDetectionAsync(
      fixture.Factory, CameraA, 6, FaceKind, click.AddSeconds(-6), [1f, 0f], Model);
    await AnalyticsPostgres.InsertDetectionAsync(
      fixture.Factory, CameraA, 6, FaceKind, click.AddSeconds(15), [0f, 1f], Model);
    var otherId = await AnalyticsPostgres.InsertDetectionAsync(
      fixture.Factory, CameraB, 1, FaceKind, click.AddSeconds(7), [0f, 1f], Model);

    var response = await Service(fixture).SearchSimilarDetections(new SearchSimilarDetectionsRequest
    {
      ArchiveProbe = new ArchiveTrackProbe
      {
        CameraId = CameraA,
        TrackId = 6,
        Ts = Timestamp.FromDateTime(click),
        Kind = DetectionKind.Face,
      },
      FromTs = Timestamp.FromDateTime(click.AddMinutes(-5)),
      ToTs = Timestamp.FromDateTime(click.AddMinutes(5)),
      MinScore = MinScore,
      Limit = Limit,
    }, CreateContext());

    Assert.DoesNotContain(response.Hits, h => h.Detection.Uid == otherId.ToString());
  }

  [PostgresFact]
  public async Task ExpiredBudgetReturnsFailedPreconditionWithSearchBudgetDetail()
  {
    await using var fixture = await AnalyticsPostgres.OpenAsync();
    if (fixture is null) return;
    var now = DateTime.UtcNow;
    var probeId = await AnalyticsPostgres.InsertDetectionAsync(
      fixture.Factory, CameraA, 10, PersonKind, now.AddMinutes(-5), [1f, 0f], Model);
    await AnalyticsPostgres.InsertDetectionAsync(
      fixture.Factory, CameraB, 20, PersonKind, now.AddMinutes(-4), [0.95f, 0.05f], Model);

    var expired = new SearchBudgetOptions(
      SearchBudgetOptions.DefaultEfSearch,
      SearchBudgetOptions.DefaultMaxScanTuples,
      ExpiredTimeoutMs,
      SearchBudgetOptions.DefaultOverfetch);
    var service = new AnalyticsServiceImpl(
      fixture.Factory, new AnalyticsActivityLog(), new LiveDetectionBroadcaster(),
      new LiveEventBroadcaster(), null!, null!,
      searchStore: new PostgresEmbeddingSearchStore(fixture.Factory, expired));

    var ex = await Assert.ThrowsAsync<RpcException>(() =>
      service.SearchSimilarDetections(new SearchSimilarDetectionsRequest
      {
        DetectionProbe = new DetectionIdProbe { DetectionUid = probeId.ToString() },
        FromTs = Timestamp.FromDateTime(now.AddHours(-1)),
        ToTs = Timestamp.FromDateTime(now),
        MinScore = MinScore,
        Limit = Limit,
      }, CreateContext()));

    Assert.Equal(StatusCode.FailedPrecondition, ex.StatusCode);
    Assert.Equal("search budget exceeded", ex.Status.Detail);
  }
}
