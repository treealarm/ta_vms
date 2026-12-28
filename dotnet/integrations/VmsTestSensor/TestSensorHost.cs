using System.Net;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using VmsIntegration.Contracts;
using VmsLog;

namespace VmsTestSensor;

// Shared by Program and the tests: the same wiring, with the test able to pre-register its fake
// CfgService and shorten the heartbeat interval.
public static class TestSensorHost
{
  public const string IntegrationId = "test";
  public const string Kind = "test_sensor";
  public const string Version = "0.1.0";

  public static WebApplication Build(
    string appId,
    int port,
    string cfgAppId,
    Action<IServiceCollection>? configureServices = null,
    Action<VmsIntegrationOptions>? configureIntegration = null,
    string? pubSubName = null)
  {
    var builder = WebApplication.CreateBuilder();
    builder.Services.AddGrpc();
    builder.Services.AddSingleton<TestSensorService>();

    // Before AddVmsIntegration: its TryAddSingleton must find a client already registered by a
    // test and keep it.
    configureServices?.Invoke(builder.Services);

    // Registered before the SDK's device source: hosted services start in registration order, and
    // the runtime must be listening when the source's first poll reports.
    builder.Services.AddHostedService<TestSensorRuntime>();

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
    app.MapGrpcService<TestSensorService>();
    return app;
  }
}
