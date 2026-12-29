using Grpc.Core;
using Vms.Cfg;
using VmsLog;

namespace VmsSingleton.Tests;

// The purge decides from the node registry whether analytics history can exist at all. These
// tests pin the four answers: addressable instances, never existed, historical owner unavailable,
// and the Site profile where archive analytics is explicitly off until plan 47f.
public sealed class AnalyticsDirectoryTests
{
  private const string AnalyticsId = "vmsanalytics";
  private const string HistoricalAnalyticsId = "vmsanalytics-old";

  [Fact]
  public async Task LegacyActiveNode_returnsItsAnalyticsInstances()
  {
    var cfg = new FakeCfg
    {
      Servers =
      {
        new MediaServerNode { ServerId = "vms", AnalyticsId = AnalyticsId },
      },
    };
    var directory = new CfgAnalyticsInstanceDirectory(cfg, AnalyticsAvailability.Available);

    var lookup = await directory.LookupAsync(default);

    Assert.Equal(AnalyticsOwnerOutcome.Instances, lookup.Outcome);
    Assert.Equal([AnalyticsId], lookup.Ids);
    Assert.Equal(0, cfg.NodeCalls);
  }

  [Fact]
  public async Task LegacyWithoutAnyAnalyticsId_neverExisted()
  {
    var cfg = new FakeCfg
    {
      Nodes = { new DeploymentNode { ServerId = "vms", Active = true } },
    };
    var directory = new CfgAnalyticsInstanceDirectory(cfg, AnalyticsAvailability.Available);

    var lookup = await directory.LookupAsync(default);

    Assert.Equal(AnalyticsOwnerOutcome.NeverExisted, lookup.Outcome);
    Assert.Empty(lookup.Ids);
    Assert.Equal(1, cfg.NodeCalls);
  }

  [Fact]
  public async Task LegacyHistoricalPair_isUnavailableNotDone()
  {
    var cfg = new FakeCfg
    {
      Nodes =
      {
        new DeploymentNode { ServerId = "vms-old", Active = false, AnalyticsId = HistoricalAnalyticsId },
      },
    };
    var directory = new CfgAnalyticsInstanceDirectory(cfg, AnalyticsAvailability.Available);

    var lookup = await directory.LookupAsync(default);

    Assert.Equal(AnalyticsOwnerOutcome.Unavailable, lookup.Outcome);
    Assert.Empty(lookup.Ids);
    Assert.Contains("historical", lookup.Reason);
  }

  [Fact]
  public async Task SiteWithNoPairs_hasNeverExistedAnalytics()
  {
    var cfg = new FakeCfg();
    var directory = new CfgAnalyticsInstanceDirectory(cfg, AnalyticsAvailability.UnavailableSite);

    var lookup = await directory.LookupAsync(default);

    Assert.Equal(AnalyticsOwnerOutcome.NeverExisted, lookup.Outcome);
  }

  [Fact]
  public async Task SiteWithActiveTestPair_isUnavailableAndNeverAddressesNodeAnalytics()
  {
    var cfg = new FakeCfg
    {
      Servers =
      {
        new MediaServerNode { ServerId = "test-node", AnalyticsId = AnalyticsId },
      },
      Nodes =
      {
        new DeploymentNode { ServerId = "test-node", Active = true, AnalyticsId = AnalyticsId },
      },
    };
    var directory = new CfgAnalyticsInstanceDirectory(cfg, AnalyticsAvailability.UnavailableSite);

    var lookup = await directory.LookupAsync(default);

    Assert.Equal(AnalyticsOwnerOutcome.Unavailable, lookup.Outcome);
    Assert.Equal(AnalyticsAvailability.SiteUnavailableReason, lookup.Reason);
    Assert.Empty(lookup.Ids);
    var refused = Assert.Throws<InvalidOperationException>(() => directory.ClientFor(AnalyticsId));
    Assert.Equal(AnalyticsAvailability.SiteUnavailableReason, refused.Message);
  }

  [Fact]
  public async Task SiteWithHistoricalPair_isUnavailableAndNeverAddressesNodeAnalytics()
  {
    var cfg = new FakeCfg
    {
      Nodes =
      {
        new DeploymentNode { ServerId = "vms-old", Active = false, AnalyticsId = HistoricalAnalyticsId },
      },
    };
    var directory = new CfgAnalyticsInstanceDirectory(cfg, AnalyticsAvailability.UnavailableSite);

    var lookup = await directory.LookupAsync(default);

    Assert.Equal(AnalyticsOwnerOutcome.Unavailable, lookup.Outcome);
    Assert.Equal(AnalyticsAvailability.SiteUnavailableReason, lookup.Reason);
  }

  private sealed class FakeCfg : CfgService.CfgServiceClient
  {
    public List<MediaServerNode> Servers { get; } = [];
    public List<DeploymentNode> Nodes { get; } = [];
    public int NodeCalls { get; private set; }

    public override AsyncUnaryCall<ListMediaServersResponse> ListMediaServersAsync(
      ListMediaServersRequest request, CallOptions options)
    {
      var response = new ListMediaServersResponse();
      response.Servers.AddRange(Servers);
      return Unary(response);
    }

    public override AsyncUnaryCall<ListNodesResponse> ListNodesAsync(
      Google.Protobuf.WellKnownTypes.Empty request, CallOptions options)
    {
      NodeCalls++;
      var response = new ListNodesResponse();
      response.Nodes.AddRange(Nodes);
      return Unary(response);
    }

    private static AsyncUnaryCall<T> Unary<T>(T response) => new(
      Task.FromResult(response),
      Task.FromResult(new Metadata()),
      () => Status.DefaultSuccess,
      () => [],
      () => { });
  }
}
