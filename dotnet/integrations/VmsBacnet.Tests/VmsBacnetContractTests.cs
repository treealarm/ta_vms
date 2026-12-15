using Microsoft.Extensions.DependencyInjection;
using VmsBacnet.Bacnet;
using VmsIntegration.Testing;

namespace VmsBacnet.Tests;

public sealed class VmsBacnetContractTests : AdapterContractTests
{
  private const string AdapterAppId = "vmsbacnet";

  protected override string IntegrationId => BacnetHost.IntegrationId;
  protected override string AppId => AdapterAppId;

  protected override async Task<AdapterUnderTest> StartAdapterAsync(FakeCfgHost cfg)
  {
    var app = BacnetHost.Build(
      AdapterAppId,
      // A dynamic port keeps parallel test classes from colliding; the client reads it back.
      0,
      "vmscfg",
      pollInterval: TimeSpan.FromMilliseconds(100),
      configureServices: services =>
      {
        services.AddSingleton(cfg.Client);
        // No UDP stack in the test: no device is configured, and probing a bogus id must not
        // reach the network.
        services.AddSingleton<IBacnetPanelClient>(new FakePanelClient());
      },
      configureIntegration: options =>
      {
        options.HeartbeatInterval = TimeSpan.FromMilliseconds(100);
        options.RegistrationRetryInterval = TimeSpan.FromMilliseconds(20);
      });

    return await AdapterUnderTest.StartAsync(app);
  }
}
