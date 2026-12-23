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
builder.Services.AddHostedService<CameraConfigSubscriber>();
builder.Services.AddSingleton<ClipRemover>();
builder.Services.AddSingleton<ClipCleaner>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<ClipCleaner>());
builder.Services.AddSingleton<StorageSpaceCleaner>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<StorageSpaceCleaner>());
builder.Services.AddSingleton<AlarmRecordingService>();
builder.Services.AddSingleton<IRetentionEventNotifier, DaprRetentionEventNotifier>();
var postgresConnStr = BuildPostgresConnectionString();
builder.Services.AddSingleton(_ => NpgsqlDataSource.Create(postgresConnStr));
builder.Services.AddDbContextFactory<ClipsDbContext>(options =>
  options.UseNpgsql(postgresConnStr));
builder.Services.AddSingleton(_ =>
  new CfgService.CfgServiceClient(DaprClient.CreateInvocationInvoker(cfgAppId)));
builder.Services.AddSingleton(_ =>
  new StorageService.StorageServiceClient(DaprClient.CreateInvocationInvoker(cfgAppId)));
builder.Services.AddSingleton<CameraConfigCache>();
builder.Services.AddSingleton<CameraSetupCache>();
builder.Services.AddSingleton<StorageListCache>();
builder.Services.AddSingleton<CameraStorageCache>();
builder.Services.AddHostedService<CameraStorageSubscriber>();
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
builder.Services.AddSingleton<RoiTranscodeScheduler>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<RoiTranscodeScheduler>());
builder.Services.AddHostedService<EdgeExportCleaner>();
builder.Services.AddSingleton<FsServiceImpl>();

builder.WebHost.ConfigureKestrel(options =>
{
  options.ListenLocalhost(grpcPort, lo => lo.Protocols = HttpProtocols.Http2);
});

var app = builder.Build();
await app.Services.GetRequiredService<VmsDbMigrator>().MigrateAsync();

app.MapGrpcService<FsServiceImpl>();

// Resolve own paired server_id from VmsCfg in the background so startup is not blocked.
if (!string.IsNullOrWhiteSpace(ownAppId))
{
  var cfg = app.Services.GetRequiredService<CfgService.CfgServiceClient>();
  var clipCleaner = app.Services.GetRequiredService<ClipCleaner>();
  var storageSpaceCleaner = app.Services.GetRequiredService<StorageSpaceCleaner>();
  _ = Task.Run(async () =>
  {
    var (ownServerId, onvifAppId, roiAppId) = await ResolveOwnNodeAsync(cfg, ownAppId);
    clipCleaner.OwnServerId = ownServerId;
    // Both VmsFs instances share one ta_fs database, so every background service must scope itself
    // to its own node or they would fight over each other's cameras.
    storageSpaceCleaner.SetScope(ownServerId);
    app.Services.GetRequiredService<LivenessSweeper>().SetScope(ownServerId);
    app.Services.GetRequiredService<EdgeImportScheduler>().SetScope(ownServerId, onvifAppId);
    app.Services.GetRequiredService<RoiTranscodeScheduler>().SetScope(ownServerId, roiAppId);
  });
}
else
{
  // No APP_ID means no pairing to resolve — a single FS instance owning everything.
  app.Services.GetRequiredService<StorageSpaceCleaner>().SetScope(null);
  app.Services.GetRequiredService<LivenessSweeper>().SetScope(null);
  // No node either for edge import: the ONVIF service it would ask is the one next to this node's
  // cameras, and without a pairing there is none.
  app.Services.GetRequiredService<EdgeImportScheduler>().SetScope(null, null);
  // Without a pairing there is no node, and therefore no roi service that is *this* node's. The
  // pass stays off rather than guessing: handing a local path to whichever instance Dapr resolves
  // is how one node overwrites another's clip.
  app.Services.GetRequiredService<RoiTranscodeScheduler>().SetScope(null, null);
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
      var match = resp.Servers.FirstOrDefault(s =>
        string.Equals(s.FsId, fsAppId, StringComparison.OrdinalIgnoreCase));
      if (match is not null && !string.IsNullOrWhiteSpace(match.OnvifId))
        return (match.ServerId, match.OnvifId, string.IsNullOrWhiteSpace(match.RoiId) ? null : match.RoiId);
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

static string Require(string name) =>
  Environment.GetEnvironmentVariable(name)
    ?? throw new InvalidOperationException($"Required environment variable '{name}' is not set");

static int RequirePort(string name) =>
  int.TryParse(Environment.GetEnvironmentVariable(name), out var p)
    ? p
    : throw new InvalidOperationException($"Required environment variable '{name}' must be a valid integer");

static string BuildPostgresConnectionString()
{
  var dsn = Environment.GetEnvironmentVariable("VMS_FS_POSTGRES_DSN")
    ?? Environment.GetEnvironmentVariable("POSTGRES_DSN");
  if (!string.IsNullOrWhiteSpace(dsn))
    return dsn;

  return $"Host={Require("POSTGRES_HOST")};Port={Require("POSTGRES_PORT")};" +
    $"Database={Require("POSTGRES_FS_DB")};Username={Require("POSTGRES_USER")};" +
    $"Password={Require("POSTGRES_PASSWORD")}";
}
