using Grpc.Core;
using VmsIntegration.Contracts;
using VmsIntegration.Testing;

namespace VmsIntegration.Contracts.Tests;

// Reading the instance definition before the workers start. The values arrive with the manifest's
// defaults applied; a missing definition is the external-launch case, and a transport failure is
// retried rather than mistaken for one.
public class InstanceConfigSdkTests
{
  private const string AppId = "vmstestsensor";
  private const string LocalIp = "local_ip";
  private const string PollInterval = "poll_interval_seconds";
  private const long PollIntervalValue = 10;

  private static readonly TimeSpan RetryInterval = TimeSpan.FromMilliseconds(10);

  [Fact]
  public async Task TheDefinitionIsReturnedWithItsDefaults()
  {
    using var cfg = FakeCfgHost.Start();
    cfg.Service.InstanceConfigs[AppId] = $$"""
      { "{{LocalIp}}": "10.0.0.1", "{{PollInterval}}": {{PollIntervalValue}} }
      """;

    var config = await Loader(cfg).LoadAsync(AppId);

    Assert.True(config.Found);
    Assert.Equal("10.0.0.1", config.GetString(LocalIp));
    Assert.Equal(PollIntervalValue, config.GetInteger(PollInterval));
    Assert.Null(config.GetString("not_declared"));
  }

  [Fact]
  public async Task AMissingDefinitionIsTheExternalLaunch()
  {
    using var cfg = FakeCfgHost.Start();

    var config = await Loader(cfg).LoadAsync(AppId);

    Assert.False(config.Found);
    Assert.Empty(config.Values);
  }

  [Theory]
  [InlineData(StatusCode.Unavailable)]
  [InlineData(StatusCode.Internal)]
  public async Task ATransportFailureIsRetried(StatusCode failure)
  {
    using var cfg = FakeCfgHost.Start();
    cfg.Service.InstanceConfigFailures.Enqueue(failure);
    cfg.Service.InstanceConfigs[AppId] =
      $$"""{ "{{PollInterval}}": {{PollIntervalValue}} }""";

    var config = await Loader(cfg).LoadAsync(AppId);

    Assert.True(config.Found);
    Assert.Equal(PollIntervalValue, config.GetInteger(PollInterval));
  }

  [Fact]
  public async Task AMissingIntegerIsALoudError()
  {
    using var cfg = FakeCfgHost.Start();
    cfg.Service.InstanceConfigs[AppId] = "{}";

    var config = await Loader(cfg).LoadAsync(AppId);

    Assert.Throws<InvalidOperationException>(() => config.GetInteger(PollInterval));
  }

  private static IntegrationInstanceConfigLoader Loader(FakeCfgHost cfg) =>
    new(cfg.Client, RetryInterval);
}
