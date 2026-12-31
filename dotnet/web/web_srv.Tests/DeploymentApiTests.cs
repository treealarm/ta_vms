using System.Net;
using System.Text.Json;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Vms.Cfg;
using VmsLog;

namespace web_srv.Tests;

// The deployment API while the node registry is starting, failing, hanging after a success and
// recovering. The dependent request is the protected /api/deployment/nodes action, not only the
// always-open health endpoint.
[Collection("WebApiHost")]
public sealed class DeploymentApiTests : IDisposable
{
  private const string SiteId = "11111111-1111-1111-1111-111111111111";
  private const string ActiveServerId = "test-node";
  private const string InactiveServerId = "imported";
  private const string FsId = "fs-test";
  private const string OnvifId = "onvif-test";
  private const string LoggerId = "logger-test";
  private const string UnknownStatus = "unknown";
  private static readonly DateTime EnrolledAtUtc = new(2026, 12, 29, 10, 0, 0, DateTimeKind.Utc);

  private static readonly string[] EnvNames =
  [
    "APP_ID", "DAPR_LOGGER_APP_ID", "DAPR_CFG_APP_ID", "DAPR_MAP_APP_ID",
    "DAPR_SINGLETON_APP_ID", "DAPR_UTILS_APP_ID", "DAPR_PTZ_TRACKING_APP_ID",
    "VMS_WHEP_SESSION_KEY", "WEB_VMS_PORT", "KEYCLOAK_URL", "TAVMS_ROLE", "DAPR_STATE_STORE_NAME",
  ];

  private readonly Dictionary<string, string?> _savedEnv =
    EnvNames.ToDictionary(n => n, Environment.GetEnvironmentVariable, StringComparer.Ordinal);

  public DeploymentApiTests()
  {
    Environment.SetEnvironmentVariable("APP_ID", "web-vms-test");
    Environment.SetEnvironmentVariable("DAPR_LOGGER_APP_ID", "vmslogger");
    Environment.SetEnvironmentVariable("DAPR_CFG_APP_ID", "vmscfg");
    Environment.SetEnvironmentVariable("DAPR_MAP_APP_ID", "vmsmap");
    Environment.SetEnvironmentVariable("DAPR_SINGLETON_APP_ID", "vmssingleton");
    Environment.SetEnvironmentVariable("DAPR_UTILS_APP_ID", "vmsutils");
    Environment.SetEnvironmentVariable("DAPR_PTZ_TRACKING_APP_ID", "vmsptztrackingsingleton");
    Environment.SetEnvironmentVariable("VMS_WHEP_SESSION_KEY", Convert.ToBase64String(new byte[32]));
    Environment.SetEnvironmentVariable("WEB_VMS_PORT", "5134");
    Environment.SetEnvironmentVariable("KEYCLOAK_URL", string.Empty);
    Environment.SetEnvironmentVariable("TAVMS_ROLE", string.Empty);
    Environment.SetEnvironmentVariable("DAPR_STATE_STORE_NAME", "statestore");
  }

  public void Dispose()
  {
    foreach (var (name, value) in _savedEnv)
      Environment.SetEnvironmentVariable(name, value);
  }

  private sealed class InvokerFactory : IServiceInvokerFactory
  {
    public CallInvoker Get(string appId) => throw new NotSupportedException(appId);
  }

  private sealed class ScriptedCfg : CfgService.CfgServiceClient
  {
    private readonly object _lock = new();
    private Func<CallOptions, Task<ListMediaServersResponse>> _list =
      _ => Task.FromException<ListMediaServersResponse>(
        new RpcException(new Status(StatusCode.Unavailable, "vmscfg down")));

    public List<DeploymentNode> Nodes { get; } = [];
    public int ListCalls { get; private set; }

    public void Script(Func<CallOptions, Task<ListMediaServersResponse>> list)
    {
      lock (_lock) _list = list;
    }

    public override AsyncUnaryCall<ListMediaServersResponse> ListMediaServersAsync(
      ListMediaServersRequest request, CallOptions options)
    {
      Func<CallOptions, Task<ListMediaServersResponse>> list;
      lock (_lock)
      {
        ListCalls++;
        list = _list;
      }
      return Unary(list(options));
    }

    public override AsyncUnaryCall<Deployment> GetDeploymentAsync(Empty request, CallOptions options)
    {
      var deployment = new Deployment
      {
        Distributed = true,
        SiteId = SiteId,
        LegacyJoin = false,
      };
      deployment.Roles.Add("site");
      return Unary(Task.FromResult(deployment));
    }

    public override AsyncUnaryCall<ListNodesResponse> ListNodesAsync(Empty request, CallOptions options)
    {
      var response = new ListNodesResponse();
      response.Nodes.AddRange(Nodes);
      return Unary(Task.FromResult(response));
    }

    private static AsyncUnaryCall<T> Unary<T>(Task<T> response) => new(
      response,
      Task.FromResult(new Metadata()),
      () => Status.DefaultSuccess,
      () => [],
      () => { });
  }

  private sealed class ApiFactory : WebApplicationFactory<web_srv.Controllers.HealthController>
  {
    public ScriptedCfg Cfg { get; } = new();
    public ServerPairRegistry Registry { get; private set; } = null!;

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
      builder.ConfigureTestServices(services =>
      {
        services.RemoveAll<CfgService.CfgServiceClient>();
        services.AddSingleton<CfgService.CfgServiceClient>(Cfg);

        var initializers = services
          .Where(d => d.ServiceType == typeof(IHostedService)
            && (d.ImplementationType == typeof(ServerPairInitializer)
              || d.ImplementationInstance is ServerPairInitializer))
          .ToList();
        foreach (var descriptor in initializers)
          services.Remove(descriptor);

        services.RemoveAll<ServerPairRegistry>();
        Registry = new ServerPairRegistry(Cfg, NullLogger<ServerPairRegistry>.Instance, new InvokerFactory())
        {
          RefreshBudget = TimeSpan.FromMilliseconds(80),
        };
        services.AddSingleton(Registry);
        var initializer = new ServerPairInitializer(Registry, NullLogger<ServerPairInitializer>.Instance)
        {
          RetryDelay = TimeSpan.FromMilliseconds(20),
          RefreshInterval = TimeSpan.FromMilliseconds(20),
        };
        services.AddSingleton(initializer);
        services.AddSingleton<IHostedService>(initializer);
      });
    }
  }

  private static ListMediaServersResponse ActiveServerResponse() => new()
  {
    Servers =
    {
      new MediaServerNode
      {
        ServerId = ActiveServerId, FsId = FsId, OnvifId = OnvifId, LoggerId = LoggerId,
        AnalyticsId = "analytics-test", Status = UnknownStatus,
      },
    },
  };

  private static async Task WaitUntilAsync(Func<Task<bool>> condition, string what)
  {
    var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
    while (DateTime.UtcNow < deadline)
    {
      if (await condition()) return;
      await Task.Delay(20);
    }
    Assert.Fail($"Timed out waiting for: {what}");
  }

  [Fact]
  public async Task Protected_nodes_request_reports_not_ready_and_recovers_in_either_order()
  {
    using var factory = new ApiFactory();
    factory.Cfg.Nodes.Add(new DeploymentNode
    {
      ServerId = ActiveServerId, Name = ActiveServerId, Active = true, AnalyticsId = "analytics-test",
      EnrolledAt = Timestamp.FromDateTime(EnrolledAtUtc),
    });
    factory.Cfg.Nodes.Add(new DeploymentNode
    {
      ServerId = InactiveServerId, Name = InactiveServerId, Active = false,
      EnrolledAt = Timestamp.FromDateTime(EnrolledAtUtc),
    });
    using var client = factory.CreateClient();

    await WaitUntilAsync(async () =>
      (await client.GetAsync("/api/deployment/nodes")).StatusCode == HttpStatusCode.ServiceUnavailable,
      "the protected request to report VmsCfg not ready");
    var unavailable = await client.GetAsync("/api/deployment/nodes");
    Assert.Equal(HttpStatusCode.ServiceUnavailable, unavailable.StatusCode);
    Assert.Contains("VmsCfg", await unavailable.Content.ReadAsStringAsync());

    // The deployment identity endpoint is AllowNotReady and answers independently while the node
    // registry is still unavailable; the browser can receive either order.
    var deploymentResponse = await client.GetAsync("/api/deployment");
    Assert.Equal(HttpStatusCode.OK, deploymentResponse.StatusCode);
    using (var deploymentJson = JsonDocument.Parse(await deploymentResponse.Content.ReadAsStringAsync()))
    {
      Assert.Equal(SiteId, deploymentJson.RootElement.GetProperty("siteId").GetString());
      Assert.False(deploymentJson.RootElement.GetProperty("legacyJoin").GetBoolean());
    }

    factory.Cfg.Script(_ => Task.FromResult(ActiveServerResponse()));
    await WaitUntilAsync(async () =>
      (await client.GetAsync("/api/deployment/nodes")).StatusCode == HttpStatusCode.OK,
      "the protected request to recover");
    var recovered = await client.GetAsync("/api/deployment/nodes");
    Assert.Equal(HttpStatusCode.OK, recovered.StatusCode);
    using (var nodesJson = JsonDocument.Parse(await recovered.Content.ReadAsStringAsync()))
    {
      var rows = nodesJson.RootElement.EnumerateArray()
        .ToDictionary(r => r.GetProperty("serverId").GetString()!, StringComparer.Ordinal);
      Assert.Equal(2, rows.Count);
      Assert.True(rows[ActiveServerId].GetProperty("active").GetBoolean());
      // A state store that cannot answer leaves the node status unknown, never offline.
      Assert.Equal(UnknownStatus, rows[ActiveServerId].GetProperty("status").GetString());
      Assert.False(rows[InactiveServerId].GetProperty("active").GetBoolean());
      Assert.Equal(UnknownStatus, rows[InactiveServerId].GetProperty("status").GetString());
    }
  }

  [Fact]
  public async Task Node_list_exposes_configuration_lag_and_execution_errors_separately()
  {
    using var factory = new ApiFactory();
    factory.Cfg.Nodes.Add(new DeploymentNode
    {
      ServerId = ActiveServerId,
      Name = ActiveServerId,
      Active = true,
      EnrolledAt = Timestamp.FromDateTime(EnrolledAtUtc),
      ConfigStatus = "applied",
      ConfigDetail = "last artifact was rejected",
      ConfigAuthorityGeneration = 7,
      ConfigAppliedGeneration = 6,
      ConfigConsumers =
      {
        new NodeConfigConsumerStatus
        {
          ConsumerId = "vms",
          Generation = 6,
          Error = "camera 'camera-1' is unavailable",
          UpdatedAt = Timestamp.FromDateTime(EnrolledAtUtc),
        },
        new NodeConfigConsumerStatus
        {
          ConsumerId = "vmsfs",
          Generation = 7,
          UpdatedAt = Timestamp.FromDateTime(EnrolledAtUtc),
        },
      },
    });
    factory.Cfg.Script(_ => Task.FromResult(ActiveServerResponse()));
    using var client = factory.CreateClient();
    await WaitUntilAsync(async () =>
      (await client.GetAsync("/api/deployment/nodes")).StatusCode == HttpStatusCode.OK,
      "the protected nodes request to recover");

    var response = await client.GetAsync("/api/deployment/nodes");
    using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
    var node = Assert.Single(json.RootElement.EnumerateArray());
    Assert.Equal(UnknownStatus, node.GetProperty("status").GetString());
    Assert.Equal("applied", node.GetProperty("configStatus").GetString());
    Assert.Equal("last artifact was rejected", node.GetProperty("configDetail").GetString());
    Assert.Equal(7UL, node.GetProperty("configAuthorityGeneration").GetUInt64());
    Assert.Equal(6UL, node.GetProperty("configAppliedGeneration").GetUInt64());
    var consumers = node.GetProperty("configConsumers").EnumerateArray().ToList();
    var vms = consumers.Single(c => c.GetProperty("consumerId").GetString() == "vms");
    Assert.Equal(6UL, vms.GetProperty("generation").GetUInt64());
    Assert.Equal(
      "camera 'camera-1' is unavailable", vms.GetProperty("error").GetString());
    Assert.NotNull(vms.GetProperty("updatedAt").GetString());
  }

  [Fact]
  public async Task A_hung_refresh_after_success_is_not_ready_again_and_then_recovers()
  {
    using var factory = new ApiFactory();
    factory.Cfg.Script(_ => Task.FromResult(ActiveServerResponse()));
    using var client = factory.CreateClient();

    await WaitUntilAsync(async () =>
      (await client.GetAsync("/api/deployment/nodes")).StatusCode == HttpStatusCode.OK,
      "the first successful load");

    // Hang only the registry's short-budget call; the controller's own 10 s call still answers.
    factory.Cfg.Script(async options =>
    {
      if (options.Deadline - DateTime.UtcNow < TimeSpan.FromSeconds(5))
        await Task.Delay(Timeout.Infinite, options.CancellationToken);
      return ActiveServerResponse();
    });
    await WaitUntilAsync(async () =>
      (await client.GetAsync("/api/deployment/nodes")).StatusCode == HttpStatusCode.ServiceUnavailable,
      "the hung refresh to mark the registry not ready");
    Assert.Contains("did not answer", factory.Registry.LastInitError);

    factory.Cfg.Script(_ => Task.FromResult(ActiveServerResponse()));
    await WaitUntilAsync(async () =>
      (await client.GetAsync("/api/deployment/nodes")).StatusCode == HttpStatusCode.OK,
      "the registry to recover after the hung refresh");
    Assert.True(factory.Registry.IsReady);

    var health = await client.GetAsync("/api/health");
    Assert.Equal(HttpStatusCode.OK, health.StatusCode);
  }
}
