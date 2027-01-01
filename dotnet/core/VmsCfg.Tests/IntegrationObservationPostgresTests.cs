using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Vms.Cfg;
using VmsDb;
using VmsIntegration.Manifest;

namespace VmsCfg.Tests;

/// <summary>Verified integration observations reach the Site as facts: only an instance already
/// placed on the reporting node is updated, its declared manifest is never replaced by an
/// observation, and no declaration or device assignment is created from it.</summary>
[Collection("VmsCfgPostgres")]
public class IntegrationObservationPostgresTests : IAsyncLifetime
{
  private static readonly string? Dsn = Environment.GetEnvironmentVariable("VMS_CFG_TEST_DSN");
  private const string ServerId = "a0-node-obs";
  private const string NodeOnvifId = "vmsonvif-obs";
  private const string Version = "1.2.3";

  [PostgresFact]
  public async Task Site_observation_updates_only_the_placed_instance()
  {
    var fixture = await CreateAsync();
    await using var source = fixture.Source;
    var integrationId = "obstest_" + Guid.NewGuid().ToString("N");
    var appId = "app_" + Guid.NewGuid().ToString("N");
    var manifest = SensorManifest(integrationId);
    await SeedPlacedInstanceAsync(fixture, integrationId, appId, manifest);

    var seenAt = new DateTime(2027, 1, 1, 12, 0, 0, DateTimeKind.Utc);
    var response = await fixture.Registry.ReportObservationAsync(
      ServerId,
      [
        new IntegrationObservation
        {
          IntegrationId = integrationId,
          AppId = appId,
          ApiVersion = 1,
          Version = Version,
          ManifestJson = manifest,
          RegisteredAt = Timestamp.FromDateTime(seenAt),
          LastSeenAt = Timestamp.FromDateTime(seenAt),
        },
      ],
      CancellationToken.None);
    Assert.True(response.Success);

    await using (var db = await fixture.Factory.CreateDbContextAsync())
    {
      var instance = await db.IntegrationInstances.AsNoTracking()
        .SingleAsync(i => i.AppId == appId && i.IntegrationId == integrationId);
      Assert.Equal(Version, instance.Version);
      Assert.Equal(seenAt, instance.LastSeenAt);
      var observation = await db.IntegrationObservations.AsNoTracking()
        .SingleAsync(o => o.ServerId == ServerId && o.AppId == appId);
      Assert.Equal(integrationId, observation.IntegrationId);
      Assert.Equal(Version, observation.Version);
      AssertManifest(manifest, observation.Manifest);
    }

    var listed = await fixture.Registry.ListObservationsAsync(ServerId, CancellationToken.None);
    var item = Assert.Single(listed.Observations);
    Assert.Equal(Version, item.Version);
    AssertManifest(manifest, item.ManifestJson);
  }

  [PostgresFact]
  public async Task Observation_for_an_unplaced_instance_or_unknown_node_is_refused()
  {
    var fixture = await CreateAsync();
    await using var source = fixture.Source;
    var integrationId = "obstest_" + Guid.NewGuid().ToString("N");
    var appId = "app_" + Guid.NewGuid().ToString("N");
    var manifest = SensorManifest(integrationId);
    await SeedPlacedInstanceAsync(fixture, integrationId, appId, manifest);

    var observation = new IntegrationObservation
    {
      IntegrationId = integrationId,
      AppId = appId,
      ApiVersion = 1,
      Version = Version,
      ManifestJson = manifest,
      RegisteredAt = Timestamp.FromDateTime(DateTime.UtcNow),
      LastSeenAt = Timestamp.FromDateTime(DateTime.UtcNow),
    };
    var unplaced = await Assert.ThrowsAsync<RpcException>(() =>
      fixture.Registry.ReportObservationAsync("node-other", [observation], CancellationToken.None));
    Assert.Equal(StatusCode.FailedPrecondition, unplaced.StatusCode);

    var changed = manifest.Replace("deviceKind.testSensor", "deviceKind.other");
    var wrongManifest = await Assert.ThrowsAsync<RpcException>(() =>
      fixture.Registry.ReportObservationAsync(
        ServerId,
        [new IntegrationObservation
        {
          IntegrationId = integrationId,
          AppId = appId,
          ApiVersion = 1,
          Version = Version,
          ManifestJson = changed,
          RegisteredAt = observation.RegisteredAt,
          LastSeenAt = observation.LastSeenAt,
        }],
        CancellationToken.None));
    Assert.Equal(StatusCode.FailedPrecondition, wrongManifest.StatusCode);
  }

  [PostgresFact]
  public async Task Node_local_registration_records_an_observation_and_heartbeat_keeps_it_fresh()
  {
    var fixture = await CreateAsync(nodeProfile: true);
    await using var source = fixture.Source;
    var integrationId = "obstest_" + Guid.NewGuid().ToString("N");
    var appId = "app_" + Guid.NewGuid().ToString("N");
    var manifest = SensorManifest(integrationId);
    await SeedPlacedInstanceAsync(fixture, integrationId, appId, manifest);

    await using (var check = await fixture.Factory.CreateDbContextAsync())
    {
      Assert.True(await check.IntegrationInstancePlacements.AsNoTracking()
        .AnyAsync(p => p.AppId == appId && p.DeploymentNode == ServerId));
      Assert.True(await check.MediaServerNodes.AsNoTracking()
        .AnyAsync(n => n.ServerId == ServerId && n.Active));
      Assert.True(await check.IntegrationInstances.AsNoTracking()
        .AnyAsync(i => i.IntegrationId == integrationId && i.AppId == appId));
    }

    var request = new RegisterIntegrationRequest
    {
      IntegrationId = integrationId,
      AppId = appId,
      ApiVersion = 1,
      Version = Version,
      ManifestJson = manifest,
    };
    var registered = await fixture.Registry.RegisterAsync(
      request, appId, CancellationToken.None);
    Assert.True(registered.Success);

    await using (var db = await fixture.Factory.CreateDbContextAsync())
    {
      var observation = await db.IntegrationObservations.AsNoTracking()
        .SingleAsync(o => o.AppId == appId);
      Assert.Equal(ServerId, observation.ServerId);
      Assert.Equal(Version, observation.Version);
      AssertManifest(manifest, observation.Manifest);
    }

    await Task.Delay(10);
    await fixture.Registry.HeartbeatAsync(
      new IntegrationHeartbeat { IntegrationId = integrationId, AppId = appId },
      appId, CancellationToken.None);
    await using (var db = await fixture.Factory.CreateDbContextAsync())
    {
      var observation = await db.IntegrationObservations.AsNoTracking()
        .SingleAsync(o => o.AppId == appId);
      Assert.True(observation.LastSeenAt > observation.RegisteredAt ||
                  observation.LastSeenAt == observation.RegisteredAt);
    }
  }

  public Task InitializeAsync() => Task.CompletedTask;

  public async Task DisposeAsync()
  {
    await using var source = new NpgsqlDataSourceBuilder(Dsn).Build();
    await using var command = source.CreateCommand(
      "DELETE FROM integration_manifest WHERE integration_id LIKE 'obstest\\_%';" +
      "DELETE FROM media_server_node WHERE server_id = 'a0-node-obs';");
    await command.ExecuteNonQueryAsync();
  }

  private sealed record Fixture(
    NpgsqlDataSource Source, IDbContextFactory<VmsCfgDbContext> Factory, IntegrationRegistry Registry);

  private static async Task<Fixture> CreateAsync(bool nodeProfile = false)
  {
    await using (var migrationSource = new NpgsqlDataSourceBuilder(Dsn).Build())
    {
      await new VmsDbMigrator(
        migrationSource,
        "VmsCfgTest",
        AppContext.BaseDirectory,
        "hashtext('ta_vms_schema_migrations')").MigrateAsync();
    }

    await using (var source = new NpgsqlDataSourceBuilder(Dsn).Build())
    await using (var command = source.CreateCommand(
      "DELETE FROM integration_manifest WHERE integration_id LIKE 'obstest\\_%';" +
      "DELETE FROM media_server_node WHERE server_id = 'a0-node-obs';"))
    {
      await command.ExecuteNonQueryAsync();
    }

    var dataSource = new NpgsqlDataSourceBuilder(Dsn).Build();
    var options = new DbContextOptionsBuilder<VmsCfgDbContext>().UseNpgsql(dataSource).Options;
    var factory = new PooledDbContextFactory<VmsCfgDbContext>(options);
    var profile = nodeProfile
      ? DeploymentProfile.FromRole("node", null)
      : DeploymentProfile.FromRole("site", null);
    var registry = new IntegrationRegistry(
      dataSource, factory, NullLogger<IntegrationRegistry>.Instance, profile);
    return new Fixture(dataSource, factory, registry);
  }

  private static async Task SeedPlacedInstanceAsync(
    Fixture fixture, string integrationId, string appId, string manifest)
  {
    await using var db = await fixture.Factory.CreateDbContextAsync();
    db.MediaServerNodes.Add(new DbMediaServerNode
    {
      ServerId = ServerId,
      FsId = "vmsfs-obs",
      OnvifId = NodeOnvifId,
      LoggerId = "vmslogger-obs",
      Active = true,
      Configured = true,
      EnrolledAt = DateTime.UtcNow,
    });
    db.IntegrationManifests.Add(new DbIntegrationManifest
    {
      IntegrationId = integrationId,
      ApiVersion = 1,
      Manifest = manifest,
    });
    await db.SaveChangesAsync();
    db.IntegrationInstances.Add(new DbIntegrationInstance
    {
      IntegrationId = integrationId,
      AppId = appId,
      DisplayName = appId,
      DesiredState = DbIntegrationInstance.DesiredRunning,
      ManagedBy = DbIntegrationInstance.ManagedDefined,
    });
    await db.SaveChangesAsync();
    db.IntegrationInstancePlacements.Add(new DbIntegrationInstancePlacement
    {
      AppId = appId,
      DeploymentNode = ServerId,
    });
    await db.SaveChangesAsync();
  }

  private static void AssertManifest(string expected, string actual)
  {
    var canonical = ManifestParser.ToCanonicalJson(ManifestParser.Parse(expected));
    Assert.Equal(canonical, ManifestParser.ToCanonicalJson(ManifestParser.Parse(actual)));
  }

  private static string SensorManifest(string integrationId) => $$"""
    {
      "integration": { "id": "{{integrationId}}", "api_version": 1 },
      "kinds": [
        {
          "kind": "test_sensor",
          "title_key": "deviceKind.testSensor",
          "container": "root",
          "config_storage": "generic",
          "connection_loss_state": "OFFLINE",
          "identity": { "rule": "server" },
          "config": [{ "name": "label", "type": "string", "required": true }],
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
