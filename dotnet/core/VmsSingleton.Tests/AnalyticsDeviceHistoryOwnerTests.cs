using Grpc.Core;
using Microsoft.Extensions.Logging.Abstractions;
using Vms.Analytics;

namespace VmsSingleton.Tests;

public class AnalyticsDeviceHistoryOwnerTests
{
  private const string Kind = "camera";
  private const string DeviceId = "11111111-1111-1111-1111-111111111111";
  private const int BatchSize = 500;

  [Fact]
  public async Task ForwardsTheBatchToEveryInstanceAndReturnsRemainingIfAnyHasMore()
  {
    var first = new FakeAnalyticsClient { Remaining = false };
    var second = new FakeAnalyticsClient { Remaining = true };
    var directory = new FakeDirectory("vmsanalytics", "vmsanalytics-hall")
    {
      Clients =
      {
        ["vmsanalytics"] = first,
        ["vmsanalytics-hall"] = second,
      },
    };
    var owner = new AnalyticsDeviceHistoryOwner(directory, NullLogger<AnalyticsDeviceHistoryOwner>.Instance);

    Assert.Equal("analytics", owner.Name);
    Assert.True(await owner.PurgeBatchAsync(Kind, DeviceId, BatchSize, default));

    foreach (var client in new[] { first, second })
    {
      var request = Assert.Single(client.Requests);
      Assert.Equal(Kind, request.SourceKind);
      Assert.Equal(DeviceId, request.SourceId);
      Assert.Equal(BatchSize, request.BatchSize);
    }
    Assert.Equal(1, directory.Calls);
  }

  [Fact]
  public async Task AllAnsweredWithoutRemainingReportsDone()
  {
    var directory = new FakeDirectory("vmsanalytics", "vmsanalytics-hall")
    {
      Clients =
      {
        ["vmsanalytics"] = new FakeAnalyticsClient { Remaining = false },
        ["vmsanalytics-hall"] = new FakeAnalyticsClient { Remaining = false },
      },
    };
    var owner = new AnalyticsDeviceHistoryOwner(directory, NullLogger<AnalyticsDeviceHistoryOwner>.Instance);

    Assert.False(await owner.PurgeBatchAsync(Kind, DeviceId, BatchSize, default));
  }

  [Fact]
  public async Task UnavailableInstanceKeepsTheDeviceDeletingInsteadOfThrowing()
  {
    var healthy = new FakeAnalyticsClient { Remaining = false };
    var failing = new FakeAnalyticsClient
    {
      Failure = new RpcException(new Status(StatusCode.Unavailable, "analytics down")),
    };
    var directory = new FakeDirectory("vmsanalytics", "vmsanalytics-hall")
    {
      Clients =
      {
        ["vmsanalytics"] = healthy,
        ["vmsanalytics-hall"] = failing,
      },
    };
    var owner = new AnalyticsDeviceHistoryOwner(directory, NullLogger<AnalyticsDeviceHistoryOwner>.Instance);

    Assert.True(await owner.PurgeBatchAsync(Kind, DeviceId, BatchSize, default));
    Assert.Single(healthy.Requests);
    Assert.Single(failing.Requests);
  }

  [Fact]
  public async Task NoAnalyticsEverConfiguredMeansThereIsNothingToPurge()
  {
    var directory = new FakeDirectory { Outcome = AnalyticsOwnerLookup.NeverExisted };
    var owner = new AnalyticsDeviceHistoryOwner(directory, NullLogger<AnalyticsDeviceHistoryOwner>.Instance);

    Assert.False(await owner.PurgeBatchAsync(Kind, DeviceId, BatchSize, default));
  }

  [Fact]
  public async Task UnavailableOwnerKeepsTheDeviceDeletingInsteadOfReportingSuccess()
  {
    var directory = new FakeDirectory
    {
      Outcome = AnalyticsOwnerLookup.Unavailable("historical analytics owner is not active"),
    };
    var owner = new AnalyticsDeviceHistoryOwner(directory, NullLogger<AnalyticsDeviceHistoryOwner>.Instance);

    Assert.True(await owner.PurgeBatchAsync(Kind, DeviceId, BatchSize, default));
    Assert.Equal(1, directory.Calls);
  }

  [Fact]
  public async Task FailingDirectoryKeepsTheDeviceDeleting()
  {
    var directory = new FakeDirectory { Failure = new RpcException(new Status(StatusCode.Unavailable, "vmscfg down")) };
    var owner = new AnalyticsDeviceHistoryOwner(directory, NullLogger<AnalyticsDeviceHistoryOwner>.Instance);

    Assert.True(await owner.PurgeBatchAsync(Kind, DeviceId, BatchSize, default));
  }

  private sealed class FakeDirectory(params string[] ids) : IAnalyticsInstanceDirectory
  {
    public List<string> Ids { get; } = [.. ids];
    public AnalyticsOwnerLookup? Outcome { get; set; }
    public Dictionary<string, VmsAnalyticsService.VmsAnalyticsServiceClient> Clients { get; } = [];
    public Exception? Failure { get; set; }
    public int Calls { get; private set; }

    public Task<AnalyticsOwnerLookup> LookupAsync(CancellationToken ct)
    {
      Calls++;
      if (Failure is not null)
        return Task.FromException<AnalyticsOwnerLookup>(Failure);
      return Task.FromResult(Outcome ?? AnalyticsOwnerLookup.OfInstances(Ids));
    }

    public VmsAnalyticsService.VmsAnalyticsServiceClient ClientFor(string analyticsId) =>
      Clients[analyticsId];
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
