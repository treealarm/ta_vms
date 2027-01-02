using Dapr.Messaging.PublishSubscribe.Extensions;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using VmsCfg;
using VmsLog;

var builder = WebApplication.CreateBuilder(args);
builder.AddVmsLogging();

var grpcPort = RequirePort("CFG_VMS_PORT");

builder.Services.AddGrpc(options =>
{
  options.Interceptors.Add<NodeProfileWriteGuard>();
  options.Interceptors.Add<VmsCfg.MaintenanceInterceptor>();
});
builder.Services.AddSingleton<NodeProfileWriteGuard>();
builder.Services.AddDaprClient();
builder.Services.AddSingleton(TimeProvider.System);
var postgresConnStr = BuildPostgresConnectionString();
builder.Services.AddSingleton(_ => NpgsqlDataSource.Create(postgresConnStr));
builder.Services.AddDbContextFactory<VmsCfgDbContext>(options =>
  options.UseNpgsql(postgresConnStr));
var deploymentProfile = DeploymentProfile.FromEnvironment();
var nodeDataDirectory = deploymentProfile.NodeProfile
  ? Environment.GetEnvironmentVariable("TAVMS_DATA_DIR")
  : null;
if (deploymentProfile.NodeProfile && string.IsNullOrWhiteSpace(nodeDataDirectory))
  throw new InvalidOperationException(
    "Required environment variable 'TAVMS_DATA_DIR' is not set: a Node's local VmsCfg writes the protected process assignment export beneath it");
builder.Services.AddSingleton(deploymentProfile);
if (deploymentProfile.NodeProfile)
{
  var localSingletonAppId = Environment.GetEnvironmentVariable("DAPR_SINGLETON_APP_ID");
  if (string.IsNullOrWhiteSpace(localSingletonAppId))
    throw new InvalidOperationException(
      "Required environment variable 'DAPR_SINGLETON_APP_ID' is not set: a Node's local VmsCfg accepts configuration apply only from its local VmsSingleton");
  builder.Services.AddSingleton(new NodeLocalApplyCaller(localSingletonAppId.Trim()));
}
builder.Services.AddSingleton<DbMigrator>();
builder.Services.AddSingleton<ScheduleDb>();
builder.Services.AddSingleton<ScheduleCache>();
builder.Services.AddSingleton<NodeStateStorage>();
builder.Services.AddSingleton(sp => new StreamStatsCache(
  sp.GetRequiredService<Dapr.Client.DaprClient>(),
  sp.GetRequiredService<ILogger<StreamStatsCache>>(),
  sp.GetRequiredService<NodeStateStorage>()));
builder.Services.AddSingleton(sp => new MediaServerStatusReader(
  sp.GetRequiredService<Dapr.Client.DaprClient>(),
  VmsCfgBusSettings.FromEnvironment(),
  sp.GetRequiredService<ILoggerFactory>().CreateLogger("MediaServerStatusReader"),
  sp.GetRequiredService<NodeStateStorage>()));
builder.Services.AddSingleton<OutboundStateSourceService>();
builder.Services.AddSingleton<OutboundStateIngressService>();
if (deploymentProfile.NodeProfile)
  builder.Services.AddHostedService(sp => new NodeStateCollector(
  sp.GetRequiredService<NodeStateStorage>(),
  sp.GetRequiredService<NpgsqlDataSource>(),
  sp.GetRequiredService<Dapr.Client.DaprClient>(),
  sp.GetRequiredService<DeploymentProfile>(),
  sp.GetRequiredService<TimeProvider>(),
  sp.GetRequiredService<ILogger<NodeStateCollector>>(),
  sp.GetService<ScheduleCache>()));
builder.Services.AddSingleton<CameraStorage>();
builder.Services.AddSingleton<NodeRegistry>();
builder.Services.AddSingleton<IMaintenanceStatePublisher, DaprMaintenanceStatePublisher>();
builder.Services.AddSingleton<SiteBackupService>();
builder.Services.AddSingleton(sp => new NodeBackupService(
  sp.GetRequiredService<IDbContextFactory<VmsCfgDbContext>>(),
  sp.GetRequiredService<ILogger<NodeBackupService>>(),
  deploymentProfile));
builder.Services.AddHostedService<BackupBarrierMonitor>();
builder.Services.AddSingleton<IntegrationRegistry>();
builder.Services.AddSingleton<StorageDb>();
builder.Services.AddSingleton<LinkMembershipStorage>();
builder.Services.AddSingleton<NodeConfigGenerationStorage>();
builder.Services.AddSingleton<NodeConfigConsumerStorage>();
builder.Services.AddSingleton<NodeConfigReportStorage>();
builder.Services.AddSingleton<NodeCameraAssignmentService>();
builder.Services.AddSingleton<NodeDevicePurgeService>();
builder.Services.AddSingleton<DevicePurgeBarrierService>();
builder.Services.AddSingleton<CameraMoveService>();
builder.Services.AddSingleton(sp => new LiveSessionStorage(
  sp.GetRequiredService<IDbContextFactory<VmsCfgDbContext>>()));
// The VmsMap executable slice client is optional until plan 47e connects the real map assembly
// and every installation supplies DAPR_MAP_APP_ID to VmsCfg; without it the artifact has no map
// section. When present, VmsMap answers both the descriptor and the parts and the periodic
// refresh service catches missed map revision signals.
var mapAppId = Environment.GetEnvironmentVariable("DAPR_MAP_APP_ID");
IMapExecutableSliceSource? mapSliceSource = deploymentProfile.NodeProfile || string.IsNullOrWhiteSpace(mapAppId)
  ? null
  : new GrpcMapExecutableSliceSource(
      new Vms.Map.MapService.MapServiceClient(VmsLog.DaprInvocation.CreateInvoker(mapAppId!)));
builder.Services.AddSingleton(sp => new NodeConfigArtifactService(
  sp.GetRequiredService<IDbContextFactory<VmsCfgDbContext>>(),
  sp.GetRequiredService<NpgsqlDataSource>(),
  sp.GetRequiredService<ILogger<NodeConfigArtifactService>>(),
  mapSliceSource,
  sp.GetRequiredService<MapSliceStagingBudget>()));
builder.Services.AddSingleton(new MapSliceStagingBudget());
builder.Services.AddHostedService<NodeMapSliceRefreshService>();
if (deploymentProfile.NodeProfile)
{
  builder.Services.AddSingleton<INodeConfigBusPublisher, DaprNodeConfigBusPublisher>();
  builder.Services.AddSingleton<NodeConfigInvalidationDispatcher>();
  builder.Services.AddHostedService<NodeConfigInvalidationWorker>();
  builder.Services.AddSingleton(sp => new NodeConfigProcessExporter(
    sp.GetRequiredService<IDbContextFactory<VmsCfgDbContext>>(),
    NodeConfigProcessExporter.PathForDataDirectory(nodeDataDirectory!),
    sp.GetRequiredService<ILogger<NodeConfigProcessExporter>>()));
}
builder.Services.AddSingleton(sp => new NodeConfigApplyService(
  sp.GetRequiredService<IDbContextFactory<VmsCfgDbContext>>(),
  sp.GetRequiredService<NpgsqlDataSource>(),
  sp.GetRequiredService<ILogger<NodeConfigApplyService>>(),
  deploymentProfile,
  scheduleCache: sp.GetService<ScheduleCache>(),
  invalidationDispatcher: sp.GetService<NodeConfigInvalidationDispatcher>(),
  processExporter: sp.GetService<NodeConfigProcessExporter>()));
builder.Services.AddSingleton<CameraDeviceSettingsStorage>();
builder.Services.AddSingleton<AlarmDefinitionStorage>();
builder.Services.AddSingleton<EventSubscriptionStorage>();
var busSettings = VmsCfgBusSettings.FromEnvironment();
builder.Services.AddSingleton(busSettings);
builder.Services.AddSingleton<DeviceSettingsNotifier>();
builder.Services.AddSingleton<DeviceConfigNotifier>();
builder.Services.AddSingleton<IDeviceConfigNotifier>(sp => sp.GetRequiredService<DeviceConfigNotifier>());
builder.Services.AddSingleton<DevicePurgeNotifier>();
builder.Services.AddSingleton<IDevicePurgeNotifier>(sp => sp.GetRequiredService<DevicePurgeNotifier>());
builder.Services.AddSingleton<RuntimeConfigNotifier>();
builder.Services.AddSingleton<IRuntimeConfigNotifier>(sp => sp.GetRequiredService<RuntimeConfigNotifier>());
builder.Services.AddSingleton<DeviceRegistryStorage>();
builder.Services.AddSingleton<CameraLifecycleHandler>();
builder.Services.AddSingleton<IDeviceLifecycleHandler>(sp => sp.GetRequiredService<CameraLifecycleHandler>());
builder.Services.AddSingleton<ManifestDeviceLifecycleHandler>();
builder.Services.AddSingleton<IDeviceLifecycleHandler>(sp => sp.GetRequiredService<ManifestDeviceLifecycleHandler>());
builder.Services.AddSingleton<DeviceLifecycleService>();
builder.Services.AddSingleton<CameraConfigService>();
builder.Services.AddSingleton<VmsCfg.Demo.DemoCameras>();
builder.Services.AddSingleton<VmsCfg.Demo.DemoMonitor>();
builder.Services.AddSingleton<VmsCfg.Demo.DemoDevices>();
builder.Services.AddSingleton<VmsCfg.Demo.DemoRouting>();
builder.Services.AddSingleton<VmsCfg.Demo.DemoBindings>();
// One orchestration for the button and for `DEMO_CONFIG`: the same idempotent install either way.
builder.Services.AddSingleton<VmsCfg.Demo.DemoInstaller>();
// `DEMO_CONFIG` names a world whose video wall this service installs at startup; empty is none.
builder.Services.AddHostedService<VmsCfg.Demo.DemoInstallService>();
builder.Services.AddSingleton(sp => new NodeArmingPlanService(
  sp.GetRequiredService<IDbContextFactory<VmsCfgDbContext>>(),
  sp.GetRequiredService<TimeProvider>()));
builder.Services.AddSingleton(sp => new NodeRuleContextService(
  sp.GetRequiredService<IDbContextFactory<VmsCfgDbContext>>()));
builder.Services.AddSingleton<CfgServiceImpl>();
builder.Services.AddSingleton<StorageServiceImpl>();

builder.WebHost.ConfigureKestrel(options =>
{
  options.ListenLocalhost(grpcPort, lo => lo.Protocols = HttpProtocols.Http2);
});

var app = builder.Build();
app.UseVmsDaprAppToken();

// A malformed MEDIA_SERVER_PAIRS is a misconfiguration: it should stop the process while someone is
// still watching the startup, not surface later as one failing gRPC call.
NodeRegistry.ConfiguredPairs(deploymentProfile);

{
  var migrationSource = app.Services.GetRequiredService<NpgsqlDataSource>();
  var migrationLogger = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("VmsCfg.Migrations");
  await SiteBackupService.RunStartupMigrationAsync(
    migrationSource,
    ct => app.Services.GetRequiredService<DbMigrator>().MigrateAsync(),
    migrationLogger,
    CancellationToken.None);
}
var startupBackup = app.Services.GetRequiredService<SiteBackupService>();
var startupLogger = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("VmsCfg.Startup");
await SiteBackupService.RunStartupWritesAsync(startupBackup, async () =>
{
  await app.Services.GetRequiredService<NodeRegistry>().CloseLegacyEnrollmentForNewSiteAsync(CancellationToken.None);
  if (!deploymentProfile.NodeProfile)
  {
    // The camera's built-in manifest must exist before the first ListDeviceKinds. A malformed
    // embedded resource stops startup here rather than serving a kind the Core cannot describe.
    var integrations = app.Services.GetRequiredService<IntegrationRegistry>();
    await integrations.EnsureBuiltinAsync(CancellationToken.None);
    // A projection of the nodes seeded by the migration step and the seed hook, before the first
    // request: a camera's assignment and the tree's instance list both read it.
    await integrations.SyncOnvifInstancesAsync(CancellationToken.None);
  }
  await app.Services.GetRequiredService<NodeRegistry>().WarnIfEnrollmentOpenAsync(CancellationToken.None);
  // Loaded before the first request: GetDevice resolves schedule_active from this cache, and an
  // empty cache would report "not recording" for a camera whose window is currently open.
  await app.Services.GetRequiredService<ScheduleCache>().ReloadAsync(CancellationToken.None);
  if (!deploymentProfile.NodeProfile)
  {
    // A camera created without a compatible volume left a durable request; finish it after a
    // restart instead of waiting for the next camera or storage write. A Node takes no implicit
    // resource assignment: its configuration comes from the applied Site slice.
    await app.Services.GetRequiredService<CameraConfigService>()
      .CompletePendingStorageAssignmentsAsync(null, CancellationToken.None);
  }
  else
  {
    // A Node starts from its active verified copy, or honestly reports unprovisioned/corrupt;
    // it never treats an absent copy as a successfully applied empty configuration. An inactive
    // older copy stays protected but is not selected automatically.
    var nodeConfig = await app.Services.GetRequiredService<NodeConfigApplyService>()
      .InspectAsync(CancellationToken.None);
    if (nodeConfig.Status == NodeConfigApplyStatuses.Corrupt)
      startupLogger.LogError("Node configuration is corrupt: {Detail}", nodeConfig.Detail);
    else if (nodeConfig.Status == NodeConfigApplyStatuses.Unprovisioned)
      startupLogger.LogInformation("Node configuration is unprovisioned: {Detail}", nodeConfig.Detail);
    else if (nodeConfig.Detail.Length > 0)
      startupLogger.LogWarning("Last node configuration apply failed: {Detail}", nodeConfig.Detail);
  }
}, startupLogger, CancellationToken.None);
app.MapGrpcService<CfgServiceImpl>();
app.MapGrpcService<StorageServiceImpl>();
app.MapGrpcService<OutboundStateSourceService>();
app.MapGrpcService<OutboundStateIngressService>();

app.Run();

static string Require(string name) =>
  Environment.GetEnvironmentVariable(name)
    ?? throw new InvalidOperationException($"Required environment variable '{name}' is not set");

static int RequirePort(string name) =>
  int.TryParse(Environment.GetEnvironmentVariable(name), out var p)
    ? p
    : throw new InvalidOperationException($"Required environment variable '{name}' must be a valid integer");

static string BuildPostgresConnectionString()
{
  var dsn = Environment.GetEnvironmentVariable("VMS_CFG_POSTGRES_DSN")
    ?? Environment.GetEnvironmentVariable("POSTGRES_DSN");
  if (!string.IsNullOrWhiteSpace(dsn))
    return dsn;

  return $"Host={Require("POSTGRES_HOST")};Port={Require("POSTGRES_PORT")};" +
    $"Database={Require("POSTGRES_CFG_DB")};Username={Require("POSTGRES_USER")};" +
    $"Password={Require("POSTGRES_PASSWORD")}";
}
