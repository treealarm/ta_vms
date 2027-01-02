using Dapr.Client;
using Dapr.Messaging.PublishSubscribe;
using Dapr.Messaging.PublishSubscribe.Extensions;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Npgsql;
using VmsDb;
using Vms.Analytics;
using Vms.Cfg;
using Vms.Map;
using VmsLog;
using VmsSingleton;
using VmsSingleton.EventRouting;
using VmsSingleton.Link;
using VmsSingleton.Live;
using VmsSingleton.Reactions;
using VmsSingleton.Scheduling;
using VmsSingleton.Services;
using VmsJournal;
using LinkOptions = VmsSingleton.Link.LinkOptions;

// The one process in the system that must never be replicated — see CLAUDE.md. It holds work that
// has to happen exactly once (periodic jobs over global state) and in-memory aggregation that a
// second instance would split rather than share: all replicas of an app id share one Dapr consumer
// group, so a second copy would receive half the events and answer with half the picture.
var builder = WebApplication.CreateBuilder(args);
builder.AddVmsLogging();
// The event router's failed and suppressed runs are reported here; without it the diagnostics the
// plan promises have nowhere to go.
builder.AddVmsDebugState();

var grpcPort = RequirePort("SINGLETON_VMS_PORT");
var role = (Environment.GetEnvironmentVariable("TAVMS_ROLE") ?? string.Empty).Trim().ToLowerInvariant();
var isNode = role == LinkOptions.RoleNode;
var linkOptions = LinkOptions.TryFromEnvironment(role, grpcPort);
LinkTlsMaterial? linkMaterial = linkOptions is null ? null : LinkTlsMaterial.Load(linkOptions);

builder.Services.AddGrpc();
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<EntityStateRegistry>();
builder.Services.AddHostedService<EntityStateSweepService>();
builder.Services.AddSingleton<SingletonServiceImpl>();

if (isNode)
{
  // A Node contour has no site-wide coordination: no map gateway, event router, schedules or
  // purge. It owns its local service set, its own local backup schedule (driven against its local
  // VmsCfg, never waiting for Site) and, when configured, NodeLink.
  builder.Services.AddSingleton<IServiceInvokerFactory>(_ => new DaprServiceInvokerFactory());
  // The Node evaluates its own recording schedules and lets alarm-override leases expire
  // against its local VmsCfg; this single instance is the timer for this contour (plan 47e §1).
  builder.Services.AddDaprPubSubClient();
  builder.Services.AddRecordingScheduleRuntime();
  // The local executable arming plan: the map computed the boundaries, the Node applies them on
  // its own clock and before accepting any device fact (plan 47e §2).
  builder.Services.AddSingleton(sp => new NodeArmingRuntime(
    sp.GetRequiredService<CfgService.CfgServiceClient>(),
    sp.GetRequiredService<ILogger<NodeArmingRuntime>>()));
  builder.Services.AddHostedService(sp => sp.GetRequiredService<NodeArmingRuntime>());
  builder.Services.AddHostedService(sp => new NodeArmingPlanSignal(
    sp.GetRequiredService<DaprPublishSubscribeClient>(),
    sp.GetRequiredService<NodeArmingRuntime>(),
    sp.GetRequiredService<ILogger<NodeArmingPlanSignal>>()));
  // The Node's own local VmsCfg is the durable owner of its membership record, accepted
  // session-number maximum, applied slice, backup settings/status and write admission.
  var nodeCfgAppId = Require("DAPR_CFG_APP_ID");
  builder.Services.AddSingleton(_ =>
    new CfgService.CfgServiceClient(DaprInvocation.CreateInvoker(nodeCfgAppId)));
  // The local rule handler's durable ingress journal and accepted operations live in the Node's
  // own reactions database (plan 47e §2), never in the map database.
  var reactionsDatabase = ReactionsDatabaseConnection.Resolve(Environment.GetEnvironmentVariable);
  Console.Error.WriteLine($"VmsSingleton: reactions using {reactionsDatabase.Describe()}");
  builder.Services.AddSingleton(_ => NpgsqlDataSource.Create(reactionsDatabase.ConnectionString));
  builder.Services.AddSingleton(sp => new VmsDbMigrator(
    sp.GetRequiredService<NpgsqlDataSource>(),
    "VmsSingleton",
    builder.Environment.ContentRootPath,
    "hashtext('ta_vms_reactions_migrations')"));
  builder.Services.AddSingleton(sp => new ReactionsStore(
    sp.GetRequiredService<NpgsqlDataSource>(),
    sp.GetRequiredService<TimeProvider>()));
  builder.Services.AddSingleton(sp => new LocalRuleStore(
    sp.GetRequiredService<NpgsqlDataSource>(),
    sp.GetRequiredService<TimeProvider>()));
  builder.Services.AddSingleton<IOutboundJournalSource>(sp =>
    new ReactionsOutboundJournalSource(sp.GetRequiredService<NpgsqlDataSource>()));
  builder.Services.AddSingleton<IReactionsSourceContextProvider>(sp =>
    new CfgReactionsSourceContextProvider(sp.GetRequiredService<CfgService.CfgServiceClient>()));
  builder.Services.AddSingleton<ILocalRuleContextProvider>(sp =>
    new CfgLocalRuleContextProvider(sp.GetRequiredService<CfgService.CfgServiceClient>()));
  builder.Services.AddSingleton<ILocalRetainExecutor>(sp =>
    new LocalFsRetainExecutor(sp.GetRequiredService<CfgService.CfgServiceClient>()));
  builder.Services.AddSingleton<INodeArmingStateSource>(sp =>
    sp.GetRequiredService<NodeArmingRuntime>());
  builder.Services.AddSingleton<LocalRuleHandler>();
  builder.Services.AddHostedService(sp => sp.GetRequiredService<LocalRuleHandler>());
  builder.Services.AddSingleton<ReactionsGrpcService>();
  builder.Services.AddSingleton<INodeBackupTaskRunner, ProcessBackupTaskRunner>();
  builder.Services.AddHostedService<NodeBackupScheduler>();
  if (linkOptions is not null && linkMaterial is not null)
  {
    builder.Services.AddSingleton(linkOptions);
    builder.Services.AddSingleton(linkMaterial);
    builder.Services.AddSingleton<ILinkMembership>(sp => new CfgLinkMembership(
      new FileLinkMembership(linkOptions.MembershipPath),
      sp.GetRequiredService<CfgService.CfgServiceClient>()));
    // Both the applied generation and the consumer confirmations come from this Node's local
    // VmsCfg database, never from a static placeholder or the Site.
    builder.Services.AddSingleton<ILinkConfigGeneration>(sp =>
      new CfgLinkConfigGeneration(sp.GetRequiredService<CfgService.CfgServiceClient>()));
    builder.Services.AddSingleton<ILinkNodeConfigReportSource>(sp =>
      new CfgLinkNodeConfigReportSource(sp.GetRequiredService<CfgService.CfgServiceClient>()));
    builder.Services.AddSingleton<NodeLinkState>();
    builder.Services.AddSingleton<NodeLinkAuthenticator>();
    builder.Services.AddSingleton<NodeLinkControlService>();
    builder.Services.AddSingleton<ILinkIntegrationObservationSource>(sp =>
      new CfgLinkIntegrationObservationSource(sp.GetRequiredService<CfgService.CfgServiceClient>()));
    builder.Services.AddSingleton<NodeIntegrationObservationLink>();
    builder.Services.AddSingleton<ILocalServiceResolver>(sp =>
    {
      var membership = sp.GetRequiredService<ILinkMembership>();
      var document = membership.LoadAsync(CancellationToken.None).GetAwaiter().GetResult();
      var self = document.FindByIdentity(linkOptions.Identity)
        ?? throw new InvalidOperationException(
          $"Link identity '{linkOptions.Identity}' is not present in membership fixture '{linkOptions.MembershipPath}'");
      return MediaServerPairResolver.FromEnvironment(self.ServerId);
    });
    builder.Services.AddSingleton<ILocalIntegrationResolver>(sp =>
      new CfgLocalIntegrationResolver(sp.GetRequiredService<CfgService.CfgServiceClient>()));
    builder.Services.AddSingleton<LiveNodeIdentity>(sp =>
    {
      var membership = sp.GetRequiredService<ILinkMembership>();
      var document = membership.LoadAsync(CancellationToken.None).GetAwaiter().GetResult();
      var self = document.FindByIdentity(linkOptions!.Identity)
        ?? throw new InvalidOperationException(
          $"Live link identity '{linkOptions!.Identity}' is not present in membership fixture '{linkOptions.MembershipPath}'");
      return new LiveNodeIdentity(self.ServerId);
    });
    builder.Services.AddSingleton<ILiveSessionBackend>(sp =>
      new CfgLiveSessionBackend(sp.GetRequiredService<CfgService.CfgServiceClient>()));
    builder.Services.AddSingleton(_ => new HttpClient
    {
      Timeout = LiveSessionExecutor.MediaMtxOfferTimeout,
    });
    builder.Services.AddSingleton<ILiveSessionExecutor>(sp => new LiveSessionExecutor(
      sp.GetRequiredService<ILiveSessionBackend>(),
      sp.GetRequiredService<HttpClient>(),
      sp.GetRequiredService<LiveNodeIdentity>(),
      sp.GetRequiredService<TimeProvider>(),
      sp.GetRequiredService<ILogger<LiveSessionExecutor>>()));
    builder.Services.AddHostedService(sp => new NodeLiveSessionJanitor(
      sp.GetRequiredService<ILiveSessionExecutor>(),
      sp.GetRequiredService<TimeProvider>(),
      sp.GetRequiredService<ILogger<NodeLiveSessionJanitor>>()));
    builder.Services.AddSingleton<NodeLinkService>();
    builder.Services.AddSingleton<NodeLinkFsGateway>();
    builder.Services.AddSingleton<ILinkSessionLiveRecorder>(sp => new CfgLinkSessionLiveRecorder(
      sp.GetRequiredService<CfgService.CfgServiceClient>()));
    builder.Services.AddSingleton<NodeOutboundJournalLink>();
    builder.Services.AddSingleton(sp => new NodeOutboundStateLink(
      sp.GetRequiredService<LinkOptions>(),
      sp.GetRequiredService<IServiceInvokerFactory>(),
      nodeCfgAppId,
      sp.GetRequiredService<TimeProvider>(),
      sp.GetRequiredService<ILogger<NodeOutboundStateLink>>()));
    builder.Services.AddSingleton<NodeConfigArtifactStaging>();
    builder.Services.AddSingleton<NodeConfigArtifactReceiver>();
    builder.Services.AddSingleton<ILinkNodeConfigApplier>(sp =>
      new CfgLinkNodeConfigApplier(sp.GetRequiredService<CfgService.CfgServiceClient>()));
    builder.Services.AddHostedService<NodeLinkSessionWorker>();
  }
}
else
{
  builder.Services.AddDaprPubSubClient();
  builder.Services.AddHostedService<EntityStateSubscriber>();

  var cfgAppId = Require("DAPR_CFG_APP_ID");
  builder.Services.AddSingleton(_ =>
    new CfgService.CfgServiceClient(DaprInvocation.CreateInvoker(cfgAppId)));

  // ── Event routing ─────────────────────────────────────────────────────────────────────────────
  // What reacts to a journal event, and the state of the reactions already under way. VmsSingleton
  // is where this lives because a run must happen in exactly one place (see CLAUDE.md); everything it
  // remembers between messages is in the shared state store, not in this process, so a restart
  // resumes rather than forgets.
  var mapAppId = Require("DAPR_MAP_APP_ID");
  var stateStoreName = Require("DAPR_STATE_STORE_NAME");

  builder.Services.AddSingleton(_ =>
    new MapService.MapServiceClient(DaprInvocation.CreateInvoker(mapAppId)));

  builder.Services.AddSingleton<IMapGateway, MapGateway>();
  builder.Services.AddSingleton<MediaServerRegistry>();
  builder.Services.AddSingleton<INodeActions>(sp => new NodeActions(
    sp.GetRequiredService<MediaServerRegistry>(),
    sp.GetService<ISiteLinkFsClient>(),
    sp.GetService<ISiteLinkMethodClient>()));
  builder.Services.AddSingleton<IRunStore>(sp => new DaprEventRunStore(
    sp.GetRequiredService<DaprClient>(), stateStoreName));
  builder.Services.AddSingleton<IRoutingDiagnostics, EntityStateRoutingDiagnostics>();

  // Registered as itself as well as a hosted service: the router reads it, and the hosted half is
  // the subscriber that invalidates it. The version source is what keeps a lost message from hiding
  // a change until the TTL (see SubscriptionCache.EnsureFreshAsync).
  builder.Services.AddSingleton<ISubscriptionVersionSource>(sp => new DaprSubscriptionVersionSource(
    sp.GetRequiredService<DaprClient>(), stateStoreName));
  builder.Services.AddSingleton(sp => new SubscriptionCache(
    sp.GetRequiredService<CfgService.CfgServiceClient>(),
    sp.GetRequiredService<DaprPublishSubscribeClient>(),
    sp.GetRequiredService<ISubscriptionVersionSource>(),
    sp.GetRequiredService<ILogger<SubscriptionCache>>()));
  // The router reads the same instance through the interface; registering only the concrete type
  // leaves EventRouter unconstructible and the service dead on its first start.
  builder.Services.AddSingleton<ISubscriptionSource>(sp => sp.GetRequiredService<SubscriptionCache>());
  builder.Services.AddHostedService(sp => sp.GetRequiredService<SubscriptionCache>());

  builder.Services.AddSingleton<ActionExecutor>();
  builder.Services.AddSingleton(sp => new EventRouter(
    sp.GetRequiredService<ISubscriptionSource>(),
    sp.GetRequiredService<IMapGateway>(),
    sp.GetRequiredService<ActionExecutor>(),
    sp.GetRequiredService<IRunStore>(),
    sp.GetRequiredService<IRoutingDiagnostics>(),
    sp.GetRequiredService<ILogger<EventRouter>>(),
    skipLocalSubscriptions: role == LinkOptions.RoleSite));
  builder.Services.AddHostedService<EventRouterSubscriber>();

  // The schedule ticker: one window boundary must produce one announcement, which is exactly the
  // guarantee this service exists to give. Evaluation stays in VmsCfg — see RecordingScheduleService.
  // A manifest Site owns the declaration only; each Node runs its own copy of this runtime.
  if (ScheduleRuntimeModule.EnabledForRole(role))
    builder.Services.AddRecordingScheduleRuntime();

  // Scheduled Site backup: VmsSingleton owns the durable period claim and status through VmsCfg;
  // the actual export is a local installer task with backup rights (no DSNs reach this service).
  builder.Services.AddSingleton<IBackupControl, CfgBackupControl>();
  builder.Services.AddSingleton<IBackupTaskRunner, ProcessBackupTaskRunner>();
  builder.Services.AddHostedService<SiteBackupScheduler>();

  // Permanent device deletion: the durable queue is VmsCfg's deleting status; every history owner
  // cleans its own slice in small idempotent batches before VmsCfg removes the registry row.
  // VmsAnalytics runs per node: the history purge fans out across every instance registered in
  // VmsCfg's node registry (analytics_id). A new Site has no archive analytics until 47f.
  builder.Services.AddSingleton(AnalyticsAvailability.FromEnvironment());
  builder.Services.AddSingleton<IAnalyticsInstanceDirectory>(sp =>
    new CfgAnalyticsInstanceDirectory(
      sp.GetRequiredService<CfgService.CfgServiceClient>(),
      sp.GetRequiredService<AnalyticsAvailability>(),
      sp.GetService<ISiteLinkMethodClient>()));

  builder.Services.AddSingleton<IDeviceHistoryOwner, MapDeviceHistoryOwner>();
  builder.Services.AddSingleton<IDeviceHistoryOwner, AnalyticsDeviceHistoryOwner>();
  builder.Services.AddSingleton<DeviceHistoryPurgeService>();
  builder.Services.AddHostedService(sp => sp.GetRequiredService<DeviceHistoryPurgeService>());
  builder.Services.AddHostedService<DevicePurgeSubscriber>();

  if (linkOptions is not null && linkMaterial is not null)
  {
    builder.Services.AddSingleton(linkOptions);
    builder.Services.AddSingleton(linkMaterial);
    // Session numbers are reserved durably through this Site's VmsCfg before any welcome is sent.
    builder.Services.AddSingleton<ILinkMembership>(sp => new CfgLinkMembership(
      new FileLinkMembership(linkOptions.MembershipPath),
      sp.GetRequiredService<CfgService.CfgServiceClient>()));
    builder.Services.AddSingleton<ILinkConfigGeneration>(sp =>
      new CfgLinkConfigGeneration(sp.GetRequiredService<CfgService.CfgServiceClient>()));
    builder.Services.AddSingleton<ILinkNodeConfigReportSink>(sp =>
      new CfgLinkNodeConfigReportSink(sp.GetRequiredService<CfgService.CfgServiceClient>()));
    builder.Services.AddSingleton<SiteLinkState>();
    builder.Services.AddSingleton<SiteLinkService>();
    builder.Services.AddSingleton<ISiteLinkFsClient>(sp => sp.GetRequiredService<SiteLinkService>());
    builder.Services.AddSingleton<ISiteLinkMethodClient>(sp => sp.GetRequiredService<SiteLinkService>());
    builder.Services.AddSingleton<SiteLinkFsGateway>();
    builder.Services.AddSingleton<ILinkNodeConfigArtifactSource, CfgLinkNodeConfigArtifactSource>();
    builder.Services.AddSingleton<SiteLinkAuthenticator>();
    builder.Services.AddSingleton<ILinkIntegrationObservationSink>(sp =>
      new CfgLinkIntegrationObservationSink(sp.GetRequiredService<CfgService.CfgServiceClient>()));
    var receiverAppIds = new Dictionary<string, string>(StringComparer.Ordinal)
    {
      [JournalReceivers.Map] = mapAppId,
      [JournalReceivers.Cfg] = cfgAppId,
    };
    var analyticsAppId = Environment.GetEnvironmentVariable("DAPR_ANALYTICS_APP_ID");
    if (!string.IsNullOrWhiteSpace(analyticsAppId))
      receiverAppIds[JournalReceivers.Analytics] = analyticsAppId.Trim();
    builder.Services.AddSingleton<IServiceInvokerFactory>(_ => new DaprServiceInvokerFactory());
    builder.Services.AddSingleton(sp => new SiteOutboundBarrierCoordinator(
      sp.GetRequiredService<IServiceInvokerFactory>(),
      receiverAppIds,
      sp.GetRequiredService<TimeProvider>(),
      sp.GetRequiredService<ILogger<SiteOutboundBarrierCoordinator>>()));
    builder.Services.AddSingleton(sp => new SiteOutboundJournalGateway(
      sp.GetRequiredService<IServiceInvokerFactory>(),
      receiverAppIds,
      sp.GetRequiredService<ILogger<SiteOutboundJournalGateway>>(),
      sp.GetRequiredService<SiteOutboundBarrierCoordinator>()));
    builder.Services.AddSingleton(sp => new SiteStateGateway(
      sp.GetRequiredService<IServiceInvokerFactory>(),
      receiverAppIds,
      sp.GetRequiredService<ILogger<SiteStateGateway>>()));
    builder.Services.AddHostedService<SiteOutboundBarrierRecoveryService>();
    builder.Services.AddSingleton<SiteLinkControlService>();
  }
}

builder.WebHost.ConfigureKestrel(options =>
{
  options.ListenLocalhost(grpcPort, lo => lo.Protocols = HttpProtocols.Http2);
  if (linkOptions is not null && linkMaterial is not null)
    LinkWebHost.ConfigureLinkListener(options, linkOptions, linkMaterial);
});

var app = builder.Build();
if (isNode)
  await app.Services.GetRequiredService<VmsDbMigrator>().MigrateAsync();
if (linkOptions is not null)
{
  LinkWebHost.ValidateStartup(app.Services, linkOptions);
  LinkWebHost.UseLinkRouting(app, linkOptions, isNode);
}
else
{
  app.UseVmsDaprAppToken();
}

app.MapGrpcService<SingletonServiceImpl>();
if (isNode)
  app.MapGrpcService<ReactionsGrpcService>();
if (linkOptions is not null)
{
  if (isNode)
  {
    app.MapGrpcService<NodeLinkFsGateway>();
    app.MapGrpcService<NodeLinkMediaGateway>();
    app.MapGrpcService<NodeLinkLiveGateway>();
    app.MapGrpcService<NodeLinkControlService>();
    var dynamicGateway = new NodeLinkDynamicGateway(app.Services.GetRequiredService<NodeLinkService>());
    foreach (var definition in LinkDynamicBinding.BuildDefinitions(dynamicGateway))
      app.MapGrpcService(_ => definition);
  }
  else
  {
    app.MapGrpcService<SiteLinkFsGateway>();
    app.MapGrpcService<SiteLinkMediaGateway>();
    app.MapGrpcService<SiteLinkLiveGateway>();
    app.MapGrpcService<SiteLinkControlService>();
    var dynamicGateway = new SiteLinkDynamicGateway(app.Services.GetRequiredService<SiteLinkService>());
    foreach (var definition in LinkDynamicBinding.BuildDefinitions(dynamicGateway))
      app.MapGrpcService(_ => definition);
  }
}

app.Run();

static string Require(string name) =>
  Environment.GetEnvironmentVariable(name)
    ?? throw new InvalidOperationException($"Required environment variable '{name}' is not set");

static int RequirePort(string name) =>
  int.TryParse(Environment.GetEnvironmentVariable(name), out var p)
    ? p
    : throw new InvalidOperationException($"Required environment variable '{name}' must be a valid integer");
