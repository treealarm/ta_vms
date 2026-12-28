using System.Net;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection.Extensions;
using VmsIntegration.Contracts;
using VmsLog;

namespace Company.Integration;

// Shared by Program and the tests: the same wiring, with the tests able to pre-register their fake
// CfgService and a fake TimeProvider, and to shorten the SDK intervals.
public static class IntegrationHost
{
  public const string IntegrationId = "__INTEGRATION__";
  public const string Kind = "__KIND__";
  public const string Version = "0.1.0";

  public static WebApplication Build(
    string appId,
    int port,
    string cfgAppId,
    string? pubSubName = null,
    Action<IServiceCollection>? configureServices = null,
    Action<VmsIntegrationOptions>? configureIntegration = null)
  {
    var builder = WebApplication.CreateBuilder();
    builder.Services.AddGrpc();

    builder.Services.AddSingleton<SampleDeviceRegistry>();
    builder.Services.AddSingleton<IntegrationService>();

    // Tests register their own clock before this call and keep it; production gets the system one.
    builder.Services.TryAddSingleton(TimeProvider.System);

    configureServices?.Invoke(builder.Services);

    // Registered before the SDK's device source: hosted services start in registration order, and
    // the poller must be listening when the source reports its first poll.
    builder.Services.AddHostedService<SamplePoller>();

    builder.Services.AddVmsIntegration(options =>
    {
      options.IntegrationId = IntegrationId;
      options.AppId = appId;
      options.CfgAppId = cfgAppId;
      options.Version = Version;
      options.ManifestPath = Path.Combine(AppContext.BaseDirectory, "manifest.yml");
      options.PubSubName = pubSubName ?? string.Empty;
      configureIntegration?.Invoke(options);
    });

    builder.WebHost.ConfigureKestrel(kestrel =>
    {
      // ListenLocalhost refuses a dynamic port; the tests need one so parallel classes do not
      // collide.
      if (port == 0)
      {
        kestrel.Listen(IPAddress.Loopback, 0, listen => listen.Protocols = HttpProtocols.Http2);
      }
      else
      {
        kestrel.ListenLocalhost(port, listen => listen.Protocols = HttpProtocols.Http2);
      }
    });

    var app = builder.Build();
    app.UseVmsDaprAppToken();
    app.MapGrpcService<IntegrationService>();
    return app;
  }
}
