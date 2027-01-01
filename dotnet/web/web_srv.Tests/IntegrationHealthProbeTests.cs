using Grpc.Core;
using Vms.Cfg;
using Vms.Integration;

namespace web_srv.Tests;

// The integration health aggregate: builtin is declared, not inferred; stale instances are not
// probed; a partial answer is degraded, and when every live instance fails the integration cannot
// serve, so it is unavailable rather than degraded.
public class IntegrationHealthProbeTests
{
  private const string IntegrationId = "bacnet";
  private const string AppA = "bacnet-a";
  private const string AppB = "bacnet-b";
  private const string DeviceId = "device-1";
  private const string AdapterDown = "adapter is down";
  private const string ConfigBroken = "config is broken";

  private sealed class FakeHealthClient(Dictionary<string, HealthResponse?> answers)
    : IAdapterHealthClient
  {
    public Task<HealthResponse> HealthAsync(string appId, CancellationToken ct, string? serverId = null)
    {
      if (!answers.TryGetValue(appId, out var response) || response is null)
        throw new RpcException(new Status(StatusCode.Unavailable, AdapterDown));
      return Task.FromResult(response);
    }
  }

  private static IntegrationHealthProbe Probe(
    params (string AppId, HealthResponse? Response)[] answers) =>
    new(null!, new FakeHealthClient(answers.ToDictionary(
      answer => answer.AppId, answer => answer.Response)));

  private static IntegrationSummary Summary(bool builtin = false) => new()
  {
    IntegrationId = IntegrationId,
    Builtin = builtin,
  };

  private static IntegrationInstance Instance(string appId, bool available = true) => new()
  {
    AppId = appId,
    Version = "1.0.0",
    Available = available,
  };

  private static HealthResponse Ok(uint activeDevices = 0) => new()
  {
    Ok = true,
    ActiveDevices = activeDevices,
  };

  [Fact]
  public async Task ABuiltinIntegrationIsNotProbed()
  {
    var health = await Probe().AggregateAsync(Summary(builtin: true), [Instance(AppA)]);

    Assert.Equal(IntegrationHealthProbe.Builtin, health.Status);
    Assert.Equal(0, health.Probed);
    Assert.Null(health.LastError);
  }

  [Fact]
  public async Task AnIntegrationWithoutLiveInstancesIsUnavailable()
  {
    var health = await Probe().AggregateAsync(
      Summary(), [Instance(AppA, available: false)]);

    Assert.Equal(IntegrationHealthProbe.Unavailable, health.Status);
    Assert.Equal(0, health.Probed);
  }

  [Fact]
  public async Task StaleInstancesAreNotProbed()
  {
    var health = await Probe((AppA, Ok())).AggregateAsync(
      Summary(), [Instance(AppA), Instance(AppB, available: false)]);

    Assert.Equal(IntegrationHealthProbe.Healthy, health.Status);
    Assert.Equal(1, health.Probed);
  }

  [Fact]
  public async Task AllLiveInstancesAnsweringOkAreHealthy()
  {
    var health = await Probe((AppA, Ok(activeDevices: 2)), (AppB, Ok(activeDevices: 3)))
      .AggregateAsync(Summary(), [Instance(AppA), Instance(AppB)]);

    Assert.Equal(IntegrationHealthProbe.Healthy, health.Status);
    Assert.Equal(2, health.Probed);
    Assert.Equal(0, health.Failed);
    Assert.Equal(5, health.ActiveDevices);
  }

  [Fact]
  public async Task OneFailingInstanceIsDegraded()
  {
    var health = await Probe((AppA, Ok()), (AppB, null))
      .AggregateAsync(Summary(), [Instance(AppA), Instance(AppB)]);

    Assert.Equal(IntegrationHealthProbe.Degraded, health.Status);
    Assert.Equal(1, health.Failed);
    Assert.Equal(AdapterDown, health.LastError);
  }

  [Fact]
  public async Task EveryLiveInstanceFailingIsUnavailable()
  {
    var health = await Probe((AppA, null), (AppB, null))
      .AggregateAsync(Summary(), [Instance(AppA), Instance(AppB)]);

    Assert.Equal(IntegrationHealthProbe.Unavailable, health.Status);
    Assert.Equal(2, health.Failed);
  }

  [Fact]
  public async Task AnInstanceReportingNotOkCountsAsFailed()
  {
    var health = await Probe(
        (AppA, Ok()),
        (AppB, new HealthResponse { Ok = false, LastError = ConfigBroken }))
      .AggregateAsync(Summary(), [Instance(AppA), Instance(AppB)]);

    Assert.Equal(IntegrationHealthProbe.Degraded, health.Status);
    Assert.Equal(ConfigBroken, health.LastError);
  }

  [Fact]
  public async Task InvalidConfigsAreCarriedThrough()
  {
    var response = Ok();
    response.InvalidConfigs.Add(new InvalidDeviceConfig
    {
      DeviceId = DeviceId,
      Errors =
      {
        new ConfigError { Field = "host", Code = "required", Message = "host is required" },
      },
    });

    var health = await Probe((AppA, response))
      .AggregateAsync(Summary(), [Instance(AppA)]);

    var invalid = Assert.Single(health.InvalidConfigs);
    Assert.Equal(DeviceId, invalid.DeviceId);
    var error = Assert.Single(invalid.Errors);
    Assert.Equal("host", error.Field);
    Assert.Equal("required", error.Code);
    Assert.Equal("host is required", error.Message);
  }
}
