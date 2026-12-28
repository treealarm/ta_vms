using System.Net;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection.Extensions;
using VmsBacnet.Bacnet;
using VmsIntegration.Contracts;
using VmsLog;

namespace VmsBacnet;

/// <summary>
/// Shared by Program and the tests: the same wiring, with a test able to pre-register the fake
/// CfgService and a fake panel client, and to shorten the intervals.
/// </summary>
public static class BacnetHost
{
  public const string IntegrationId = "bacnet";
  public const string Version = "0.1.0";

  public static WebApplication Build(
    string appId,
    int port,
    string cfgAppId,
    TimeSpan pollInterval,
    string? pubSubName = null,
    string? bacnetLocalIp = null,
    IntegrationInstanceConfig? instanceConfig = null,
    Action<WebApplicationBuilder>? configureBuilder = null,
    Action<IServiceCollection>? configureServices = null,
    Action<VmsIntegrationOptions>? configureIntegration = null)
  {
    if (pollInterval <= TimeSpan.Zero)
      throw new InvalidOperationException("The poll interval must be positive");

    var builder = WebApplication.CreateBuilder();
    configureBuilder?.Invoke(builder);

    builder.Services.AddGrpc();
    builder.Services.AddSingleton<PanelIntegrationService>();

    // A test registers its own client before this call; TryAdd keeps it.
    configureServices?.Invoke(builder.Services);

    builder.Services.TryAddSingleton<IBacnetPanelClient>(sp => new BacnetPanelClient(
      bacnetLocalIp,
      sp.GetRequiredService<ILogger<BacnetPanelClient>>()));

    // Before AddVmsIntegration: hosted services start in registration order, and the catalog must
    // be listening when the SDK's device source reports its first poll. The concrete registration
    // is what the poller and the contract service resolve.
    builder.Services.AddSingleton<PanelCatalog>();
    builder.Services.AddHostedService(sp => sp.GetRequiredService<PanelCatalog>());

    builder.Services.AddVmsIntegration(options =>
    {
      options.IntegrationId = IntegrationId;
      options.AppId = appId;
      options.CfgAppId = cfgAppId;
      options.Version = Version;
      options.ManifestPath = Path.Combine(AppContext.BaseDirectory, "manifest.yml");
      options.PubSubName = pubSubName ?? string.Empty;
      options.InstanceConfig = instanceConfig;
      options.DevicePollInterval = pollInterval;
      options.HeartbeatInterval = TimeSpan.FromSeconds(30);
      configureIntegration?.Invoke(options);
    });

    builder.Services.AddSingleton(sp => new PanelPoller(
      sp.GetRequiredService<PanelCatalog>(),
      sp.GetRequiredService<IBacnetPanelClient>(),
      sp.GetRequiredService<IDeviceStatePublisher>(),
      pollInterval,
      sp.GetRequiredService<ILogger<PanelPoller>>()));
    builder.Services.AddHostedService(sp => sp.GetRequiredService<PanelPoller>());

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
    app.MapGrpcService<PanelIntegrationService>();
    return app;
  }
}
