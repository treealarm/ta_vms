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

  private sealed class MutableCfg : CfgService.CfgServiceClient
  {
    public List<MediaServerNode> Servers { get; } = [];

    public override AsyncUnaryCall<ListMediaServersResponse> ListMediaServersAsync(
      ListMediaServersRequest request, CallOptions options) =>
      new(Task.FromResult(new ListMediaServersResponse { Servers = { Servers } }),
        Task.FromResult(new Metadata()),
        () => Status.DefaultSuccess,
        () => [],
        () => { });
  }

  [Fact]
  public async Task Startup_retries_until_the_local_vmscfg_lists_this_node_and_its_fs()
  {
    const string otherServer = "vms-other";
    var cfg = new MutableCfg();
    var registry = new ServerPairRegistry(cfg, OwnServer);

    // Unprovisioned local VmsCfg: the Node's VmsOnvif keeps retrying instead of crashing.
    await Assert.ThrowsAsync<InvalidOperationException>(() => registry.InitAsync());
    cfg.Servers.Add(new MediaServerNode
    {
      ServerId = otherServer, FsId = "vmsfs-other", AnalyticsId = "vmsanalytics-other",
    });
    await Assert.ThrowsAsync<InvalidOperationException>(() => registry.InitAsync());
    cfg.Servers.Add(new MediaServerNode { ServerId = OwnServer, FsId = "", AnalyticsId = "" });
    await Assert.ThrowsAsync<InvalidOperationException>(() => registry.InitAsync());

    cfg.Servers[1] = new MediaServerNode
    {
      ServerId = OwnServer, FsId = OwnFs, AnalyticsId = OwnAnalytics,
    };
    await registry.InitAsync();

    Assert.Equal(OwnAnalytics, registry.AnalyticsId);
    Assert.NotNull(registry.GetFsClient());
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
