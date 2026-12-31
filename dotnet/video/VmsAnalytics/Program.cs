using Analytics;
using Dapr.Client;
using Dapr.Messaging.PublishSubscribe.Extensions;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Pgvector;
using Pgvector.EntityFrameworkCore;
using Vms.Cfg;
using VmsAnalytics;
using VmsDb;
using VmsLog;

var builder = WebApplication.CreateBuilder(args);
builder.AddVmsLogging();

var cfgAppId = Require("DAPR_CFG_APP_ID");
var appId = Require("APP_ID");
var ownServerId = Require("OWN_SERVER_ID");
if (string.IsNullOrWhiteSpace(ownServerId))
  throw new InvalidOperationException("Environment variable 'OWN_SERVER_ID' must not be empty");
var grpcPort = RequirePort("ANALYTICS_VMS_PORT");
var debounceSeconds = RequirePort("ANALYTICS_DEBOUNCE_SECONDS");
if (debounceSeconds <= 0)
  throw new InvalidOperationException(
    "Environment variable 'ANALYTICS_DEBOUNCE_SECONDS' must be positive");
var debounce = new AnalyticsDebounceSettings((uint)debounceSeconds);
var searchBudget = SearchBudgetOptions.FromEnvironment();

builder.Services.AddGrpc();
builder.Services.AddDaprClient();
builder.Services.AddDaprPubSubClient();
builder.AddVmsDebugState();

builder.Services.AddSingleton(new AnalyticsNode(ownServerId));
builder.Services.AddSingleton(_ =>
  new CfgService.CfgServiceClient(DaprInvocation.CreateInvoker(cfgAppId)));
builder.Services.AddSingleton(_ =>
  new StorageService.StorageServiceClient(DaprInvocation.CreateInvoker(cfgAppId)));
builder.Services.AddSingleton<ServerPairRegistry>();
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
builder.Services.AddSingleton<CameraStorageResolver>();
builder.Services.AddSingleton<ICameraStorageLookup>(sp => sp.GetRequiredService<CameraStorageResolver>());
builder.Services.AddSingleton<IStorageRootResolver>(sp => sp.GetRequiredService<CameraStorageResolver>());
builder.Services.AddSingleton<CameraServerCache>();
// The processing gate exists even without analytics workers: the device-history purge closes and
// waits on it, and with no consumer registered it simply reports idle.
builder.Services.AddSingleton<CameraProcessingGate>();
builder.Services.AddSingleton<ICropFileCleanup, CropFileCleanup>();
builder.Services.AddSingleton<DeviceHistoryTombstoneStore>();
builder.Services.AddSingleton<DetectionHistoryPurger>();
// Registered outside the "are there any analytics workers" block below: the ONVIF source reaches
// AnalyticsServiceImpl regardless of whether a CV worker exists.
builder.Services.AddSingleton<MetadataArchiveWriter>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<MetadataArchiveWriter>());

// video_a workers are optional: if none are configured, analytics ingestion is simply inactive —
// no exception, no crash. Multiple
// workers (comma-separated app-ids) are sharded by rendezvous hash in AnalyticsWorkerRegistry.
var workerAppIds = (Environment.GetEnvironmentVariable("DAPR_ANALYTICS_WORKER_APP_IDS") ?? "")
  .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
if (workerAppIds.Length > 0)
{
  builder.Services.AddSingleton(_ => new AnalyticsWorkerRegistry(
    workerAppIds.ToDictionary(
      appId => appId,
      IAnalyticsWorkerClient (appId) => new AnalyticsWorkerClient(
        new AnalyticsService.AnalyticsServiceClient(DaprInvocation.CreateInvoker(appId))))));
  builder.Services.AddSingleton<AnalyticsWatchCache>();
  builder.Services.AddSingleton<IAnalyticsWatchStop, AnalyticsWatchStop>();
  builder.Services.AddSingleton<WatchGenerationTracker>();
  builder.Services.AddSingleton<WatchReconciler>();
  builder.Services.AddHostedService(sp => sp.GetRequiredService<WatchReconciler>()); // keep-alive loop
  builder.Services.AddHostedService<AnalyticsWatchSubscriber>();
  // The map event follows the persisted row, not the call: the publisher's sweep is what makes a
  // crash between the commit and the bus harmless.
  builder.Services.AddSingleton<IAnalyticsEventSink>(sp => new DaprAnalyticsEventSink(
    sp.GetRequiredService<DaprClient>(), Require("PUBSUB_NAME")));
  builder.Services.AddSingleton<AnalyticsEventPublisher>();
  builder.Services.AddHostedService(sp => sp.GetRequiredService<AnalyticsEventPublisher>());
  builder.Services.AddHostedService<DetectionStreamConsumer>();
  builder.Services.AddHostedService<CropJanitor>();
}
// else: AnalyticsWatchCache/WatchReconciler/subscriber/consumer/janitor are not registered —
// there is nothing to reconcile against without a worker to call.

builder.Services.AddSingleton(debounce);
builder.Services.AddSingleton(_ => new DetectionDebouncer(debounce.Window));
builder.Services.AddSingleton<AnalyticsActivityLog>();
builder.Services.AddSingleton<LiveDetectionBroadcaster>();
builder.Services.AddSingleton<RecentLiveEmbeddingCache>();
builder.Services.AddSingleton<TrackEmbeddingCache>();
builder.Services.AddSingleton<DetectionEventAdmission>();
// ONVIF events for the monitor. Registered unconditionally, like the broadcaster above: it needs no
// analytics worker, only a camera with an event subscription.
builder.Services.AddSingleton<LiveEventBroadcaster>();
// Re-identification: resolves object_id from embeddings in PostgreSQL (object_merges and stored
// vectors) and picks the event_id group by time gap. Env vars validated on startup.
builder.Services.AddSingleton<IObjectIdentityStore, PostgresObjectIdentityStore>();
builder.Services.AddSingleton<IObjectIdentityResolver, PostgresObjectIdentityResolver>();
builder.Services.AddSingleton(_ => ObjectSessionPolicy.FromEnvironment());
builder.Services.AddSingleton<IObjectSessionStore, PostgresObjectSessionStore>();
builder.Services.AddSingleton<ObjectSessionService>();
// Idempotent save pipeline: delivery journal, crop writer and RetainEvent sender for the unified
// save; cleanup sweeps stale sessions and abandoned partial deliveries.
builder.Services.AddSingleton<IDetectionCropWriter, DetectionCropWriter>();
builder.Services.AddSingleton<IRetainEventSender, FsRetainEventSender>();

var postgresConnStr = BuildPostgresConnectionString();
var dataSourceBuilder = new NpgsqlDataSourceBuilder(postgresConnStr);
dataSourceBuilder.UseVector();
var dataSource = dataSourceBuilder.Build();
builder.Services.AddSingleton<NpgsqlDataSource>(dataSource);
builder.Services.AddDbContextFactory<AnalyticsDbContext>(options =>
  options.UseNpgsql(dataSource, o => o.UseVector()));
builder.Services.AddSingleton(sp => new VmsDbMigrator(
  sp.GetRequiredService<NpgsqlDataSource>(),
  "VmsAnalytics",
  builder.Environment.ContentRootPath,
  "7743512880"));
builder.Services.AddSingleton(searchBudget);
builder.Services.AddSingleton<EmbeddingSpaceRegistry>();
builder.Services.AddSingleton<DetectionEmbeddingWriter>();
builder.Services.AddSingleton<IDetectionDeliveryStore, PostgresDetectionDeliveryStore>();
builder.Services.AddSingleton<DetectionSaveService>();
builder.Services.AddHostedService<AnalyticsOperationCleanup>();
builder.Services.AddSingleton<PostgresEmbeddingSearchStore>();
builder.Services.AddSingleton<EmbeddingSearchIndexer>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<EmbeddingSearchIndexer>());
builder.Services.AddSingleton<AnalyticsServiceImpl>();

builder.WebHost.ConfigureKestrel(options =>
{
  options.ListenLocalhost(grpcPort, lo => lo.Protocols = HttpProtocols.Http2);
});

var app = builder.Build();
app.UseVmsDaprAppToken();
await app.Services.GetRequiredService<VmsDbMigrator>().MigrateAsync();

// ServerPairRegistry needs the media-server<->fs pairing table before the first RetainEvent call,
// and then again whenever a node joins or leaves: VmsCfg keeps the nodes, and a node enrolled after
// this started would otherwise have no FS here until a restart. Read again every 30 s, as web_srv does.
var registry = app.Services.GetRequiredService<ServerPairRegistry>();
var consumerTracker = app.Services.GetRequiredService<NodeConfigConsumerTracker>();
var assignmentStops = app.Services.GetService<NodeCameraAssignmentStopReporter>();
var devicePurgeStops = app.Services.GetService<NodeDevicePurgeStopReporter>();
_ = Task.Run(async () =>
{
  var loaded = false;
  await consumerTracker.InitializeAsync(CancellationToken.None);
  while (true)
  {
    // With workers the watch subscriber owns reconciliation and confirms its generation. With
    // no workers there is no watch set to reconcile, so the pair refresh itself is the consumer's
    // reconcile and confirms what the local VmsCfg applied.
    if (workerAppIds.Length == 0)
    {
      loaded = await consumerTracker.ReconcileAsync(async ct =>
      {
        try
        {
          await registry.InitAsync(ct);
          if (assignmentStops is not null)
            await assignmentStops.ConfirmPendingAsync(ct);
          if (devicePurgeStops is not null)
            await devicePurgeStops.ConfirmPendingAsync(ct);
          return null;
        }
        catch (Exception ex)
        {
          Console.Error.WriteLine($"VmsAnalytics: reading the nodes from VmsCfg failed, retrying: {ex.Message}");
          return ex.Message;
        }
      }, CancellationToken.None);
    }
    else
    {
      try
      {
        await registry.InitAsync();
        loaded = true;
      }
      catch (Exception ex)
      {
        Console.Error.WriteLine($"VmsAnalytics: reading the nodes from VmsCfg failed, retrying: {ex.Message}");
      }
    }
    await Task.Delay(loaded ? 30_000 : 5_000);
  }
});

app.MapGrpcService<AnalyticsServiceImpl>();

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
  var dsn = Environment.GetEnvironmentVariable("VMS_ANALYTICS_POSTGRES_DSN")
    ?? Environment.GetEnvironmentVariable("POSTGRES_DSN");
  if (!string.IsNullOrWhiteSpace(dsn))
    return dsn;

  return $"Host={Require("POSTGRES_HOST")};Port={Require("POSTGRES_PORT")};" +
    $"Database={Require("POSTGRES_ANALYTICS_DB")};Username={Require("POSTGRES_USER")};" +
    $"Password={Require("POSTGRES_PASSWORD")}";
}
