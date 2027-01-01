using Grpc.Core;
using Vms.Cfg;
using VmsSingleton.Link;

namespace VmsSingleton.Tests;

// A Node accepts a dynamic integration instance only when its applied local configuration places
// that instance on this node. The check must not wait for the adapter's first heartbeat
// observation, so commands and health probes work as soon as the configuration is applied.
public sealed class LocalIntegrationResolverTests
{
  private const string ServerId = "node-a";
  private const string OtherServerId = "node-b";
  private const string IntegrationId = "sample";
  private const string AppId = "sample-adapter";
  private const string UnknownAppId = "unknown-adapter";

  [Fact]
  public async Task Placement_from_applied_config_is_accepted_without_an_observation()
  {
    var cfg = new FakeCfgClient()
      .Add(IntegrationId, AppId, placementNode: ServerId);
    var resolver = new CfgLocalIntegrationResolver(cfg);

    var resolved = await resolver.ResolveAppIdAsync(AppId, ServerId, default);

    Assert.Equal(AppId, resolved);
    Assert.Equal(0, cfg.ObservationCalls);
  }

  [Fact]
  public async Task Instance_placed_on_another_node_is_refused()
  {
    var cfg = new FakeCfgClient()
      .Add(IntegrationId, AppId, placementNode: OtherServerId);
    var resolver = new CfgLocalIntegrationResolver(cfg);

    var error = await Assert.ThrowsAsync<InvalidOperationException>(
      () => resolver.ResolveAppIdAsync(AppId, ServerId, default));

    Assert.Contains(OtherServerId, error.Message);
  }

  [Fact]
  public async Task Unknown_instance_is_refused()
  {
    var cfg = new FakeCfgClient()
      .Add(IntegrationId, AppId, placementNode: ServerId);
    var resolver = new CfgLocalIntegrationResolver(cfg);

    var error = await Assert.ThrowsAsync<InvalidOperationException>(
      () => resolver.ResolveAppIdAsync(UnknownAppId, ServerId, default));

    Assert.Contains("not placed on this node", error.Message);
  }

  private sealed class FakeCfgClient : CfgService.CfgServiceClient
  {
    private readonly List<(string IntegrationId, string AppId, string PlacementNode)> _instances = [];

    // The resolver must never depend on observations; any call here fails the contract.
    public int ObservationCalls { get; private set; }

    public FakeCfgClient Add(string integrationId, string appId, string placementNode)
    {
      _instances.Add((integrationId, appId, placementNode));
      return this;
    }

    public override AsyncUnaryCall<ListIntegrationsResponse> ListIntegrationsAsync(
      ListIntegrationsRequest request, CallOptions options)
    {
      var response = new ListIntegrationsResponse();
      foreach (var integrationId in _instances.Select(i => i.IntegrationId).Distinct())
      {
        var count = _instances.Count(i => i.IntegrationId == integrationId);
        response.Integrations.Add(new IntegrationSummary
        {
          IntegrationId = integrationId,
          Instances = (uint)count,
        });
      }
      return Unary(response);
    }

    public override AsyncUnaryCall<ListIntegrationInstancesResponse> ListIntegrationInstancesAsync(
      ListIntegrationInstancesRequest request, CallOptions options)
    {
      var response = new ListIntegrationInstancesResponse();
      response.Instances.AddRange(_instances
        .Where(i => i.IntegrationId == request.IntegrationId)
        .Select(i => new IntegrationInstance
        {
          AppId = i.AppId,
          PlacementNode = i.PlacementNode,
        }));
      return Unary(response);
    }

    public override AsyncUnaryCall<ListIntegrationObservationsResponse> ListIntegrationObservationsAsync(
      ListIntegrationObservationsRequest request, CallOptions options)
    {
      ObservationCalls++;
      return Unary(new ListIntegrationObservationsResponse());
    }

    private static AsyncUnaryCall<T> Unary<T>(T response) =>
      new(Task.FromResult(response), Task.FromResult(new Metadata()),
        () => Status.DefaultSuccess, () => [], () => { });
  }
}
