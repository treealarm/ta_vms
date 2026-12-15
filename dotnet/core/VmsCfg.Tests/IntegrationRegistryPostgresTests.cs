using Grpc.Core;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Vms.Cfg;
using VmsDb;
using VmsIntegration.Manifest;

namespace VmsCfg.Tests;

// The registry has two levels: one manifest per integration, one row per instance (a Dapr
// address). These tests run against a migrated scratch database and state the situations the
// contract has to survive: a repeated registration, a second instance, a stale instance, and the
// built-in camera being replaced by the first live adapter.
[Collection("VmsCfgPostgres")]
public class IntegrationRegistryPostgresTests
{
  private static readonly string? Dsn = Environment.GetEnvironmentVariable("VMS_CFG_TEST_DSN");

  private const string VersionOne = "0.1.0";
  private const string VersionTwo = "0.2.0";
  private const string SensorApp = "vmstestsensor";

  [Fact]
  public async Task ARepeatedRegistrationKeepsOneRowAndRegistrationMayChangeTheVersion()
  {
    if (Skip()) return;
    var fixture = await CreateAsync();
    await using var source = fixture.Source;

    var integrationId = NewIntegrationId();
    var manifest = SensorManifest(integrationId);

    await RegisterAsync(fixture, Request(integrationId, SensorApp, manifest));
    await RegisterAsync(fixture, Request(integrationId, SensorApp, manifest, VersionTwo));

    var instance = Assert.Single(await InstancesAsync(fixture, integrationId));
    Assert.Equal(VersionTwo, instance.Version);
    Assert.Equal(1, await ManifestCountAsync(fixture, integrationId));

    await HeartbeatAsync(fixture, integrationId, SensorApp);

    instance = Assert.Single(await InstancesAsync(fixture, integrationId));
    Assert.Equal(VersionTwo, instance.Version);
  }

  [Fact]
  public async Task ASecondAppIdIsAnotherInstanceOfTheSameManifest()
  {
    if (Skip()) return;
    var fixture = await CreateAsync();
    await using var source = fixture.Source;

    var integrationId = NewIntegrationId();
    var manifest = SensorManifest(integrationId);

    await RegisterAsync(fixture, Request(integrationId, "vmstestsensor-a", manifest));
    await RegisterAsync(fixture, Request(integrationId, "vmstestsensor-b", manifest));

    Assert.Equal(2, (await InstancesAsync(fixture, integrationId)).Count);
  }

  [Fact]
  public async Task ADifferentManifestForTheSameIntegrationIsRefused()
  {
    if (Skip()) return;
    var fixture = await CreateAsync();
    await using var source = fixture.Source;

    var integrationId = NewIntegrationId();
    await RegisterAsync(fixture, Request(
      integrationId, "vmstestsensor-a", SensorManifest(integrationId, titleKey: "deviceKind.first")));

    await Rejects(StatusCode.FailedPrecondition, () => RegisterAsync(fixture, Request(
      integrationId, "vmstestsensor-b", SensorManifest(integrationId, titleKey: "deviceKind.second"))));
  }

  [Fact]
  public async Task AnUnsupportedManifestApiVersionIsRefused()
  {
    if (Skip()) return;
    var fixture = await CreateAsync();
    await using var source = fixture.Source;

    var integrationId = NewIntegrationId();

    await Rejects(StatusCode.InvalidArgument, () => RegisterAsync(fixture, Request(
      integrationId, SensorApp, SensorManifest(integrationId, apiVersion: 2))));
  }

  [Fact]
  public async Task TypedStorageIsRefusedForAkindTheCoreDoesNotOwn()
  {
    if (Skip()) return;
    var fixture = await CreateAsync();
    await using var source = fixture.Source;

    var integrationId = NewIntegrationId();
    var manifest = SensorManifest(integrationId)
      .Replace("\"config_storage\": \"generic\"", "\"config_storage\": \"typed\"");

    await Rejects(StatusCode.InvalidArgument, () =>
      RegisterAsync(fixture, Request(integrationId, SensorApp, manifest)));
  }

  [Fact]
  public async Task AStateCodeKeepsOneClassAcrossIntegrations()
  {
    if (Skip()) return;
    var fixture = await CreateAsync();
    await using var source = fixture.Source;

    var stateCode = "SHARED_" + Guid.NewGuid().ToString("N").ToUpperInvariant();
    var firstId = NewIntegrationId();
    var secondId = NewIntegrationId();

    await RegisterAsync(fixture, Request(
      firstId, NewAppId(), SensorManifest(firstId, stateCode: stateCode, stateClass: "warning")));

    await Rejects(StatusCode.FailedPrecondition, () => RegisterAsync(fixture, Request(
      secondId, NewAppId(), SensorManifest(secondId, stateCode: stateCode, stateClass: "alarm"))));
  }

  [Fact]
  public async Task AHeartbeatOfAnUnknownInstanceIsNotFound()
  {
    if (Skip()) return;
    var fixture = await CreateAsync();
    await using var source = fixture.Source;

    await Rejects(StatusCode.NotFound, () =>
      HeartbeatAsync(fixture, NewIntegrationId(), SensorApp));
  }

  [Fact]
  public async Task AvailabilityIsAggregatedFromFreshInstances()
  {
    if (Skip()) return;
    var fixture = await CreateAsync();
    await using var source = fixture.Source;

    var integrationId = NewIntegrationId();
    await RegisterAsync(fixture, Request(integrationId, SensorApp, SensorManifest(integrationId)));

    var summary = await SummaryAsync(fixture, integrationId);
    Assert.True(summary.Available);
    Assert.False(summary.Builtin);
    Assert.Equal(1u, summary.Instances);
    Assert.Equal(1u, summary.AvailableInstances);
    Assert.NotNull(summary.LastSeenAt);

    await MakeStaleAsync(fixture, integrationId);

    summary = await SummaryAsync(fixture, integrationId);
    Assert.False(summary.Available);
    Assert.Equal(1u, summary.Instances);
    Assert.Equal(0u, summary.AvailableInstances);

    await HeartbeatAsync(fixture, integrationId, SensorApp);

    summary = await SummaryAsync(fixture, integrationId);
    Assert.True(summary.Available);
    Assert.Equal(1u, summary.AvailableInstances);
  }

  [Fact]
  public async Task ARouteNeedsADeviceOnceThereIsMoreThanOneInstance()
  {
    if (Skip()) return;
    var fixture = await CreateAsync();
    await using var source = fixture.Source;

    var integrationId = NewIntegrationId();
    var manifest = SensorManifest(integrationId);
    await RegisterAsync(fixture, Request(integrationId, "vmstestsensor-a", manifest));

    var route = await fixture.Registry.ResolveRouteAsync(
      integrationId, string.Empty, CancellationToken.None);
    Assert.Equal("vmstestsensor-a", route.AppId);
    Assert.True(route.Available);

    await RegisterAsync(fixture, Request(integrationId, "vmstestsensor-b", manifest));

    await Rejects(StatusCode.FailedPrecondition, () =>
      fixture.Registry.ResolveRouteAsync(integrationId, string.Empty, CancellationToken.None));
    await Rejects(StatusCode.NotFound, () =>
      fixture.Registry.ResolveRouteAsync(integrationId, "camera-1", CancellationToken.None));
    await Rejects(StatusCode.NotFound, () =>
      fixture.Registry.ResolveRouteAsync(NewIntegrationId(), string.Empty, CancellationToken.None));
  }

  [Fact]
  public async Task KindsAreListedWithTheirFullDescriptorAndCanBeFiltered()
  {
    if (Skip()) return;
    var fixture = await CreateAsync();
    await using var source = fixture.Source;

    await fixture.Registry.EnsureBuiltinAsync(CancellationToken.None);

    var integrationId = NewIntegrationId();
    await RegisterAsync(fixture, Request(integrationId, SensorApp, SensorManifest(integrationId)));

    var filtered = await fixture.Registry.ListKindsAsync(integrationId, CancellationToken.None);
    var kind = Assert.Single(filtered.Kinds);
    Assert.Equal("test_sensor", kind.Kind);
    Assert.Equal(integrationId, kind.Integration);
    Assert.Equal("OFFLINE", kind.ConnectionLossState);
    Assert.NotEmpty(kind.Fields);
    Assert.NotEmpty(kind.Capabilities);
    Assert.NotEmpty(kind.States);
    Assert.NotEmpty(kind.ObjectTypes);
    Assert.NotEmpty(kind.Commands);

    var all = await fixture.Registry.ListKindsAsync(string.Empty, CancellationToken.None);
    Assert.Contains(all.Kinds, k => k.Integration == "onvif" && k.Kind == "camera");
    Assert.Contains(all.Kinds, k => k.Integration == integrationId && k.Kind == "test_sensor");
  }

  [Fact]
  public async Task AnUnknownCapabilityDoesNotBreakRegistration()
  {
    if (Skip()) return;
    var fixture = await CreateAsync();
    await using var source = fixture.Source;

    var integrationId = NewIntegrationId();
    var manifest = SensorManifest(integrationId)
      .Replace(
        """[{ "id": "discovery", "version": 1 }]""",
        """[{ "id": "warp_drive", "version": 7 }]""");

    await RegisterAsync(fixture, Request(integrationId, SensorApp, manifest));

    var kinds = await fixture.Registry.ListKindsAsync(integrationId, CancellationToken.None);
    Assert.Equal("warp_drive", Assert.Single(kinds.Kinds).Capabilities[0].Id);
  }

  [Fact]
  public async Task TheBuiltinCameraIsReplacedByTheFirstLiveRegistrationAndThenFixed()
  {
    if (Skip()) return;
    var fixture = await CreateAsync();
    await using var source = fixture.Source;

    await DeleteOnvifAsync(fixture);
    await fixture.Registry.EnsureBuiltinAsync(CancellationToken.None);

    var summary = await SummaryAsync(fixture, "onvif");
    Assert.True(summary.Builtin);
    Assert.False(summary.Available);
    Assert.Equal(0u, summary.Instances);
    Assert.Null(summary.LastSeenAt);

    var route = await fixture.Registry.ResolveRouteAsync(
      "onvif", string.Empty, CancellationToken.None);
    Assert.Equal(string.Empty, route.AppId);
    Assert.False(route.Available);

    await RegisterAsync(fixture, Request("onvif", "vmsonvif-node1", RegisteredCameraManifest));

    summary = await SummaryAsync(fixture, "onvif");
    Assert.False(summary.Builtin);
    Assert.True(summary.Available);
    Assert.Equal(1u, summary.Instances);

    await Rejects(StatusCode.FailedPrecondition, () => RegisterAsync(fixture, Request(
      "onvif", "vmsonvif-node2", RegisteredCameraManifest.Replace(
        "deviceKind.cameraRegistered", "deviceKind.anotherCamera"))));

    await fixture.Registry.EnsureBuiltinAsync(CancellationToken.None);

    var kinds = await fixture.Registry.ListKindsAsync("onvif", CancellationToken.None);
    var camera = Assert.Single(kinds.Kinds);
    Assert.Equal("deviceKind.cameraRegistered", camera.TitleKey);
  }

  [Fact]
  public async Task InstancesAreListedForTheCreateFormWithFreshnessAndVersion()
  {
    if (Skip()) return;
    var fixture = await CreateAsync();
    await using var source = fixture.Source;

    var integrationId = NewIntegrationId();
    var manifest = SensorManifest(integrationId);
    const string staleApp = "sensor-a";
    const string freshApp = "sensor-b";

    await RegisterAsync(fixture, Request(integrationId, staleApp, manifest));
    await MakeStaleAsync(fixture, integrationId);
    await RegisterAsync(fixture, Request(integrationId, freshApp, manifest, VersionTwo));

    var response = await fixture.Registry.ListIntegrationInstancesAsync(
      integrationId, CancellationToken.None);

    Assert.Collection(
      response.Instances,
      first =>
      {
        Assert.Equal(staleApp, first.AppId);
        Assert.Equal(VersionOne, first.Version);
        Assert.False(first.Available);
        Assert.NotNull(first.LastSeenAt);
      },
      second =>
      {
        Assert.Equal(freshApp, second.AppId);
        Assert.Equal(VersionTwo, second.Version);
        Assert.True(second.Available);
      });
  }

  [Fact]
  public async Task AnUnknownIntegrationHasNoInstanceList()
  {
    if (Skip()) return;
    var fixture = await CreateAsync();
    await using var source = fixture.Source;

    await Rejects(StatusCode.NotFound, () =>
      fixture.Registry.ListIntegrationInstancesAsync(
        NewIntegrationId(), CancellationToken.None));
  }

  [Fact]
  public async Task AnIntegrationWithoutInstancesIsUnavailableRatherThanBuiltin()
  {
    if (Skip()) return;
    var fixture = await CreateAsync();
    await using var source = fixture.Source;

    var integrationId = NewIntegrationId();
    await RegisterAsync(fixture, Request(integrationId, SensorApp, SensorManifest(integrationId)));
    await DeleteInstancesAsync(fixture, integrationId);

    var summary = await SummaryAsync(fixture, integrationId);
    Assert.False(summary.Builtin);
    Assert.False(summary.Available);
    Assert.Equal(0u, summary.Instances);
  }

  [Fact]
  public void TheAdminSummaryHasNoAppIdField()
  {
    Assert.Null(IntegrationSummary.Descriptor.FindFieldByName("app_id"));
  }

  private static bool Skip()
  {
    if (!string.IsNullOrWhiteSpace(Dsn))
    {
      return false;
    }

    // Without a scratch database the suite is a no-op, like the other Postgres tests.
    return true;
  }

  private static async Task<Fixture> CreateAsync()
  {
    await using (var migrationSource = new NpgsqlDataSourceBuilder(Dsn).Build())
    {
      await new VmsDbMigrator(
        migrationSource,
        "VmsCfgTest",
        AppContext.BaseDirectory,
        "hashtext('ta_vms_schema_migrations')").MigrateAsync();
    }

    await CleanupAsync();

    var source = new NpgsqlDataSourceBuilder(Dsn).Build();
    var options = new DbContextOptionsBuilder<VmsCfgDbContext>().UseNpgsql(source).Options;
    var factory = new PooledDbContextFactory<VmsCfgDbContext>(options);
    var registry = new IntegrationRegistry(
      source, factory, NullLogger<IntegrationRegistry>.Instance);

    return new Fixture(source, factory, registry);
  }

  private sealed record Fixture(
    NpgsqlDataSource Source,
    IDbContextFactory<VmsCfgDbContext> Factory,
    IntegrationRegistry Registry);

  private static string NewIntegrationId() => "itest_" + Guid.NewGuid().ToString("N");

  private static string NewAppId() => "app_" + Guid.NewGuid().ToString("N");

  // The app id is one address in the deployment now, so a fixed id would meet the previous run's
  // row on a scratch database that is not recreated between runs. Each test starts with its own
  // integrations gone; the class's tests run one at a time.
  private static async Task CleanupAsync()
  {
    await using var source = new NpgsqlDataSourceBuilder(Dsn).Build();
    await using var command = source.CreateCommand(
      "DELETE FROM integration_manifest WHERE integration_id LIKE 'itest\\_%';");
    await command.ExecuteNonQueryAsync();
  }

  private static RegisterIntegrationRequest Request(
    string integrationId,
    string appId,
    string manifest,
    string version = VersionOne) => new()
    {
      IntegrationId = integrationId,
      AppId = appId,
      ApiVersion = 1,
      Version = version,
      ManifestJson = manifest,
    };

  private static Task<OperationStatus> RegisterAsync(
    Fixture fixture,
    RegisterIntegrationRequest request) =>
    fixture.Registry.RegisterAsync(request, request.AppId, CancellationToken.None);

  private static Task<OperationStatus> HeartbeatAsync(
    Fixture fixture,
    string integrationId,
    string appId) =>
    fixture.Registry.HeartbeatAsync(
      new IntegrationHeartbeat { IntegrationId = integrationId, AppId = appId },
      appId,
      CancellationToken.None);

  private static async Task Rejects(StatusCode expected, Func<Task> action)
  {
    var error = await Assert.ThrowsAsync<RpcException>(action);
    Assert.Equal(expected, error.StatusCode);
  }

  private static async Task<List<DbIntegrationInstance>> InstancesAsync(
    Fixture fixture,
    string integrationId)
  {
    await using var db = await fixture.Factory.CreateDbContextAsync();
    return await db.IntegrationInstances.AsNoTracking()
      .Where(i => i.IntegrationId == integrationId)
      .ToListAsync();
  }

  private static async Task<int> ManifestCountAsync(Fixture fixture, string integrationId)
  {
    await using var db = await fixture.Factory.CreateDbContextAsync();
    return await db.IntegrationManifests.CountAsync(m => m.IntegrationId == integrationId);
  }

  private static async Task<IntegrationSummary> SummaryAsync(
    Fixture fixture,
    string integrationId)
  {
    var response = await fixture.Registry.ListIntegrationsAsync(CancellationToken.None);
    return Assert.Single(response.Integrations, i => i.IntegrationId == integrationId);
  }

  private static async Task MakeStaleAsync(Fixture fixture, string integrationId)
  {
    await using var connection = await fixture.Source.OpenConnectionAsync();
    await using var command = new NpgsqlCommand("""
      UPDATE integration_instance
      SET last_seen_at = now() - interval '2 minutes'
      WHERE integration_id = @integration_id;
      """, connection);
    command.Parameters.AddWithValue("integration_id", integrationId);
    await command.ExecuteNonQueryAsync();
  }

  private static async Task DeleteInstancesAsync(Fixture fixture, string integrationId)
  {
    await using var connection = await fixture.Source.OpenConnectionAsync();
    await using var command = new NpgsqlCommand("""
      DELETE FROM integration_instance
      WHERE integration_id = @integration_id;
      """, connection);
    command.Parameters.AddWithValue("integration_id", integrationId);
    await command.ExecuteNonQueryAsync();
  }

  private static async Task DeleteOnvifAsync(Fixture fixture)
  {
    await using var connection = await fixture.Source.OpenConnectionAsync();
    await using var command = new NpgsqlCommand(
      "DELETE FROM integration_manifest WHERE integration_id = 'onvif';", connection);
    await command.ExecuteNonQueryAsync();
  }

  private static string SensorManifest(
    string integrationId,
    string stateCode = "TEST_SENSOR_OPEN",
    string stateClass = "warning",
    string titleKey = "deviceKind.testSensor",
    int apiVersion = 1) => $$"""
    {
      "integration": { "id": "{{integrationId}}", "api_version": {{apiVersion}} },
      "kinds": [
        {
          "kind": "test_sensor",
          "title_key": "{{titleKey}}",
          "container": "root",
          "config_storage": "generic",
          "connection_loss_state": "OFFLINE",
          "identity": { "rule": "server" },
          "config": [{ "name": "label", "type": "string", "required": true }],
          "features": ["telemetry"],
          "capabilities": [{ "id": "discovery", "version": 1 }],
          "states": [{ "code": "{{stateCode}}", "class": "{{stateClass}}" }],
          "object_types": [{ "kind": "probe", "title_key": "deviceObject.probe" }],
          "commands": [{ "id": "ping", "title_key": "command.ping", "idempotent": true }]
        }
      ]
    }
    """;

  private static readonly string RegisteredCameraManifest = """
    {
      "integration": { "id": "onvif", "api_version": 1 },
      "kinds": [{
        "kind": "camera",
        "title_key": "deviceKind.cameraRegistered",
        "icon": "camera",
        "container": "server",
        "config_storage": "typed",
        "config_schema_version": 1,
        "connection_loss_state": "DISCONNECTED",
        "identity": { "rule": "caller" },
        "config": [],
        "features": ["video_stream"],
        "capabilities": [],
        "extensions": [],
        "states": [{ "code": "NO_VIDEO", "class": "warning" }],
        "object_types": [],
        "map": { "placeable": true, "children_placeable": false },
        "commands": []
      }]
    }
    """;
}
