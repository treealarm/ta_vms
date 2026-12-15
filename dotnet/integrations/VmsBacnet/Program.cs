using VmsBacnet;
using VmsIntegration.Contracts;
using VmsLog;

// The adapter reads its own environment, as the other services do; the SDK never does. The panel
// configuration comes from VmsCfg, so there is no file to load and no startup list of panels.
//
// The instance's own settings come from its definition in VmsCfg, read before the host is built:
// the poll interval and the bind address cannot change after the first poll. A process started
// outside the deployment's definitions has no definition, and then its environment is the explicit
// configuration — no value is invented here.
var appId = Require("APP_ID");
var cfgAppId = Require("DAPR_CFG_APP_ID");
var instanceConfig = await IntegrationInstanceConfigLoader.ForDapr(cfgAppId).LoadAsync(appId);

var intervalSeconds = instanceConfig.Found
  ? instanceConfig.GetInteger("poll_interval_seconds")
  : RequireInt("BACNET_POLL_INTERVAL_SECONDS");
if (intervalSeconds <= 0)
  throw new InvalidOperationException("The BACnet poll interval must be positive");

var app = BacnetHost.Build(
  appId,
  RequireInt("BACNET_SRV_PORT"),
  cfgAppId,
  TimeSpan.FromSeconds(intervalSeconds),
  pubSubName: Require("PUBSUB_NAME"),
  // Optional: a host with several interfaces must name the one BACnet/IP binds to. A container
  // with one interface leaves it unset and the stack picks it; when the choice is ambiguous the
  // stack throws at startup rather than guessing.
  bacnetLocalIp: instanceConfig.Found
    ? instanceConfig.GetString("local_ip")
    : Environment.GetEnvironmentVariable("BACNET_LOCAL_IP"),
  instanceConfig: instanceConfig,
  configureBuilder: builder => builder.AddVmsLogging());

app.Run();

static string Require(string name) =>
  Environment.GetEnvironmentVariable(name)
  ?? throw new InvalidOperationException($"Required environment variable '{name}' is not set");

static int RequireInt(string name) =>
  int.TryParse(Environment.GetEnvironmentVariable(name), out var value)
    ? value
    : throw new InvalidOperationException(
      $"Required environment variable '{name}' must be a valid integer");
