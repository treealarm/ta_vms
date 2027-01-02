using Dapr.Client;
using Dapr.Messaging.PublishSubscribe.Extensions;
using Dapr.Messaging.PublishSubscribe;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Vms.Cfg;
using VmsFs;
using VmsLog;
using VmsDb;

var builder = WebApplication.CreateBuilder(args);
builder.AddVmsLogging();

var cfgAppId = Require("DAPR_CFG_APP_ID");
var grpcPort = RequirePort("FS_VMS_PORT");
var ownAppId = Environment.GetEnvironmentVariable("APP_ID");

builder.Services.AddGrpc();
builder.Services.AddDaprClient();
builder.Services.AddDaprPubSubClient();
var nodePairing = new VmsFsNodePairing();
builder.Services.AddSingleton(nodePairing);
builder.Services.AddSingleton<ClipRemover>();
builder.Services.AddSingleton<StorageReconciliation>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<StorageReconciliation>());
builder.Services.AddSingleton<ClipCleaner>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<ClipCleaner>());
builder.Services.AddSingleton<StorageSpaceCleaner>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<StorageSpaceCleaner>());
builder.Services.AddSingleton<AlarmRecordingJobStore>();
builder.Services.AddSingleton(sp => new AlarmRecordingService(
  sp.GetRequiredService<CfgService.CfgServiceClient>(),
  sp.GetRequiredService<CameraSetupCache>(),
  sp.GetRequiredService<ILogger<AlarmRecordingService>>(),
  sp.GetRequiredService<NodeConfigConsumerTracker>(),
  sp.GetRequiredService<AlarmRecordingJobStore>()));
builder.Services.AddHostedService(sp => new AlarmRecordingRetryService(
  sp.GetRequiredService<AlarmRecordingJobStore>(),
  sp.GetRequiredService<AlarmRecordingService>(),
  sp.GetRequiredService<ILogger<AlarmRecordingRetryService>>()));
builder.Services.AddSingleton<IRetentionEventNotifier, DaprRetentionEventNotifier>();
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<LocalDiskFailureSignal>();
builder.Services.AddSingleton<LocalDiskFailureReconciler>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<LocalDiskFailureReconciler>());
var database = FsDatabaseConnection.Resolve(Environment.GetEnvironmentVariable);
Console.Error.WriteLine($"VmsFs: using {database.Describe()}");
builder.Services.AddSingleton(_ => NpgsqlDataSource.Create(database.ConnectionString));
builder.Services.AddDbContextFactory<ClipsDbContext>(options =>
  options.UseNpgsql(database.ConnectionString));
builder.Services.AddSingleton(_ =>
  new CfgService.CfgServiceClient(DaprInvocation.CreateInvoker(cfgAppId)));
builder.Services.AddSingleton(_ =>
  new StorageService.StorageServiceClient(DaprInvocation.CreateInvoker(cfgAppId)));
builder.Services.AddSingleton<INodeWriteGate>(sp => new LocalNodeWriteGate(
  sp.GetRequiredService<CfgService.CfgServiceClient>(),
  sp.GetRequiredService<ILogger<LocalNodeWriteGate>>(),
  NodeConfigConsumerTracker.IsNodeProcess(),
  sp.GetRequiredService<LocalDiskFailureSignal>()));
builder.Services.AddSingleton<ICameraPolicySnapshotStore, PostgresCameraPolicySnapshotStore>();
builder.Services.AddSingleton<CameraConfigCache>();
builder.Services.AddSingleton<CameraSetupCache>();
builder.Services.AddSingleton<StorageListCache>();
builder.Services.AddSingleton<CameraStorageCache>();
builder.Services.AddSingleton(sp =>
{
  var cfg = sp.GetRequiredService<CfgService.CfgServiceClient>();
  return new NodeConfigConsumerTracker(
    ownAppId ?? "vmsfs",
    async ct =>
    {
      var serverId = await nodePairing.GetServerIdAsync(ct);
      if (string.IsNullOrWhiteSpace(serverId))
        return 0;
      return (await cfg.GetNodeConfigGenerationAsync(
        new NodeConfigGenerationRequest { ServerId = serverId }, cancellationToken: ct)).Generation;
    },
    async (generation, error, ct) =>
    {
      var serverId = await nodePairing.GetServerIdAsync(ct);
      if (string.IsNullOrWhiteSpace(serverId) || generation == 0)
        return;
      var response = await cfg.ReportNodeConfigConsumerAsync(
        new ReportNodeConfigConsumerRequest
        {
          ServerId = serverId,
          ConsumerId = ownAppId ?? "vmsfs",
          Generation = generation,
          Error = error,
        }, cancellationToken: ct);
      if (!response.Success)
        throw new InvalidOperationException(response.Message);
    },
    sp.GetRequiredService<ILogger<NodeConfigConsumerTracker>>(),
    enabled: NodeConfigConsumerTracker.IsNodeProcess());
});
builder.Services.AddSingleton<IOutboundSourceContextProvider>(sp =>
  new CfgOutboundSourceContextProvider(
    sp.GetRequiredService<CfgService.CfgServiceClient>(),
    sp.GetRequiredService<CameraSetupCache>(),
    sp.GetRequiredService<NodeConfigConsumerTracker>(),
    ownAppId ?? "vmsfs"));
// Optional: the queue storage budget is sized at installation (peak bytes/s x outage window with
// index/WAL margin); the default keeps a node without the variable on a bounded budget.
var outboundBudgetBytes = ParseOutboundBudget(Environment.GetEnvironmentVariable("VMS_OUTBOUND_STORAGE_BUDGET_BYTES"));
builder.Services.AddSingleton(sp => new OutboundJournal(
  sp.GetRequiredService<IOutboundSourceContextProvider>(),
  sp.GetRequiredService<TimeProvider>(),
  sp.GetRequiredService<ILogger<OutboundJournal>>(),
  ownAppId ?? "vmsfs",
  outboundBudgetBytes,
  sp.GetRequiredService<NpgsqlDataSource>()));
builder.Services.AddSingleton(sp =>
{
  var cfg = sp.GetRequiredService<CfgService.CfgServiceClient>();
  var executorId = ownAppId ?? "vmsfs";
  return new NodeCameraAssignmentStopReporter(
    executorId,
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
          ExecutorId = executorId,
          Error = string.Empty,
        }, cancellationToken: ct);
      if (!response.Success)
        throw new InvalidOperationException(response.Message);
    },
    sp.GetRequiredService<ILogger<NodeCameraAssignmentStopReporter>>(),
    async (cameraId, ct) =>
    {
      var jobs = sp.GetRequiredService<EdgeImportJobStore>();
      await jobs.CancelForCameraAsync(cameraId, "camera assignment stopping", ct);
      return true;
    });
});
builder.Services.AddSingleton(sp =>
{
  var cfg = sp.GetRequiredService<CfgService.CfgServiceClient>();
  var executorId = ownAppId ?? "vmsfs";
  return new NodeDevicePurgeStopReporter(
    executorId,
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
          ExecutorId = executorId,
          Error = string.Empty,
        }, cancellationToken: ct);
      if (!response.Success)
        throw new InvalidOperationException(response.Message);
    },
    sp.GetRequiredService<ILogger<NodeDevicePurgeStopReporter>>(),
    async (deviceId, ct) =>
    {
      var jobs = sp.GetRequiredService<EdgeImportJobStore>();
      await jobs.CancelForCameraAsync(deviceId, "device history purge", ct);
      return true;
    });
});
builder.Services.AddSingleton(sp => new VmsFsNodeConfigReconcile(
  sp.GetRequiredService<CameraConfigCache>(),
  sp.GetRequiredService<CameraSetupCache>(),
  sp.GetRequiredService<StorageListCache>(),
  sp.GetRequiredService<CameraStorageCache>(),
  sp.GetRequiredService<NodeConfigConsumerTracker>(),
  sp.GetRequiredService<NodeCameraAssignmentStopReporter>(),
  sp.GetRequiredService<NodeDevicePurgeStopReporter>()));
builder.Services.AddHostedService(sp => new CameraConfigSubscriber(
  sp.GetRequiredService<DaprPublishSubscribeClient>(),
  sp.GetRequiredService<VmsFsNodeConfigReconcile>(),
  sp.GetRequiredService<ILogger<CameraConfigSubscriber>>(),
  sp.GetRequiredService<DaprClient>(),
  Environment.GetEnvironmentVariable("DAPR_STATE_STORE_NAME")));
builder.Services.AddHostedService(sp => new CameraStorageSubscriber(
  sp.GetRequiredService<DaprPublishSubscribeClient>(),
  sp.GetRequiredService<VmsFsNodeConfigReconcile>(),
  sp.GetRequiredService<ILogger<CameraStorageSubscriber>>()));
builder.Services.AddSingleton(sp => new VmsDbMigrator(
  sp.GetRequiredService<NpgsqlDataSource>(),
  "VmsFs",
  builder.Environment.ContentRootPath,
  "7743512879"));
builder.Services.AddSingleton<FsActivityLog>();
builder.Services.AddSingleton<ClipStorage>();
builder.Services.AddSingleton<MetadataSampleStore>();
builder.Services.AddSingleton<FragIndexWarmer>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<FragIndexWarmer>());
builder.Services.AddSingleton<ExportFileStore>();
builder.Services.AddSingleton<SourceOutageStore>();
builder.Services.AddSingleton<EdgeImportJobStore>();
builder.Services.AddSingleton<SourceLivenessTracker>();
builder.Services.AddSingleton<SourceVideoTracker>();
builder.Services.AddSingleton<ISourceVideoNotifier, DaprSourceVideoNotifier>();
builder.Services.AddSingleton<LivenessSweeper>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<LivenessSweeper>());
builder.Services.AddSingleton<EdgeImportScheduler>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<EdgeImportScheduler>());
builder.Services.AddHostedService<NodeStateReporter>();
builder.Services.AddSingleton<RoiTranscodeScheduler>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<RoiTranscodeScheduler>());
builder.Services.AddHostedService<EdgeExportCleaner>();
builder.Services.AddSingleton<FsServiceImpl>();
builder.Services.AddSingleton(sp => new OutboundJournalSourceService(
  sp.GetRequiredService<NpgsqlDataSource>(),
  ownAppId ?? "vmsfs",
  sp.GetRequiredService<LocalDiskFailureSignal>()));

builder.WebHost.ConfigureKestrel(options =>
{
  options.ListenLocalhost(grpcPort, lo => lo.Protocols = HttpProtocols.Http2);
});

var app = builder.Build();
app.UseVmsDaprAppToken();
await app.Services.GetRequiredService<VmsDbMigrator>().MigrateAsync();

app.MapGrpcService<FsServiceImpl>();
app.MapGrpcService<OutboundJournalSourceService>();

// Resolve this node's pairing in VmsCfg in the background so startup is not blocked.
if (!string.IsNullOrWhiteSpace(ownAppId))
{
  var cfg = app.Services.GetRequiredService<CfgService.CfgServiceClient>();
  _ = Task.Run(async () =>
  {
    var (ownServerId, onvifAppId, roiAppId) = await ResolveOwnNodeAsync(cfg, ownAppId);
    nodePairing.Publish(ownServerId);
    Console.Error.WriteLine(
      $"VmsFs: fs '{ownAppId}' is paired with server '{ownServerId}', onvif '{onvifAppId}', " +
      $"roi '{(string.IsNullOrWhiteSpace(roiAppId) ? "" : roiAppId)}'");
    // The node's server_id still says which cameras are this node's to enumerate in VmsCfg and
    // which local ONVIF service to ask; ta_fs itself is this node's own database.
    app.Services.GetRequiredService<LivenessSweeper>().SetScope(ownServerId);
    app.Services.GetRequiredService<EdgeImportScheduler>().SetScope(ownServerId, onvifAppId);
    app.Services.GetRequiredService<RoiTranscodeScheduler>().SetScope(roiAppId);
  });
}
else
{
  // No APP_ID means no pairing to resolve — a single FS instance owning everything.
  nodePairing.Publish(null);
  app.Services.GetRequiredService<LivenessSweeper>().SetScope(null);
  // No node either for edge import: the ONVIF service it would ask is the one next to this node's
  // cameras, and without a pairing there is none.
  app.Services.GetRequiredService<EdgeImportScheduler>().SetScope(null, null);
  // Without a pairing there is no node, and therefore no roi service that is *this* node's. The
  // pass stays off rather than guessing: handing a local path to whichever instance Dapr resolves
  // is how one node overwrites another's clip.
  app.Services.GetRequiredService<RoiTranscodeScheduler>().SetScope(null);
}

app.Run();

// This instance's node, and the services on it that only it may talk to. All come from the one
// place the pairing is declared (MEDIA_SERVER_PAIRS), so they cannot drift apart the way a second
// environment variable naming the ONVIF or ROI service would.
static async Task<(string ServerId, string OnvifAppId, string? RoiAppId)> ResolveOwnNodeAsync(
  CfgService.CfgServiceClient cfg, string fsAppId)
{
  while (true)
  {
    try
    {
      var resp = await cfg.ListMediaServersAsync(new Vms.Cfg.ListMediaServersRequest());
      var resolved = OwnNodePairing.Resolve(resp.Servers, fsAppId);
      if (resolved is { } pair)
        return pair;
      var match = OwnNodePairing.Find(resp.Servers, fsAppId);
      Console.Error.WriteLine(match is null
        ? $"VmsFs: no server paired with fs_id='{fsAppId}' in ListMediaServers — retrying"
        : $"VmsFs: server '{match.ServerId}' paired with fs_id='{fsAppId}' has no onvif_id in MEDIA_SERVER_PAIRS — retrying");
    }
    catch (Exception ex)
    {
      Console.Error.WriteLine($"VmsFs: ResolveOwnNode failed, retrying in 5s: {ex.Message}");
    }
    await Task.Delay(5_000);
  }
}

static long ParseOutboundBudget(string? raw)
{
  if (string.IsNullOrWhiteSpace(raw))
    return OutboundStorageDefaults.DefaultBudgetBytes;
  if (!long.TryParse(raw, out var value) || value <= 0)
    throw new InvalidOperationException(
      "Optional environment variable 'VMS_OUTBOUND_STORAGE_BUDGET_BYTES' must be a positive integer");
  return value;
}

static string Require(string name) =>
  Environment.GetEnvironmentVariable(name)
    ?? throw new InvalidOperationException($"Required environment variable '{name}' is not set");

static int RequirePort(string name) =>
  int.TryParse(Environment.GetEnvironmentVariable(name), out var p)
    ? p
    : throw new InvalidOperationException($"Required environment variable '{name}' must be a valid integer");
