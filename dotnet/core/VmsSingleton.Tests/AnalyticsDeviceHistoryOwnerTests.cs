using Grpc.Core;
using Vms.Analytics;

namespace VmsSingleton.Tests;

public class AnalyticsDeviceHistoryOwnerTests
{
  private const string Kind = "camera";
  private const string DeviceId = "11111111-1111-1111-1111-111111111111";
  private const int BatchSize = 500;

  [Fact]
  public async Task ForwardsTheBatchAndReturnsRemaining()
  {
    var client = new FakeAnalyticsClient { Remaining = true };
    var owner = new AnalyticsDeviceHistoryOwner(client);

    Assert.Equal("analytics", owner.Name);
    Assert.True(await owner.PurgeBatchAsync(Kind, DeviceId, BatchSize, default));

    var request = Assert.Single(client.Requests);
    Assert.Equal(Kind, request.SourceKind);
    Assert.Equal(DeviceId, request.SourceId);
    Assert.Equal(BatchSize, request.BatchSize);
  }

  [Fact]
  public async Task UnavailableAnalyticsPropagatesSoTheDeviceStaysDeleting()
  {
    var client = new FakeAnalyticsClient
    {
      Failure = new RpcException(new Status(StatusCode.Unavailable, "analytics down")),
    };
    var owner = new AnalyticsDeviceHistoryOwner(client);

    var ex = await Assert.ThrowsAsync<RpcException>(
      () => owner.PurgeBatchAsync(Kind, DeviceId, BatchSize, default));
    Assert.Equal(StatusCode.Unavailable, ex.StatusCode);
  }

  private sealed class FakeAnalyticsClient : VmsAnalyticsService.VmsAnalyticsServiceClient
  {
    public List<PurgeDeviceHistoryBatchRequest> Requests { get; } = [];
    public bool Remaining { get; set; }
    public Exception? Failure { get; set; }

    public override AsyncUnaryCall<PurgeDeviceHistoryBatchResponse> PurgeDeviceHistoryBatchAsync(
      PurgeDeviceHistoryBatchRequest request, CallOptions options)
    {
      Requests.Add(request);
      if (Failure is not null)
        return new AsyncUnaryCall<PurgeDeviceHistoryBatchResponse>(
          Task.FromException<PurgeDeviceHistoryBatchResponse>(Failure),
          Task.FromResult(new Metadata()),
          () => Status.DefaultSuccess,
          () => [],
          () => { });

      return new AsyncUnaryCall<PurgeDeviceHistoryBatchResponse>(
        Task.FromResult(new PurgeDeviceHistoryBatchResponse { Remaining = Remaining }),
        Task.FromResult(new Metadata()),
        () => Status.DefaultSuccess,
        () => [],
        () => { });
    }
  }
}
