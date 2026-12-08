using Dapr.Client;
using VmsBacnet;
using VmsBacnet.Bacnet;
using VmsLog;

var builder = WebApplication.CreateBuilder(args);
builder.AddVmsLogging();

// Required configuration, never a silent default: a missing panel file or interval is a
// misconfiguration that must stop the service at startup.
_ = Require("APP_ID");
var pubSubName = Require("PUBSUB_NAME");
var port = RequireInt("BACNET_SRV_PORT");
var intervalSeconds = RequireInt("BACNET_POLL_INTERVAL_SECONDS");
if (intervalSeconds <= 0)
  throw new InvalidOperationException("BACNET_POLL_INTERVAL_SECONDS must be positive");

var panels = PanelConfig.Load(Require("BACNET_PANELS_FILE"));

builder.Services.AddSingleton(panels);
builder.Services.AddSingleton(_ => new DaprClientBuilder().Build());
// Optional: a host with several interfaces must name the one BACnet/IP binds to. A container
// with one interface leaves it unset and the stack picks it; when the choice is ambiguous the
// stack throws at startup rather than guessing.
var bacnetLocalIp = Environment.GetEnvironmentVariable("BACNET_LOCAL_IP");
builder.Services.AddSingleton<IBacnetPanelClient>(sp => new BacnetPanelClient(
  bacnetLocalIp,
  sp.GetRequiredService<ILogger<BacnetPanelClient>>()));
builder.Services.AddSingleton(sp => new BacnetSnapshotPublisher(
  sp.GetRequiredService<DaprClient>(),
  pubSubName,
  sp.GetRequiredService<ILogger<BacnetSnapshotPublisher>>()));
builder.Services.AddSingleton<IDeviceSnapshotSink>(
  sp => sp.GetRequiredService<BacnetSnapshotPublisher>());
builder.Services.AddHostedService(
  sp => sp.GetRequiredService<BacnetSnapshotPublisher>());
builder.Services.AddHostedService(sp => new PanelPoller(
  panels,
  sp.GetRequiredService<IBacnetPanelClient>(),
  sp.GetRequiredService<IDeviceSnapshotSink>(),
  TimeSpan.FromSeconds(intervalSeconds),
  sp.GetRequiredService<ILogger<PanelPoller>>()));

builder.WebHost.ConfigureKestrel(options => options.ListenLocalhost(port));

var app = builder.Build();
app.MapGet("/healthz", () => Results.Ok(new { status = "ok" }));
app.Run();

static string Require(string name) =>
  Environment.GetEnvironmentVariable(name)
  ?? throw new InvalidOperationException($"Required environment variable '{name}' is not set");

static int RequireInt(string name) =>
  int.TryParse(Environment.GetEnvironmentVariable(name), out var value)
    ? value
    : throw new InvalidOperationException(
      $"Required environment variable '{name}' must be a valid integer");
