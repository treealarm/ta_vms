using Grpc.Core;
using Microsoft.Extensions.DependencyInjection;
using Vms.Integration;
using VmsBacnet.Bacnet;
using VmsIntegration.Testing;

namespace VmsBacnet.Tests;

// A Node starts its adapters without Site: the local VmsCfg may be unprovisioned or its sidecar
// may be unreachable. The adapter must stay alive, keep retrying registration and serve Health.
public sealed class VmsBacnetOfflineTests
{
  private const string AdapterAppId = "vmsbacnet";
  private const string CfgAppId = "vmscfg";
  private const int RetriedRegistrations = 3;
  private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(100);
  private static readonly TimeSpan RetryInterval = TimeSpan.FromMilliseconds(20);

  [Theory]
  [InlineData(StatusCode.Unavailable)]
  [InlineData(StatusCode.Internal)]
  [InlineData(StatusCode.NotFound)]
  public async Task TheAdapterStaysUpWhileTheRegistryIsUnavailable(StatusCode failure)
  {
    using var cfg = FakeCfgHost.Start();
    cfg.Service.RegistrationUnavailable = failure;
    var app = BacnetHost.Build(
      AdapterAppId,
      0,
      CfgAppId,
      PollInterval,
      configureServices: services =>
      {
        services.AddSingleton(cfg.Client);
        services.AddSingleton<IBacnetPanelClient>(new FakePanelClient());
      },
      configureIntegration: options =>
      {
        options.HeartbeatInterval = TimeSpan.FromMilliseconds(100);
        options.RegistrationRetryInterval = RetryInterval;
      });

    await using var adapter = await AdapterUnderTest.StartAsync(app);
    await UntilAsync(() => cfg.Service.Registrations.Count >= RetriedRegistrations);

    var health = await adapter.Client.HealthAsync(new HealthRequest());
    Assert.False(string.IsNullOrEmpty(health.Version));
  }

  private static async Task UntilAsync(Func<bool> condition, int timeoutMilliseconds = 10_000)
  {
    var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMilliseconds);
    while (!condition())
    {
      if (DateTime.UtcNow > deadline)
        throw new TimeoutException("the expected condition was not reached in time");
      await Task.Delay(20);
    }
  }
}
