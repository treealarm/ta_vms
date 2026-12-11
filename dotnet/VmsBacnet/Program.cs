using VmsBacnet;
using VmsLog;

// The adapter reads its own environment, as the other services do; the SDK never does. The panel
// configuration comes from VmsCfg, so there is no file to load and no startup list of panels.
var intervalSeconds = RequireInt("BACNET_POLL_INTERVAL_SECONDS");
if (intervalSeconds <= 0)
  throw new InvalidOperationException("BACNET_POLL_INTERVAL_SECONDS must be positive");

var app = BacnetHost.Build(
  Require("APP_ID"),
  RequireInt("BACNET_SRV_PORT"),
  Require("DAPR_CFG_APP_ID"),
  TimeSpan.FromSeconds(intervalSeconds),
  pubSubName: Require("PUBSUB_NAME"),
  // Optional: a host with several interfaces must name the one BACnet/IP binds to. A container
  // with one interface leaves it unset and the stack picks it; when the choice is ambiguous the
  // stack throws at startup rather than guessing.
  bacnetLocalIp: Environment.GetEnvironmentVariable("BACNET_LOCAL_IP"),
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
