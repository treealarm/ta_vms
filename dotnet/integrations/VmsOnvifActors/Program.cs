using OnvifLib;
using VmsLog;
using VmsOnvifActors;
using web_srv.Types.Actors;

var builder = WebApplication.CreateBuilder(args);
builder.AddVmsLogging();

// Registered under a node-scoped type name so placement can only put a camera's actor on a host
// that shares its subnet — see CameraActorType.
var ownServerId = Environment.GetEnvironmentVariable("OWN_SERVER_ID")
  ?? throw new InvalidOperationException("Required environment variable 'OWN_SERVER_ID' is not set");
var actorTypeName = CameraActorType.For(ownServerId);

builder.Services.AddSingleton(new CameraActorDomain(ownServerId));
builder.Services.AddSingleton(TimeProvider.System);
var cfgAppId = Environment.GetEnvironmentVariable("DAPR_CFG_APP_ID");
if (!string.IsNullOrWhiteSpace(cfgAppId))
{
  var cfgClient = new Vms.Cfg.CfgService.CfgServiceClient(DaprInvocation.CreateInvoker(cfgAppId));
  builder.Services.AddSingleton<ICameraAssignmentAuthority>(
    new CfgCameraAssignmentAuthority(cfgClient));
}
else
{
  // A legacy single-node dev process without DAPR_CFG_APP_ID has no other node that could own
  // the camera; the actor still enforces its own domain id.
  builder.Services.AddSingleton<ICameraAssignmentAuthority>(new AllowAllCameraAssignmentAuthority());
}
// See VmsOnvif's Program.cs: OnvifLib under its own category, kept at Information by VmsLog.
builder.Services.AddSingleton<IOnvifLogger>(sp => new OnvifLoggerAdapter(
  sp.GetRequiredService<ILoggerFactory>().CreateLogger(VmsLogExtensions.OnvifLibCategory)));
builder.Services.AddActors(options =>
{
  options.Actors.RegisterActor<CameraActor>(actorTypeName, _ => { });
});

var httpPort = RequirePort("ONVIF_ACTORS_PORT");

static int RequirePort(string name) =>
  int.TryParse(Environment.GetEnvironmentVariable(name), out var p)
    ? p
    : throw new InvalidOperationException($"Required environment variable '{name}' must be a valid integer");

builder.WebHost.ConfigureKestrel(options =>
{
  options.ListenLocalhost(httpPort);
});

var app = builder.Build();
app.UseVmsDaprAppToken();
app.MapActorsHandlers();
app.Run();
 