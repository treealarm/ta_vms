using Microsoft.Extensions.DependencyInjection;
using VmsIntegration.Testing;

namespace Company.Integration.Tests;

// The contract-wide shape every adapter must keep. The tests below this class check this
// adapter's own sample behaviour.
public sealed class ContractTests : AdapterContractTests
{
  private const string AdapterAppId = "__INTEGRATION__-integration";

  protected override string IntegrationId => IntegrationHost.IntegrationId;
  protected override string AppId => AdapterAppId;

  protected override async Task<AdapterUnderTest> StartAdapterAsync(FakeCfgHost cfg)
  {
    var app = IntegrationHost.Build(
      AdapterAppId,
      // A dynamic port keeps parallel test classes from colliding; the client reads it back.
      0,
      "vmscfg",
      configureServices: services => services.AddSingleton(cfg.Client),
      configureIntegration: options =>
      {
        options.HeartbeatInterval = TimeSpan.FromMilliseconds(100);
        options.RegistrationRetryInterval = TimeSpan.FromMilliseconds(20);
      });

    return await AdapterUnderTest.StartAsync(app);
  }
}
