using Dapr.Client;
using Dapr.Messaging.PublishSubscribe.Extensions;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Vms.Cfg;
using VmsDb;
using VmsLog;
using VmsMap.Adapter;
using VmsMap.Clients;
using VmsMap.Db;
using VmsMap.Demo;
using VmsMap.Domain;
using VmsMap.Domain.Control;
using VmsMap.Grpc;
using VmsMap.Journal;
using VmsMap.Outbox;
using VmsMap.PubSub;
using VmsMap.Watch;

var builder = WebApplication.CreateBuilder(args);
builder.AddVmsLogging();

var grpcPort = RequirePort("MAP_VMS_PORT");
var cfgAppId = Require("DAPR_CFG_APP_ID");
var pubSubName = Require("PUBSUB_NAME");
var stateStoreName = Require("DAPR_STATE_STORE_NAME");

builder.Services.AddGrpc(options => options.Interceptors.Add<VmsMap.Clients.MaintenanceInterceptor>());
builder.Services.AddDaprClient();
builder.Services.AddDaprPubSubClient();

// The camera core. A placement is checked against a real camera and the camera's node is named
// after it: cameras live in VmsCfg's database, so this is the check that replaced the foreign key.
builder.Services.AddSingleton(_ =>
  new CfgService.CfgServiceClient(DaprInvocation.CreateInvoker(cfgAppId)));
builder.Services.AddSingleton<IServiceInvokerFactory>(_ => DaprServiceInvokerFactory.FromEnvironment());
// The generic device catalog is the one view of the registry; the camera catalog is an adapter
// over it that adds the streams, the ONVIF endpoint and the geo flag.
builder.Services.AddSingleton<IDeviceCatalog>(sp => new VmsCfgDeviceCatalog(
  sp.GetRequiredService<CfgService.CfgServiceClient>(),
  sp.GetRequiredService<DaprClient>(),
  stateStoreName));
builder.Services.AddSingleton<ICameraCatalog, VmsCfgCameraCatalog>();
builder.Services.AddSingleton<ICameraStateSource, VmsCfgCameraStateSource>();
builder.Services.AddSingleton<IMediaServerRegistry, VmsCfgMediaServerRegistry>();
builder.Services.AddSingleton<IMapBarrierStateSource>(sp => new DaprMapBarrierStateSource(
  sp.GetRequiredService<DaprClient>(), stateStoreName));
builder.Services.AddSingleton<IMapBarrierParticipantStore, PostgresMapBarrierParticipantStore>();
builder.Services.AddSingleton<MapMaintenanceGate>();
builder.Services.AddSingleton<MapMaintenanceWriteState>();
builder.Services.AddSingleton<MapMaintenanceSaveInterceptor>();
builder.Services.AddSingleton<MapMaintenanceCommandInterceptor>();
builder.Services.AddHostedService<MapMaintenanceBarrierService>();
builder.Services.AddSingleton<IRetentionEventSource, VmsFsRetentionEventSource>();
builder.Services.AddSingleton<ICameraVideoStateSource, VmsFsCameraVideoStateSource>();
builder.Services.AddSingleton<ICameraReachabilityProbe, VmsOnvifReachabilityProbe>();
builder.Services.AddSingleton<CameraPresenceQueue>();
builder.Services.AddSingleton<IMapConfigNotifier>(sp => new DaprMapConfigNotifier(
  sp.GetRequiredService<DaprClient>(),
  sp.GetRequiredService<ILogger<DaprMapConfigNotifier>>(),
  pubSubName));
builder.Services.AddSingleton<IRightsVersionNotifier>(sp => new DaprRightsVersionNotifier(
  sp.GetRequiredService<DaprClient>(),
  sp.GetRequiredService<ILogger<DaprRightsVersionNotifier>>(),
  stateStoreName));

var postgresConnStr = BuildPostgresConnectionString();

var mapContentRoot = builder.Environment.ContentRootPath;

builder.Services.AddSingleton(_ =>
{
  // One data source for the process, not one per request as Square built it.
  var dataSourceBuilder = new NpgsqlDataSourceBuilder(postgresConnStr);
  // db_values.value and the event payloads are jsonb read into JsonDocument.
  dataSourceBuilder.EnableDynamicJson();
  dataSourceBuilder.UseNetTopologySuite();
  return dataSourceBuilder.Build();
});

builder.Services.AddDbContext<VmsMapDbContext>((sp, options) =>
  options.UseNpgsql(
    sp.GetRequiredService<NpgsqlDataSource>(),
    npgsqlOptions => npgsqlOptions.UseNetTopologySuite())
   .AddInterceptors(
     sp.GetRequiredService<MapMaintenanceSaveInterceptor>(),
     sp.GetRequiredService<MapMaintenanceCommandInterceptor>()));

// Repositories. They share the scoped context, so a transaction opened by the gRPC layer covers
// every SaveChanges its steps make.
builder.Services.AddScoped<IMapService, MapDb>();
builder.Services.AddScoped<IStateService, StateService>();
builder.Services.AddScoped<IEventsService, EventsService>();
builder.Services.AddScoped<IGeoService, GeoService>();
builder.Services.AddScoped<ITrackService, TrackService>();
builder.Services.AddScoped<DiagramService>();
builder.Services.AddScoped<IDiagramService>(sp => sp.GetRequiredService<DiagramService>());
builder.Services.AddScoped<IDiagramServiceInternal>(sp => sp.GetRequiredService<DiagramService>());
builder.Services.AddScoped<IDiagramTypeService, DiagramTypeService>();
builder.Services.AddScoped<ValuesService>();
builder.Services.AddScoped<IValuesService>(sp => sp.GetRequiredService<ValuesService>());
builder.Services.AddScoped<IValuesServiceInternal>(sp => sp.GetRequiredService<ValuesService>());
builder.Services.AddScoped<ILevelService, LevelService>();
builder.Services.AddScoped<RightService>();
builder.Services.AddScoped<IRightServiceInternal>(sp => sp.GetRequiredService<RightService>());
builder.Services.AddScoped<IRightsService, RightsService>();
builder.Services.AddSingleton<IAdapterCommandClient, DaprAdapterCommandClient>();
builder.Services.AddScoped<IDeviceCommandJournal, EventsDeviceCommandJournal>();
builder.Services.AddScoped<DeviceCommandService>();
builder.Services.AddScoped<VisualService>();
builder.Services.AddScoped<FileService>();

// Spaces, plans, placements, landmarks and observations on the one tree.
builder.Services.AddScoped<SpatialDb>();
// The follower runs on a scope of its own; SpatialDb stays scoped with the context it shares.
builder.Services.AddScoped<ICameraGeoWriter>(sp => sp.GetRequiredService<SpatialDb>());
// The follower asks the camera where it stands through this one ONVIF client cache.
builder.Services.AddSingleton<VmsOnvifCameraSource>();
builder.Services.AddSingleton<ICameraGeoSource>(sp => sp.GetRequiredService<VmsOnvifCameraSource>());

builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton(AnalyticsAvailability.FromEnvironment());

// The tree's shape is read once per process and reused by the journal's visibility pass.
// Rights rows are not cached; a cold load is serialized so publication order matches the
// order of the database snapshots the loads were read from.
builder.Services.AddSingleton(sp =>
  new TreeStructureCache(sp.GetRequiredService<TimeProvider>()));

// The demo world: install, reinstall and removal behind one registry. The flag and the gRPC calls
// that reach it are wired in M2.2's later steps; the seeder is the same for both.
builder.Services.AddScoped<DemoSeeder>();
// `DEMO_CONFIG` names a world to install at startup; empty means none.
builder.Services.AddHostedService<DemoInstallService>();

builder.Services.AddScoped<ITracksUpdateService, TracksUpdateService>();
builder.Services.AddScoped<IMapUpdateService, MapUpdateService>();
builder.Services.AddScoped<IStatesUpdateService, StatesUpdateService>();

// The adapter: camera nodes from the config events, one full reconcile at startup, retention
// events into ALARM and the journal, and the sweep that takes a finished alarm away.
builder.Services.AddScoped<DeviceNodeService>();
builder.Services.AddSingleton<CameraDeviceRemovalHandler>();
// The camera's public node surface stays for the demo, arming, analytics and retention; it is an
// adapter over the generic writer, not a second implementation.
builder.Services.AddScoped<CameraNodeService>();
builder.Services.AddScoped<IDeviceNodeService>(sp => sp.GetRequiredService<CameraNodeService>());
// A device's diagram, drawn from a template for its model: one transaction and one advisory lock
// per device, because a snapshot and a configuration change reconcile it independently. The
// reconciler is the step that keeps the type and the managed replicas in line; the service owns
// the scenario, its transaction and its locks.
builder.Services.AddScoped<DeviceDiagramReconciler>();
builder.Services.AddScoped<DeviceDiagramService>();
builder.Services.AddScoped<IDeviceDiagramService>(sp => sp.GetRequiredService<DeviceDiagramService>());
// Device settings are cached per camera, and the pub/sub signal reaches one replica only: the
// shared version key is the truth, the event only makes the cache notice sooner.
builder.Services.AddSingleton(sp => new DeviceSettingsCache(
  sp.GetRequiredService<CfgService.CfgServiceClient>(),
  sp.GetRequiredService<DaprClient>(),
  stateStoreName,
  sp.GetRequiredService<ILogger<DeviceSettingsCache>>()));
builder.Services.AddSingleton<IDeviceSettingsSource>(sp => sp.GetRequiredService<DeviceSettingsCache>());
// The definitions an alarm is raised under, cached by the same version key the subscriptions will
// use: event-subscriptions-changed reaches one replica, the shared key reaches them all.
builder.Services.AddSingleton(sp => new AlarmDefinitionsCache(
  sp.GetRequiredService<CfgService.CfgServiceClient>(),
  sp.GetRequiredService<DaprClient>(),
  stateStoreName,
  sp.GetRequiredService<ILogger<AlarmDefinitionsCache>>()));
builder.Services.AddSingleton<IAlarmDefinitionsSource>(sp => sp.GetRequiredService<AlarmDefinitionsCache>());
// The gate that decides whether an analytics detection becomes a journal row. A loaded list
// survives VmsCfg and the state store being unavailable; with none ever loaded it stays closed.
builder.Services.AddSingleton(sp => new AnalyticsSubscriptionGate(
  sp.GetRequiredService<CfgService.CfgServiceClient>(),
  sp.GetRequiredService<DaprClient>(),
  stateStoreName,
  sp.GetRequiredService<ILogger<AnalyticsSubscriptionGate>>()));

builder.Services.AddScoped<ObjectStateWriter>();
builder.Services.AddScoped<EventsWriter>();
builder.Services.AddScoped<DeviceEventTranslator>();
builder.Services.AddScoped<DeviceFeatureStore>();
builder.Services.AddScoped<DeviceStateDictionary>();
// The contact-to-alarm rule, shared by the event, the snapshot and a settings change.
builder.Services.AddScoped<SensorAlarmService>();
// The presence-to-fault rule: one `source='fault'` alarm per part the manifest no longer lists.
builder.Services.AddScoped<DeviceFaultService>();
// The panel's own fire vocabulary: zone state to FIRE_* and source='fire' rows, never ALARM.
builder.Services.AddScoped<FireAlarmService>();
builder.Services.AddScoped<FirePanelTranslator>();
builder.Services.AddScoped<DeviceEventWriter>();
builder.Services.AddScoped<DeviceSnapshotGate>();
// The translators are dispatched by kind; the camera one is the same behaviour behind the
// platform's interface, the generic one works from the manifest's descriptors alone.
builder.Services.AddScoped<CameraDeviceTranslator>();
builder.Services.AddScoped<GenericDeviceTranslator>();
builder.Services.AddScoped<DeviceEventReconciler>();
// The behaviour of a logical device object — its arming mode and its contact rule — kept in the
// map, because the map is the only consumer.
builder.Services.AddScoped<VmsMap.Domain.Arming.DeviceObjectSettingsStore>();
builder.Services.AddScoped<VmsMap.Domain.Arming.EffectiveArmingResolver>();
// The one write behind every guard switch: a device delegates to VmsCfg, a container keeps its
// row in `object_arming`.
builder.Services.AddScoped<VmsMap.Domain.Arming.NodeArmingService>();
// The side effects every device arming write owes, in one place so both facades produce them.
builder.Services.AddScoped<VmsMap.Domain.Arming.DeviceArmingDerivation>();
// The administrator's card for a logical device object: its arming mode and its contact rule.
builder.Services.AddScoped<VmsMap.Domain.Arming.IDeviceSettingsService,
  VmsMap.Domain.Arming.DeviceSettingsService>();
// The flag a zone implies, written back to VmsCfg for the cameras that inherit it: VmsOnvif and the
// routing gateway read that flag and cannot see the map.
builder.Services.AddScoped<VmsMap.Domain.Arming.CameraArmingReconciler>();
builder.Services.AddSingleton<ICfgArmingWriter, VmsCfgArmingWriter>();
// The operator's guarding list: a page of sensors with their effective arming, resolved in one
// pass rather than one camera at a time.
builder.Services.AddScoped<VmsMap.Domain.Control.ControlObjectQuery>();
// The area one object describes: parent-only descendants plus the device families of the
// cameras standing in it. Shared by the alarm list, the context states and "acknowledge the
// zone", so all three count the same set.
builder.Services.AddScoped<VmsMap.Domain.Context.ContextScopeQuery>();
// The operator's States tab: one keyset page, with the area and the caller's rights applied
// before the page is cut.
builder.Services.AddScoped<VmsMap.Domain.Context.ContextStateQuery>();
// What the caller may do with one node: geometry, arming and the two independent rights.
builder.Services.AddScoped<VmsMap.Domain.Context.NodeCapabilitiesQuery>();
builder.Services.AddScoped<CameraStateWriter>();
// The alarm entity: transitions, the ALARM state and the lifecycle events in one transaction.
builder.Services.AddScoped<AlarmStore>();
builder.Services.AddScoped<AlarmService>();
builder.Services.AddScoped<IAcceptedRetentionJournal, DbAcceptedRetentionJournal>();
builder.Services.AddScoped<CameraPresenceStore>();
builder.Services.AddScoped<CameraPresenceService>();
builder.Services.AddScoped<WatchSnapshotService>();
builder.Services.AddSingleton<MapWatchPoller>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<MapWatchPoller>());
// The one configuration pass, driven by device-config-changed, the shared version key and a
// periodic full walk. The camera's runtime arming keeps its own topic and subscriber.
builder.Services.AddSingleton<DeviceResyncService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<DeviceResyncService>());
builder.Services.AddHostedService<DeviceConfigSubscriber>();
builder.Services.AddHostedService<CameraStateSubscriber>();
builder.Services.AddHostedService<RetentionEventSubscriber>();
// The definitions the alarm store raises under; the subscription only shortens the cache's clock.
builder.Services.AddHostedService<EventSubscriptionsSubscriber>();
// Device events, snapshots and the settings that name the parts.
builder.Services.AddHostedService<DeviceEventSubscriber>();
// A zone's arming changed: the sensors already at their trigger must raise now, from the outbox
// row written in the same transaction as the property.
builder.Services.AddHostedService<ArmingChangedSubscriber>();
// Persisted detections become journal rows, but only while a subscription asks for them.
builder.Services.AddHostedService<AnalyticsEventSubscriber>();
// Event notification goes through a transactional outbox: the row is written with the event, so a
// crash before the publish cannot lose the reaction.
builder.Services.AddHostedService(sp => new OutboxPublisher(
  sp.GetRequiredService<IServiceScopeFactory>(),
  sp.GetRequiredService<DaprClient>(),
  pubSubName,
  sp.GetRequiredService<ILogger<OutboxPublisher>>()));
builder.Services.AddHostedService<AlarmSweepService>();
// Restores a node whose arming bypass deadline has passed.
builder.Services.AddHostedService<ArmingBypassSweep>();
// Presence: the video event and a device event queue a camera, the drain evaluates it, and the
// sweep is the safety net that converges without any message at all.
builder.Services.AddHostedService<CameraPresenceSubscriber>();
builder.Services.AddSingleton<CameraPresenceSweep>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<CameraPresenceSweep>());
builder.Services.AddSingleton<IDevicePresenceSource>(sp => sp.GetRequiredService<CameraPresenceSweep>());
// Manifest-driven devices have no probe: a stale last observation is their connection loss.
builder.Services.AddHostedService<GenericPresenceSweep>();
// Cameras flagged geo_from_device follow their own ONVIF position; the rest are never asked.
builder.Services.AddHostedService<CameraGeoFollower>();
// Observations older than the retention window leave the table once an hour, in batches.
builder.Services.AddHostedService<TrackRetentionService>();

// Plan 47e §2: the map-owned executable slice for a Node — the computed arming plan, built from
// the resolver's rules rather than a copy of the map tree.
builder.Services.AddScoped<NodeExecutableSliceStore>();
builder.Services.AddScoped<INodeExecutableSliceAssembler, VmsMapExecutableSliceAssembler>();
builder.Services.AddScoped<NodeExecutableSliceService>();

builder.Services.AddScoped<MapServiceImpl>();
// Plan 47g §1: the Site's receiving inbox for the outbound journal, served to SiteLink through
// the owner's local API.
builder.Services.AddSingleton<OutboundInboxStore>();
builder.Services.AddSingleton<OutboundProjectionSignal>();
builder.Services.AddSingleton<OutboundProjectionService>();
builder.Services.AddHostedService<OutboundProjectionWorker>();
builder.Services.AddSingleton<OutboundJournalIngressService>();

builder.WebHost.ConfigureKestrel(options =>
{
  options.ListenLocalhost(grpcPort, lo => lo.Protocols = HttpProtocols.Http2);
});

var app = builder.Build();

// A new replica checks the backup barrier before migrating and registers itself after; a barrier
// active at startup is waited out, and one that begins during the migration is recorded as a
// violation so VmsCfg aborts that attempt. State-store access for this check fails closed.
var maintenanceGate = app.Services.GetRequiredService<MapMaintenanceGate>();
await maintenanceGate.StartupAsync(CancellationToken.None);

// Migrations run on a data source of their own, disposed before the service's one is built.
// Npgsql loads the database's types when a data source first connects, and PostGIS does not exist
// until the migration creates it: a data source that connected first would keep a type catalog
// without the geometry types, and the first figure or footprint write would fail until a restart.
await using (var migrationSource = new NpgsqlDataSourceBuilder(postgresConnStr).Build())
{
  await new VmsDbMigrator(migrationSource, "VmsMap", mapContentRoot, "7743512881")
    .MigrateAsync();
}
await maintenanceGate.AfterMigrationsAsync(CancellationToken.None);

app.UseVmsDaprAppToken();

app.MapGrpcService<MapServiceImpl>();
app.MapGrpcService<OutboundJournalIngressService>();

await app.RunAsync();

static string Require(string name) =>
  Environment.GetEnvironmentVariable(name)
    ?? throw new InvalidOperationException($"Required environment variable '{name}' is not set");

static int RequirePort(string name) =>
  int.TryParse(Environment.GetEnvironmentVariable(name), out var p)
    ? p
    : throw new InvalidOperationException($"Required environment variable '{name}' must be a valid integer");

static string BuildPostgresConnectionString()
{
  var dsn = Environment.GetEnvironmentVariable("VMS_MAP_POSTGRES_DSN")
    ?? Environment.GetEnvironmentVariable("POSTGRES_DSN");
  if (!string.IsNullOrWhiteSpace(dsn))
    return dsn;

  return $"Host={Require("POSTGRES_HOST")};Port={Require("POSTGRES_PORT")};" +
    $"Database={Require("POSTGRES_MAP_DB")};Username={Require("POSTGRES_USER")};" +
    $"Password={Require("POSTGRES_PASSWORD")}";
}
