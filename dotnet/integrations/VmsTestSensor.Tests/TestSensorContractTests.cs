using Microsoft.Extensions.DependencyInjection;
using VmsIntegration.Testing;

namespace VmsTestSensor.Tests;

public sealed class TestSensorContractTests : AdapterContractTests
{
  private const string SensorAppId = "vmstestsensor";

  protected override string IntegrationId => TestSensorHost.IntegrationId;
  protected override string AppId => SensorAppId;

  protected override async Task<AdapterUnderTest> StartAdapterAsync(FakeCfgHost cfg)
  {
    var app = TestSensorHost.Build(
      SensorAppId,
      // A dynamic port keeps parallel test classes from colliding; the client reads it back.
      0,
      "vmscfg",
      services => services.AddSingleton(cfg.Client),
      options =>
      {
        options.HeartbeatInterval = TimeSpan.FromMilliseconds(100);
        options.RegistrationRetryInterval = TimeSpan.FromMilliseconds(20);
      });

    return await AdapterUnderTest.StartAsync(app);
  }
}
