using Google.Protobuf;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using Microsoft.Extensions.Logging.Abstractions;
using Vms.Analytics;

namespace web_srv.Tests;

public sealed class AnalyticsRouterTests
{
  private const string AnalyticsA = "vmsanalytics-a";
  private const string AnalyticsB = "vmsanalytics-b";
  private const string CameraId = "11111111-1111-1111-1111-111111111111";
  private const string DetectionUid = "22222222-2222-2222-2222-222222222222";
  private const string ServerA = "vms-a";
  private const string ServerB = "vms-b";

  private static AnalyticsRouter Create(
    FakeDirectory directory, FakeCameraResolver? cameras = null) =>
    new(directory, cameras ?? new FakeCameraResolver(), NullLogger<AnalyticsRouter>.Instance);

  [Fact]
  public async Task ListRetriesTheNextInstanceWhenOneIsUnavailable()
  {
    var first = new FakeAnalyticsClient
    {
      Failure = new RpcException(new Status(StatusCode.Unavailable, "down")),
    };
    var second = new FakeAnalyticsClient
    {
      ListResponse = new ListDetectionsResponse { Detections = { new Detection { Uid = DetectionUid } } },
    };
    var directory = new FakeDirectory(AnalyticsA, AnalyticsB);
    directory.Clients[AnalyticsA] = first;
    directory.Clients[AnalyticsB] = second;

    var response = await Create(directory).ListDetectionsAsync(new ListDetectionsRequest(), default);

    Assert.Equal(DetectionUid, Assert.Single(response.Detections).Uid);
    Assert.Equal(1, first.ListCalls);
    Assert.Equal(1, second.ListCalls);
  }

  [Fact]
  public async Task EmptyDirectoryThrowsNotReadyInsteadOfEmptyResult()
  {
    var router = Create(new FakeDirectory());
    await Assert.ThrowsAsync<ServiceNotReadyException>(
      () => router.ListDetectionsAsync(new ListDetectionsRequest(), default));
  }

  [Fact]
  public async Task DisabledProfileReportsUnavailableWithoutAskingANode()
  {
    const string reason = VmsLog.AnalyticsAvailability.SiteUnavailableReason;
    var directory = new FakeDirectory(AnalyticsA)
    {
      UnavailableReason = reason,
    };
    directory.Clients[AnalyticsA] = new FakeAnalyticsClient();
    var resolver = new FakeCameraResolver { ServerId = ServerA };
    directory.ServerToAnalytics[ServerA] = AnalyticsA;
    var router = Create(directory, resolver);

    Assert.False(router.Available);
    Assert.Equal(reason, router.UnavailableReason);
    Assert.Null(await router.AnalyticsIdForCameraAsync(CameraId, default));
    var error = await Assert.ThrowsAsync<ServiceNotReadyException>(
      () => router.ListDetectionsAsync(new ListDetectionsRequest(), default));
    Assert.Equal(reason, error.Message);
    await Assert.ThrowsAsync<ServiceNotReadyException>(
      () => router.GetAnalyticsActivityAsync(10, default));
    Assert.Equal(0, directory.AllIdsCalls);
    Assert.Equal(0, directory.Clients[AnalyticsA].ListCalls);
  }

  [Fact]
  public async Task LiveStreamReportsUnavailableInsteadOfHangingAnEmptyStream()
  {
    const string reason = VmsLog.AnalyticsAvailability.SiteUnavailableReason;
    var directory = new FakeDirectory(AnalyticsA) { UnavailableReason = reason };
    var controller = new AnalyticsLiveController(
      new AnalyticsLiveFanout(directory, NullLogger<AnalyticsLiveFanout>.Instance), null!);

    var error = await Assert.ThrowsAsync<ServiceNotReadyException>(() => controller.Live(default));
    Assert.Equal(reason, error.Message);
    await Assert.ThrowsAsync<ServiceNotReadyException>(() => controller.LiveEvents(default));
  }

  [Fact]
  public async Task CropBytesAreFetchedFromTheOriginNodeNamedByMetadata()
  {
    var local = new FakeAnalyticsClient
    {
      CropResponse = new GetDetectionCropResponse { CameraId = CameraId, ServerId = ServerB },
    };
    var owner = new FakeAnalyticsClient
    {
      CropResponse = new GetDetectionCropResponse
      {
        CameraId = CameraId,
        ServerId = ServerB,
        Jpeg = ByteString.CopyFrom([1, 2, 3]),
      },
    };
    var directory = new FakeDirectory(AnalyticsA, AnalyticsB);
    directory.Clients[AnalyticsA] = local;
    directory.Clients[AnalyticsB] = owner;
    directory.ServerToAnalytics[ServerB] = AnalyticsB;

    var response = await Create(directory).GetDetectionCropAsync(DetectionUid, default);

    Assert.Equal([1, 2, 3], response.Jpeg.ToByteArray());
    Assert.Equal(1, local.CropCalls);
    Assert.Equal(1, owner.CropCalls);
  }

  [Fact]
  public async Task CropOnTheAnsweringOwnersInstanceIsNotRequestedTwice()
  {
    var local = new FakeAnalyticsClient
    {
      CropResponse = new GetDetectionCropResponse
      {
        CameraId = CameraId,
        ServerId = ServerA,
        Jpeg = ByteString.CopyFrom([9]),
      },
    };
    var other = new FakeAnalyticsClient();
    var directory = new FakeDirectory(AnalyticsA, AnalyticsB);
    directory.Clients[AnalyticsA] = local;
    directory.Clients[AnalyticsB] = other;
    directory.ServerToAnalytics[ServerA] = AnalyticsA;

    var response = await Create(directory).GetDetectionCropAsync(DetectionUid, default);

    Assert.Equal([9], response.Jpeg.ToByteArray());
    Assert.Equal(0, other.CropCalls);
  }

  [Fact]
  public async Task UnknownDetectionReturnsEmptyMetadataWithoutAskingAnOwner()
  {
    var local = new FakeAnalyticsClient { CropResponse = new GetDetectionCropResponse() };
    var other = new FakeAnalyticsClient();
    var directory = new FakeDirectory(AnalyticsA, AnalyticsB);
    directory.Clients[AnalyticsA] = local;
    directory.Clients[AnalyticsB] = other;

    var response = await Create(directory).GetDetectionCropAsync(DetectionUid, default);

    Assert.Empty(response.CameraId);
    Assert.Equal(0, other.CropCalls);
  }

  [Fact]
  public async Task DetectionProbeSearchIsRoutedToTheDetectionsOriginNode()
  {
    var local = new FakeAnalyticsClient
    {
      CropResponse = new GetDetectionCropResponse { CameraId = CameraId, ServerId = ServerB },
    };
    var owner = new FakeAnalyticsClient
    {
      CropResponse = new GetDetectionCropResponse { CameraId = CameraId, ServerId = ServerB },
      SearchResponse = new SearchSimilarDetectionsResponse { OtherModelCandidates = 2 },
    };
    var directory = new FakeDirectory(AnalyticsA, AnalyticsB);
    directory.Clients[AnalyticsA] = local;
    directory.Clients[AnalyticsB] = owner;
    directory.ServerToAnalytics[ServerB] = AnalyticsB;
    var request = new SearchSimilarDetectionsRequest
    {
      DetectionProbe = new DetectionIdProbe { DetectionUid = DetectionUid },
      FromTs = Timestamp.FromDateTime(new DateTime(2026, 12, 23, 10, 0, 0, DateTimeKind.Utc)),
      ToTs = Timestamp.FromDateTime(new DateTime(2026, 12, 23, 11, 0, 0, DateTimeKind.Utc)),
    };

    var response = await Create(directory).SearchSimilarDetectionsAsync(request, default);

    Assert.Equal(2u, response.OtherModelCandidates);
    Assert.Equal(0, local.SearchCalls);
    Assert.Equal(1, owner.SearchCalls);
  }

  [Fact]
  public async Task ImageProbeTriesAnotherInstanceWhenTheFirstHasNoWorker()
  {
    var noWorker = new FakeAnalyticsClient
    {
      SearchFailure = new RpcException(new Status(StatusCode.FailedPrecondition, "kind space unavailable")),
    };
    var withWorker = new FakeAnalyticsClient
    {
      SearchResponse = new SearchSimilarDetectionsResponse { OtherModelCandidates = 1 },
    };
    var directory = new FakeDirectory(AnalyticsA, AnalyticsB);
    directory.Clients[AnalyticsA] = noWorker;
    directory.Clients[AnalyticsB] = withWorker;
    var request = new SearchSimilarDetectionsRequest
    {
      ImageProbe = new ImageProbe { Jpeg = ByteString.CopyFrom([1]), Kind = DetectionKind.Person },
      FromTs = Timestamp.FromDateTime(new DateTime(2026, 12, 23, 10, 0, 0, DateTimeKind.Utc)),
      ToTs = Timestamp.FromDateTime(new DateTime(2026, 12, 23, 11, 0, 0, DateTimeKind.Utc)),
    };

    var response = await Create(directory).SearchSimilarDetectionsAsync(request, default);

    Assert.Equal(1u, response.OtherModelCandidates);
    Assert.Equal(1, noWorker.SearchCalls);
    Assert.Equal(1, withWorker.SearchCalls);
  }

  [Fact]
  public async Task ActivityIsMergedNewestFirstAndUnavailableInstanceIsSkipped()
  {
    Timestamp Ts(int minute) =>
      Timestamp.FromDateTime(new DateTime(2026, 12, 23, 12, minute, 0, DateTimeKind.Utc));
    var a = new FakeAnalyticsClient
    {
      ActivityResponse = new GetAnalyticsActivityResponse
      {
        Events =
        {
          new AnalyticsActivityEntry { CameraId = "a-1", DetectedAt = Ts(1) },
          new AnalyticsActivityEntry { CameraId = "a-3", DetectedAt = Ts(3) },
        },
      },
    };
    var b = new FakeAnalyticsClient
    {
      Failure = new RpcException(new Status(StatusCode.Unavailable, "down")),
    };
    var directory = new FakeDirectory(AnalyticsA, AnalyticsB);
    directory.Clients[AnalyticsA] = a;
    directory.Clients[AnalyticsB] = b;

    var response = await Create(directory).GetAnalyticsActivityAsync(2, default);

    Assert.Equal(["a-3", "a-1"], response.Events.Select(e => e.CameraId));
  }

  [Fact]
  public async Task MotionEstimateSkipsANodeWithoutWorkers()
  {
    var noWorker = new FakeAnalyticsClient
    {
      MotionResponse = new EstimateGlobalMotionResponse { Success = false, Error = "no analytics workers configured" },
    };
    var withWorker = new FakeAnalyticsClient
    {
      MotionResponse = new EstimateGlobalMotionResponse { Success = true, Dx = 1.5f },
    };
    var directory = new FakeDirectory(AnalyticsA, AnalyticsB);
    directory.Clients[AnalyticsA] = noWorker;
    directory.Clients[AnalyticsB] = withWorker;

    var response = await Create(directory).EstimateGlobalMotionAsync(
      new EstimateGlobalMotionRequest(), default);

    Assert.True(response.Success);
    Assert.Equal(1.5f, response.Dx);
    Assert.Equal(1, noWorker.MotionCalls);
    Assert.Equal(1, withWorker.MotionCalls);
  }

  internal sealed class FakeDirectory(params string[] ids) : IAnalyticsDirectory
  {
    public string? UnavailableReason { get; set; }
    public int AllIdsCalls { get; private set; }
    public List<string> Ids { get; } = [.. ids];
    public Dictionary<string, FakeAnalyticsClient> Clients { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, string> ServerToAnalytics { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Exception? Failure { get; set; }

    public IReadOnlyList<string> AllAnalyticsIds
    {
      get
      {
        AllIdsCalls++;
        return Failure is not null ? throw Failure : Ids;
      }
    }

    public string? AnalyticsIdForServer(string? serverId) =>
      serverId is not null && ServerToAnalytics.TryGetValue(serverId, out var id) ? id : null;

    public VmsAnalyticsService.VmsAnalyticsServiceClient ClientFor(string analyticsId) =>
      Clients[analyticsId];
  }

  internal sealed class FakeCameraResolver : ICameraNodeResolver
  {
    public string? ServerId { get; set; }

    public Task<string> ResolveServerIdAsync(string cameraId, CancellationToken ct) =>
      ServerId is null
        ? Task.FromException<string>(new InvalidOperationException("Camera is unknown"))
        : Task.FromResult(ServerId);
  }

  internal sealed class FakeAnalyticsClient : VmsAnalyticsService.VmsAnalyticsServiceClient
  {
    public ListDetectionsResponse ListResponse { get; set; } = new();
    public GetDetectionCropResponse CropResponse { get; set; } = new();
    public SearchSimilarDetectionsResponse SearchResponse { get; set; } = new();
    public GetAnalyticsActivityResponse ActivityResponse { get; set; } = new();
    public EstimateGlobalMotionResponse MotionResponse { get; set; } = new();
    public Exception? Failure { get; set; }
    public Exception? SearchFailure { get; set; }
    public int ListCalls { get; private set; }
    public int CropCalls { get; private set; }
    public int SearchCalls { get; private set; }
    public int MotionCalls { get; private set; }

    public override AsyncUnaryCall<ListDetectionsResponse> ListDetectionsAsync(
      ListDetectionsRequest request, CallOptions options)
    {
      ListCalls++;
      return Unary(Failure, ListResponse);
    }

    public override AsyncUnaryCall<GetDetectionCropResponse> GetDetectionCropAsync(
      GetDetectionCropRequest request, CallOptions options)
    {
      CropCalls++;
      return Unary(Failure, CropResponse);
    }

    public override AsyncUnaryCall<SearchSimilarDetectionsResponse> SearchSimilarDetectionsAsync(
      SearchSimilarDetectionsRequest request, CallOptions options)
    {
      SearchCalls++;
      return Unary(SearchFailure ?? Failure, SearchResponse);
    }

    public override AsyncUnaryCall<GetAnalyticsActivityResponse> GetAnalyticsActivityAsync(
      GetAnalyticsActivityRequest request, CallOptions options) =>
      Unary(Failure, ActivityResponse);

    public override AsyncUnaryCall<EstimateGlobalMotionResponse> EstimateGlobalMotionAsync(
      EstimateGlobalMotionRequest request, CallOptions options)
    {
      MotionCalls++;
      return Unary(Failure, MotionResponse);
    }

    internal static AsyncUnaryCall<T> Unary<T>(Exception? failure, T value) =>
      new(failure is not null
          ? Task.FromException<T>(failure)
          : Task.FromResult(value),
        Task.FromResult(new Metadata()),
        () => Status.DefaultSuccess,
        () => [],
        () => { });
  }
}
