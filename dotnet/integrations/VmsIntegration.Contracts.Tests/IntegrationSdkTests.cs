using Dapr.Client;
using Dapr.Messaging.PublishSubscribe;
using Grpc.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using VmsIntegration.Manifest;
using VmsIntegration.Testing;

namespace VmsIntegration.Contracts.Tests;

public class IntegrationSdkTests
{
  private const string IntegrationId = "test";
  private const string AppId = "vmstestsensor";
  private const string Version = "0.1.0";

  [Fact]
  public async Task YamlAndJsonOfTheSameManifestCanonicaliseAlike()
  {
    var yamlPath = WriteTemp(".yml", SensorYaml);
    var jsonPath = WriteTemp(".json", SensorJson);

    try
    {
      var loader = new IntegrationManifestLoader();
      var fromYaml = loader.LoadYaml(yamlPath);
      var fromJson = loader.LoadJson(jsonPath);

      Assert.Equal(
        IntegrationManifestLoader.ToCanonicalJson(fromYaml),
        IntegrationManifestLoader.ToCanonicalJson(fromJson));
    }
    finally
    {
      File.Delete(yamlPath);
      File.Delete(jsonPath);
    }
  }

  [Fact]
  public void AnUnknownYamlKeyIsRejectedLocally()
  {
    var path = WriteTemp(".yml", SensorYaml + "\nunexpected: true\n");

    try
    {
      var loader = new IntegrationManifestLoader();
      var error = Assert.Throws<ManifestValidationException>(() => loader.LoadYaml(path));
      Assert.NotEmpty(error.Errors);
    }
    finally
    {
      File.Delete(path);
    }
  }

  [Fact]
  public async Task RegistrationOnlyRegistersAndHeartbeatsWithoutPubSubOrDevicePolling()
  {
    using var cfg = FakeCfgHost.Start();
    var path = WriteTemp(".yml", SensorYaml);

    try
    {
      using var host = BuildHost(cfg, path, registrationOnly: true);
      await host.StartAsync();

      await UntilAsync(() => cfg.Service.Registrations.Count >= 1);
      await UntilAsync(() => cfg.Service.Heartbeats.Count >= 2);

      Assert.Null(host.Services.GetService<IntegrationDeviceSource>());
      Assert.Null(host.Services.GetService<IDeviceStatePublisher>());
      Assert.Null(host.Services.GetService<DaprPublishSubscribeClient>());
      Assert.Null(host.Services.GetService<DaprClient>());
      Assert.Equal(0, cfg.Service.ListDevicesCalls);

      await host.StopAsync();
    }
    finally
    {
      File.Delete(path);
    }
  }

  [Fact]
  public async Task RegistrationCarriesTheInstanceVersionAndHeartbeatsFollow()
  {
    using var cfg = FakeCfgHost.Start();
    var path = WriteTemp(".yml", SensorYaml);

    try
    {
      using var host = BuildHost(cfg, path);
      await host.StartAsync();

      await UntilAsync(() => cfg.Service.Registrations.Count >= 1);

      var request = Assert.Single(cfg.Service.Registrations);
      Assert.Equal(IntegrationId, request.IntegrationId);
      Assert.Equal(AppId, request.AppId);
      Assert.Equal(Version, request.Version);
      Assert.Equal(1u, request.ApiVersion);

      await UntilAsync(() => cfg.Service.Heartbeats.Count >= 2);
      Assert.All(cfg.Service.Heartbeats, heartbeat =>
      {
        Assert.Equal(IntegrationId, heartbeat.IntegrationId);
        Assert.Equal(AppId, heartbeat.AppId);
      });

      await host.StopAsync();
    }
    finally
    {
      File.Delete(path);
    }
  }

  [Theory]
  [InlineData(StatusCode.Unavailable)]
  // Dapr answers a target app id it cannot resolve with Unknown or Internal; an adapter that
  // starts before VmsCfg must keep trying rather than stop.
  [InlineData(StatusCode.Unknown)]
  [InlineData(StatusCode.Internal)]
  [InlineData(StatusCode.Aborted)]
  // A Node whose slice does not place this instance yet answers NotFound; it is not fatal.
  [InlineData(StatusCode.NotFound)]
  public async Task ARegistryThatCannotBeReachedIsRetried(StatusCode failure)
  {
    using var cfg = FakeCfgHost.Start();
    cfg.Service.RegistrationFailures.Enqueue(failure);
    var path = WriteTemp(".yml", SensorYaml);

    try
    {
      using var host = BuildHost(cfg, path);
      await host.StartAsync();

      await UntilAsync(() => cfg.Service.Registrations.Count >= 2);

      await host.StopAsync();
    }
    finally
    {
      File.Delete(path);
    }
  }

  [Fact]
  public async Task AHeartbeatNotFoundRegistersTheInstanceAgain()
  {
    using var cfg = FakeCfgHost.Start();
    var path = WriteTemp(".yml", SensorYaml);

    try
    {
      using var host = BuildHost(cfg, path);
      await host.StartAsync();

      await UntilAsync(() => cfg.Service.Registrations.Count >= 1);
      await UntilAsync(() => cfg.Service.Heartbeats.Count >= 1);

      var before = cfg.Service.Registrations.Count;
      cfg.Service.HeartbeatFailures.Enqueue(StatusCode.NotFound);

      await UntilAsync(() => cfg.Service.Registrations.Count > before);

      await host.StopAsync();
    }
    finally
    {
      File.Delete(path);
    }
  }

  [Fact]
  public async Task ARefusedRegistrationStopsTheHostWithExitCodeOne()
  {
    using var cfg = FakeCfgHost.Start();
    cfg.Service.RegistrationFailures.Enqueue(StatusCode.InvalidArgument);
    var path = WriteTemp(".yml", SensorYaml);

    var previousExitCode = Environment.ExitCode;
    Environment.ExitCode = 0;

    try
    {
      using var host = BuildHost(cfg, path);
      await host.StartAsync();

      await UntilAsync(() => Environment.ExitCode == 1);
      await host.WaitForShutdownAsync().WaitAsync(TimeSpan.FromSeconds(5));

      // A refused manifest is not retried: one attempt, then the adapter is gone.
      Assert.Single(cfg.Service.Registrations);
    }
    finally
    {
      Environment.ExitCode = previousExitCode;
      File.Delete(path);
    }
  }

  private static IHost BuildHost(FakeCfgHost cfg, string manifestPath, bool registrationOnly = false) =>
    new HostBuilder()
      .ConfigureServices(services =>
      {
        // Registered before the SDK call, so TryAddSingleton keeps it.
        services.AddSingleton(cfg.Client);
        void Configure(VmsIntegrationOptions options)
        {
          options.IntegrationId = IntegrationId;
          options.AppId = AppId;
          options.CfgAppId = "vmscfg";
          options.Version = Version;
          options.ManifestPath = manifestPath;
          options.RegistrationRetryInterval = TimeSpan.FromMilliseconds(20);
          options.HeartbeatInterval = TimeSpan.FromMilliseconds(50);
        }

        if (registrationOnly)
          services.AddVmsIntegrationRegistration(Configure);
        else
          services.AddVmsIntegration(Configure);
      })
      .Build();

  private static async Task UntilAsync(Func<bool> condition, int timeoutMilliseconds = 10_000)
  {
    var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMilliseconds);
    while (!condition())
    {
      if (DateTime.UtcNow > deadline)
      {
        throw new TimeoutException("the expected condition was not reached in time");
      }

      await Task.Delay(20);
    }
  }

  private static string WriteTemp(string extension, string content)
  {
    var path = Path.Combine(
      Path.GetTempPath(), $"vms-integration-{Guid.NewGuid():N}{extension}");
    File.WriteAllText(path, content);
    return path;
  }

  private const string SensorYaml = """
    integration:
      id: test
      api_version: 1

    kinds:
      - kind: test_sensor
        title_key: deviceKind.testSensor
        container: root
        connection_loss_state: OFFLINE
        identity:
          rule: server
        config:
          - name: label
            type: string
            required: true
          - name: threshold
            type: integer
            default_value: '10'
            min: '0'
            max: '1000'
        features: [telemetry]
        capabilities:
          - id: discovery
            version: 1
        states:
          - code: TEST_SENSOR_OPEN
            class: warning
        object_types:
          - kind: probe
            title_key: deviceObject.probe
        commands:
          - id: ping
            title_key: command.ping
            idempotent: true
    """;

  private const string SensorJson = """
    {
      "integration": { "id": "test", "api_version": 1 },
      "kinds": [
        {
          "kind": "test_sensor",
          "title_key": "deviceKind.testSensor",
          "container": "root",
          "connection_loss_state": "OFFLINE",
          "identity": { "rule": "server" },
          "config": [
            { "name": "label", "type": "string", "required": true },
            { "name": "threshold", "type": "integer", "default_value": "10",
              "min": "0", "max": "1000" }
          ],
          "features": ["telemetry"],
          "capabilities": [{ "id": "discovery", "version": 1 }],
          "states": [{ "code": "TEST_SENSOR_OPEN", "class": "warning" }],
          "object_types": [{ "kind": "probe", "title_key": "deviceObject.probe" }],
          "commands": [{ "id": "ping", "title_key": "command.ping", "idempotent": true }]
        }
      ]
    }
    """;
}
