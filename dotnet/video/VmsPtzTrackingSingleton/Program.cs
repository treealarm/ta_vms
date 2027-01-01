using Dapr.Client;
using Dapr.Messaging.PublishSubscribe.Extensions;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Vms.Analytics;
using Vms.Cfg;
using VmsLog;
using VmsPtzTrackingSingleton;
using VmsPtzTrackingSingleton.Grpc;

// Keeps a PTZ camera pointed at an object the analytics found.
//
// Its own service because it must run exactly once for the whole deployment: a second copy would
// have two control loops sending one motor opposing commands. See CLAUDE.md for the Singleton
// naming rule, and the feature plan for why the loop is a plain task per camera rather than a Dapr
// actor — briefly, the detection stream needs a single consumer either way, so actors would be
// added to the singleton rather than replacing it.
var builder = WebApplication.CreateBuilder(args);
builder.AddVmsLogging();
builder.AddVmsDebugState();

var grpcPort = RequirePort("PTZ_TRACKING_VMS_PORT");

builder.Services.AddGrpc();
builder.Services.AddDaprPubSubClient();
builder.Services.AddSingleton(VmsLog.AnalyticsAvailability.FromEnvironment());

var cfgAppId = Require("DAPR_CFG_APP_ID");
builder.Services.AddSingleton(_ =>
  new CfgService.CfgServiceClient(DaprInvocation.CreateInvoker(cfgAppId)));
builder.Services.AddSingleton<IServiceInvokerFactory>(_ => DaprServiceInvokerFactory.FromEnvironment());

// Spaces, placements, landmarks and their calibrations: the map owns them now.
var mapAppId = Require("DAPR_MAP_APP_ID");
builder.Services.AddSingleton(_ =>
  new Vms.Map.MapService.MapServiceClient(DaprInvocation.CreateInvoker(mapAppId)));

// VmsAnalytics runs per node; the live detection stream fans out across the instances listed in
// VmsCfg's node registry (analytics_id), refreshed in the background.
builder.Services.AddSingleton<AnalyticsInstanceRegistry>();
builder.Services.AddSingleton<IAnalyticsInstances>(sp => sp.GetRequiredService<AnalyticsInstanceRegistry>());

builder.Services.AddSingleton<CameraPtzRouter>();
builder.Services.AddSingleton<PtzCalibrationCache>();
builder.Services.AddSingleton<SlaveBindingCache>();
builder.Services.AddSingleton<VmsPtzTrackingSingleton.Geo.CameraSpatialSource>();
builder.Services.AddSingleton<VmsPtzTrackingSingleton.Geo.SpatialModelCache>();
builder.Services.AddSingleton<ISpatialModelSource>(sp =>
  sp.GetRequiredService<VmsPtzTrackingSingleton.Geo.SpatialModelCache>());
builder.Services.AddSingleton<TrackSettingsCache>();
builder.Services.AddSingleton<ITrackSettingsSource>(sp => sp.GetRequiredService<TrackSettingsCache>());
builder.Services.AddSingleton<TrackingPolicyCache>();
builder.Services.AddSingleton<IPtzCommandSender, PtzCommandSender>();
builder.Services.AddSingleton<DetectionStreamClient>();
builder.Services.AddSingleton<IDetectionStream>(sp => sp.GetRequiredService<DetectionStreamClient>());
builder.Services.AddSingleton<ITrackPointSink, MapTrackPointSink>();
builder.Services.AddSingleton<TrackingSessionManager>();
// Registered as itself as well as a hosted service: the config subscriber holds a reference to
// nudge it, and AddHostedService<T> alone would hand that reference a second, separate instance.
builder.Services.AddSingleton<TrackingReconciler>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<TrackingReconciler>());
builder.Services.AddHostedService<DetectionTrackRecorder>();
builder.Services.AddHostedService<CameraConfigSubscriber>();
builder.Services.AddHostedService<TrackingStatePublisher>();

builder.WebHost.ConfigureKestrel(options =>
{
  options.ListenLocalhost(grpcPort, lo => lo.Protocols = HttpProtocols.Http2);
});

var app = builder.Build();
app.UseVmsDaprAppToken();
app.MapGrpcService<PtzTrackingServiceImpl>();
app.Run();

static string Require(string name) =>
  Environment.GetEnvironmentVariable(name)
    ?? throw new InvalidOperationException($"Required environment variable '{name}' is not set");

static int RequirePort(string name) =>
  int.TryParse(Environment.GetEnvironmentVariable(name), out var p)
    ? p
    : throw new InvalidOperationException($"Required environment variable '{name}' must be a valid integer");
