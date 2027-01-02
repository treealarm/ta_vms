using Dapr.Client;
using Dapr.Messaging.PublishSubscribe.Extensions;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using OnvifLib;
using Vms.Cfg;
using VmsLog;
using VmsOnvif;
using VmsIntegration.Contracts;
using web_srv.Types.Actors;

var builder = WebApplication.CreateBuilder(args);
builder.AddVmsLogging();

builder.Services.AddGrpc();
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton(_ => new DaprClientBuilder().Build());
builder.Services.AddDaprPubSubClient();

// This instance serves exactly one node: ONVIF reaches a camera over the same local subnet RTSP
// does, so it can only work with the cameras assigned to the media server it sits next to.
var ownServerId = Require("OWN_SERVER_ID");
// Rejected at startup rather than on the first PTZ command: the value becomes part of the Dapr
// actor type name, and validating it lazily would let the service come up looking healthy and then
// fail every camera call.
var cameraActorType = CameraActorType.For(ownServerId);
// The device I/O topics travel on the same bus the ordinary config events do.
var pubSubName = Require("PUBSUB_NAME");

builder.Services.AddSingleton<CameraConnCache>();
builder.Services.AddSingleton<ICameraConnectionSource>(sp => sp.GetRequiredService<CameraConnCache>());
// OnvifLib logs under a category of its own, which VmsLog keeps at Information: its Debug is the
// whole SOAP envelope of every request.
builder.Services.AddSingleton<IOnvifLogger>(sp => new OnvifLoggerAdapter(
  sp.GetRequiredService<ILoggerFactory>().CreateLogger(VmsLogExtensions.OnvifLibCategory)));
builder.Services.AddSingleton(sp => new OnvifServiceImpl(
  sp.GetRequiredService<CameraConnCache>(),
  sp.GetRequiredService<OnvifEventSubscriptionService>(),
  sp.GetRequiredService<ObservedTopicsStore>(),
  sp.GetRequiredService<OnvifSettingsService>(),
  sp.GetRequiredService<MetadataStateCache>(),
  sp.GetRequiredService<VmsOnvif.Onvif.OnvifMetadataIngestor>(),
  sp.GetRequiredService<IDeviceIoPresence>(),
  sp.GetRequiredService<CameraReachabilityProbe>(),
  cameraActorType,
  sp.GetRequiredService<IOnvifLogger>(),
  sp.GetRequiredService<ILogger<OnvifServiceImpl>>()));
builder.Services.AddSingleton(sp => new PtzServiceImpl(
  sp.GetRequiredService<CameraConnCache>(),
  sp.GetRequiredService<OnvifSettingsService>(),
  cameraActorType));
builder.Services.AddSingleton<DeviceIoServiceImpl>();

var cfgAppId = Require("DAPR_CFG_APP_ID");
var appId = Require("APP_ID");
builder.Services.AddVmsIntegrationRegistration(options =>
{
  options.IntegrationId = VmsOnvifHost.IntegrationId;
  options.AppId = appId;
  options.CfgAppId = cfgAppId;
  options.Version = VmsOnvifHost.Version;
  options.ManifestPath = Path.Combine(AppContext.BaseDirectory, "manifest.yml");
});
builder.Services.AddSingleton<CameraIntegrationService>();

builder.Services.AddSingleton(sp =>
  new ServerPairRegistry(sp.GetRequiredService<CfgService.CfgServiceClient>(), ownServerId));

builder.Services.AddSingleton<MetadataStateCache>();

// Scene Description forwarding goes to the VmsAnalytics of this node (analytics_id in the node
// registry, resolved by ServerPairRegistry). Optional on purpose: a node naming no analytics has
// nothing to forward to, and that must not stop VmsOnvif from serving PTZ, events and settings.
builder.Services.AddSingleton(sp => new VmsOnvif.Onvif.OnvifMetadataIngestor(
  sp.GetRequiredService<ServerPairRegistry>(),
  sp.GetRequiredService<OnvifMetadataGateCache>(),
  sp.GetRequiredService<ILogger<VmsOnvif.Onvif.OnvifMetadataIngestor>>()));
// Same gate, same target: cameras that cannot draw boxes still have events worth showing.
builder.Services.AddSingleton(sp => new VmsOnvif.Onvif.OnvifLiveEventForwarder(
  sp.GetRequiredService<ServerPairRegistry>(),
  sp.GetRequiredService<ILogger<VmsOnvif.Onvif.OnvifLiveEventForwarder>>()));
// Also hosted: it now batches on its own loop instead of firing an RPC per event.
builder.Services.AddHostedService(sp =>
  sp.GetRequiredService<VmsOnvif.Onvif.OnvifLiveEventForwarder>());
builder.Services.AddSingleton<OnvifSettingsService>();
builder.Services.AddSingleton<IDeviceIoReader>(sp => sp.GetRequiredService<OnvifSettingsService>());
builder.Services.AddSingleton<IRelayCommander>(sp => sp.GetRequiredService<OnvifSettingsService>());
builder.Services.AddSingleton<IReachabilityReader>(sp => sp.GetRequiredService<OnvifSettingsService>());
builder.Services.AddSingleton<INetworkProbe, TcpNetworkProbe>();
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<CameraReachabilityProbe>();
builder.Services.AddSingleton<IDeviceIoWatcherFactory, OnvifDeviceIoWatcherFactory>();
// One epoch and per-part sequence per process, owned by the state service before a transition is
// recorded or published (plan 47e §3.1).
builder.Services.AddSingleton<DeviceEventSequencer>();
builder.Services.AddSingleton(sp => new DeviceIoStateService(
  sp.GetRequiredService<ICameraConnectionSource>(),
  sp.GetRequiredService<IDeviceIoWatcherFactory>(),
  sp.GetRequiredService<IRelayCommander>(),
  sp.GetRequiredService<TimeProvider>(),
  sp.GetRequiredService<ILogger<DeviceIoStateService>>(),
  sp.GetRequiredService<DeviceEventSequencer>(),
  sp.GetRequiredService<IDeviceTransitionRecorder>()));
builder.Services.AddSingleton<IDeviceIoPresence>(sp => sp.GetRequiredService<DeviceIoStateService>());
// Reads the camera's I/O list on a miss and serves it from the presence afterwards; the sweep and
// this class are the only two things that put a manifest in the cache.
builder.Services.AddSingleton<DeviceIoCatalog>();
// The identity the map's gate checks: discovery reads it with the camera list, the publisher
// stamps every message with it.
builder.Services.AddSingleton<DeviceIdentityCache>();
// The publisher owns the epoch and the per-part sequence; discovery only builds the content of a
// snapshot, so the process that produced every message is one and the same.
builder.Services.AddSingleton(sp => new DeviceEventPublisher(
  sp.GetRequiredService<DeviceIoStateService>(),
  sp.GetRequiredService<DaprClient>(),
  pubSubName,
  sp.GetRequiredService<DeviceIdentityCache>(),
  sp.GetRequiredService<ILogger<DeviceEventPublisher>>()));
builder.Services.AddSingleton<IDeviceSnapshotPublisher>(sp => sp.GetRequiredService<DeviceEventPublisher>());
builder.Services.AddHostedService(sp => sp.GetRequiredService<DeviceEventPublisher>());
// A relay command is a wish until the camera's own report confirms it.
builder.Services.AddHostedService(sp => new RelayRetryService(
  sp.GetRequiredService<DeviceIoStateService>()));
// Opens the pull point for a camera without an operator watching: a sensor alarm must work while
// the tab is closed. The interval is a setting because a minute-long sweep over a large node is
// thousands of requests a second.
builder.Services.AddHostedService(sp => new DeviceIoDiscoveryService(
  sp.GetRequiredService<CfgService.CfgServiceClient>(),
  sp.GetRequiredService<IDeviceIoReader>(),
  sp.GetRequiredService<IDeviceIoPresence>(),
  sp.GetRequiredService<IDeviceSnapshotPublisher>(),
  ownServerId,
  DeviceIoDiscoveryService.ConfiguredInterval(),
  sp.GetRequiredService<ILogger<DeviceIoDiscoveryService>>(),
  sp.GetRequiredService<DeviceIdentityCache>()));
builder.Services.AddSingleton<AlarmEpisodeTracker>();
builder.Services.AddSingleton<OnvifFilterCache>();
// Plan 47e §2.3: on a Node every accepted ONVIF retention operation is persisted in the Node's
// ingress journal before RetainEvent is sent. The legacy single-contour run keeps the direct path.
var nodeRole = string.Equals(
  Environment.GetEnvironmentVariable("TAVMS_ROLE"), "node", StringComparison.OrdinalIgnoreCase);
if (nodeRole)
{
  var singletonAppId = Environment.GetEnvironmentVariable("DAPR_SINGLETON_APP_ID");
  if (string.IsNullOrWhiteSpace(singletonAppId))
    throw new InvalidOperationException(
      "Required environment variable 'DAPR_SINGLETON_APP_ID' is not set: a Node's ONVIF adapter " +
      "records accepted operations in its local VmsSingleton reactions journal");
  builder.Services.AddSingleton<IOnvifOperationJournal>(sp =>
    new DaprOnvifOperationJournal(
      new Vms.Reactions.ReactionsService.ReactionsServiceClient(
        DaprInvocation.CreateInvoker(singletonAppId!.Trim())),
      sp.GetRequiredService<ILogger<DaprOnvifOperationJournal>>()));
  builder.Services.AddSingleton<IDeviceTransitionRecorder>(sp =>
    new DaprDeviceTransitionRecorder(
      new Vms.Reactions.ReactionsService.ReactionsServiceClient(
        DaprInvocation.CreateInvoker(singletonAppId!.Trim())),
      sp.GetRequiredService<ILogger<DaprDeviceTransitionRecorder>>()));
}
else
{
  builder.Services.AddSingleton<IOnvifOperationJournal, NullOnvifOperationJournal>();
  builder.Services.AddSingleton<IDeviceTransitionRecorder, NullDeviceTransitionRecorder>();
}
builder.Services.AddSingleton<CameraArmedCache>();
builder.Services.AddSingleton<OnvifMetadataGateCache>();
builder.Services.AddSingleton<ObservedTopicsStore>();
builder.Services.AddSingleton(sp =>
{
  var cfg = sp.GetRequiredService<CfgService.CfgServiceClient>();
  return new NodeConfigConsumerTracker(
    appId,
    async ct => (await cfg.GetNodeConfigGenerationAsync(
      new NodeConfigGenerationRequest { ServerId = ownServerId }, cancellationToken: ct)).Generation,
    async (generation, error, ct) =>
    {
      var response = await cfg.ReportNodeConfigConsumerAsync(
        new ReportNodeConfigConsumerRequest
        {
          ServerId = ownServerId,
          ConsumerId = appId,
          Generation = generation,
          Error = error,
        }, cancellationToken: ct);
      if (!response.Success)
        throw new InvalidOperationException(response.Message);
    },
    sp.GetRequiredService<ILogger<NodeConfigConsumerTracker>>(),
    enabled: NodeConfigConsumerTracker.IsNodeProcess());
});
builder.Services.AddSingleton(sp =>
{
  var cfg = sp.GetRequiredService<CfgService.CfgServiceClient>();
  return new NodeCameraAssignmentStopReporter(
    appId,
    async ct => (await cfg.ListCameraAssignmentStopsAsync(
        new Google.Protobuf.WellKnownTypes.Empty(), cancellationToken: ct))
      .Stops.Select(s => new NodeAssignmentStop(
        s.MoveId, s.CameraId, s.AssignmentRevision, s.ServerId, s.Complete,
        s.RequiredExecutors.ToList(),
        s.Executors.Select(e => new NodeAssignmentExecutorStop(
          e.ExecutorId, e.Error,
          e.UpdatedAt?.ToDateTime() ?? DateTime.MinValue)).ToList())).ToList(),
    async (stop, ct) =>
    {
      var response = await cfg.ReportCameraAssignmentStopAsync(
        new ReportCameraAssignmentStopRequest
        {
          ServerId = stop.ServerId,
          MoveId = stop.MoveId,
          CameraId = stop.CameraId,
          AssignmentRevision = stop.AssignmentRevision,
          ExecutorId = appId,
          Error = string.Empty,
        }, cancellationToken: ct);
      if (!response.Success)
        throw new InvalidOperationException(response.Message);
    },
    sp.GetRequiredService<ILogger<NodeCameraAssignmentStopReporter>>());
});
builder.Services.AddSingleton(sp =>
{
  var cfg = sp.GetRequiredService<CfgService.CfgServiceClient>();
  return new NodeDevicePurgeStopReporter(
    appId,
    async ct => (await cfg.ListDevicePurgeBarriersAsync(
        new Google.Protobuf.WellKnownTypes.Empty(), cancellationToken: ct))
      .Barriers.Select(b => new NodeDevicePurgeBarrier(
        b.DeviceId, b.Kind, b.ServerId, b.DeviceGeneration, b.AssignmentRevision,
        b.RequiredExecutors.ToList(),
        b.Executors.Select(e => new NodeDevicePurgeExecutorStop(
          e.ExecutorId, e.Error,
          e.UpdatedAt?.ToDateTime() ?? DateTime.MinValue)).ToList())).ToList(),
    async (barrier, ct) =>
    {
      var response = await cfg.ReportDevicePurgeStopAsync(
        new ReportDevicePurgeStopRequest
        {
          ServerId = barrier.ServerId,
          DeviceId = barrier.DeviceId,
          ExecutorId = appId,
          Error = string.Empty,
        }, cancellationToken: ct);
      if (!response.Success)
        throw new InvalidOperationException(response.Message);
    },
    sp.GetRequiredService<ILogger<NodeDevicePurgeStopReporter>>());
});
builder.Services.AddSingleton(sp => new OnvifEventSubscriptionService(
  sp.GetRequiredService<CfgService.CfgServiceClient>(),
  sp.GetRequiredService<ServerPairRegistry>(),
  sp.GetRequiredService<OnvifFilterCache>(),
  sp.GetRequiredService<CameraArmedCache>(),
  sp.GetRequiredService<ObservedTopicsStore>(),
  sp.GetRequiredService<VmsOnvif.Onvif.OnvifLiveEventForwarder>(),
  sp.GetRequiredService<AlarmEpisodeTracker>(),
  ownServerId,
  sp.GetRequiredService<NodeConfigConsumerTracker>(),
  sp.GetRequiredService<IOnvifLogger>(),
  sp.GetRequiredService<ILogger<OnvifEventSubscriptionService>>(),
  sp.GetRequiredService<NodeCameraAssignmentStopReporter>(),
  sp.GetRequiredService<NodeDevicePurgeStopReporter>(),
  sp.GetRequiredService<IOnvifOperationJournal>()));
builder.Services.AddHostedService(sp => sp.GetRequiredService<OnvifEventSubscriptionService>());
builder.Services.AddHostedService(sp => new CameraConfigSubscriber(
  sp.GetRequiredService<Dapr.Messaging.PublishSubscribe.DaprPublishSubscribeClient>(),
  sp.GetRequiredService<OnvifFilterCache>(),
  sp.GetRequiredService<CameraArmedCache>(),
  sp.GetRequiredService<CameraConnCache>(),
  sp.GetRequiredService<OnvifMetadataGateCache>(),
  sp.GetRequiredService<OnvifEventSubscriptionService>(),
  sp.GetRequiredService<DeviceIoStateService>(),
  ownServerId,
  sp.GetRequiredService<ILogger<CameraConfigSubscriber>>(),
  sp.GetRequiredService<DaprClient>(),
  Environment.GetEnvironmentVariable("DAPR_STATE_STORE_NAME")));

var grpcPort = RequirePort("ONVIF_SRV_PORT");

static string Require(string name) =>
  Environment.GetEnvironmentVariable(name)
    ?? throw new InvalidOperationException($"Required environment variable '{name}' is not set");

static int RequirePort(string name) =>
  int.TryParse(Environment.GetEnvironmentVariable(name), out var p)
    ? p
    : throw new InvalidOperationException($"Required environment variable '{name}' must be a valid integer");

builder.WebHost.ConfigureKestrel(options =>
{
  options.ListenLocalhost(grpcPort, listenOptions =>
  {
    listenOptions.Protocols = HttpProtocols.Http2;
  });
});

var app = builder.Build();
app.UseVmsDaprAppToken();

var registry = app.Services.GetRequiredService<ServerPairRegistry>();
await RetryAsync(() => registry.InitAsync());

app.MapGrpcService<OnvifServiceImpl>();
app.MapGrpcService<PtzServiceImpl>();
app.MapGrpcService<DeviceIoServiceImpl>();
app.MapGrpcService<CameraIntegrationService>();
app.Run();

static async Task RetryAsync(Func<Task> action)
{
  while (true)
  {
    try { await action(); return; }
    catch (Exception ex)
    {
      Console.Error.WriteLine($"Startup init failed, retrying in 5s: {ex.Message}");
      await Task.Delay(5_000);
    }
  }
}
