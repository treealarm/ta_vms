using Grpc.Core;
using Vms.Cfg;

namespace VmsOnvif.Tests;

public sealed class AnalyticsRoutingTests
{
  private const string OwnServer = "vms-hall";
  private const string OwnFs = "vmsfs-hall";
  private const string OwnAnalytics = "vmsanalytics-hall";

  private sealed class FakeCfg(Vms.Cfg.MediaServerNode own) : CfgService.CfgServiceClient
  {
    public override AsyncUnaryCall<ListMediaServersResponse> ListMediaServersAsync(
      ListMediaServersRequest request, CallOptions options) =>
      new(Task.FromResult(new ListMediaServersResponse { Servers = { own } }),
        Task.FromResult(new Metadata()),
        () => Status.DefaultSuccess,
        () => [],
        () => { });
  }

  [Fact]
  public async Task RegistryExposesTheAnalyticsInstanceOfItsOwnNode()
  {
    var registry = new ServerPairRegistry(
      new FakeCfg(new MediaServerNode
      {
        ServerId = OwnServer,
        FsId = OwnFs,
        AnalyticsId = OwnAnalytics,
      }),
      OwnServer);

    await registry.InitAsync();

    Assert.Equal(OwnAnalytics, registry.AnalyticsId);
    Assert.Equal(OwnFs, registry.GetFsClient() is not null ? OwnFs : null);
  }

  [Fact]
  public async Task NodeNamingNoAnalyticsHasNoForwardingTarget()
  {
    var registry = new ServerPairRegistry(
      new FakeCfg(new MediaServerNode { ServerId = OwnServer, FsId = OwnFs, AnalyticsId = "" }),
      OwnServer);

    await registry.InitAsync();

    Assert.Equal(string.Empty, registry.AnalyticsId);
    Assert.Null(registry.AnalyticsClient);
  }
}
