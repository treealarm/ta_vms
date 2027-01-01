using System.Text.Json.Nodes;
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

/// <summary>
/// The instance registry: definitions written by an administrator, facts reported by a process,
/// and the projection of media server nodes. Needs PostgreSQL; runs only when VMS_CFG_TEST_DSN
/// points at a scratch database.
/// </summary>
[Collection("VmsCfgPostgres")]
public class IntegrationInstanceLifecyclePostgresTests
{
  private static readonly string? Dsn = Environment.GetEnvironmentVariable("VMS_CFG_TEST_DSN");

  private const string IntegrationId = "illife";
  private const string OtherIntegrationId = "illife2";
  private const string BuiltinIntegrationId = "illifebuiltin";
  private const string Kind = "inst_sensor";
  private const string LabelField = "label";
  private const int PollInterval = 10;
  private const string NodePrefix = "illnode-";
  private const string ServerPrefix = "illsrv-";

  private sealed class SilentNotifier : IDeviceConfigNotifier
  {
    public Task NotifyAsync(
      string kind, string integration,
      IReadOnlyList<string> deviceIds, IReadOnlyList<string> containerIds,
      CancellationToken ct) => Task.CompletedTask;

    public Task NotifyCameraConfigAsync(
      IReadOnlyList<string> cameraIds,
      IReadOnlyDictionary<string, string>? oldServerIdsByCamera,
      CancellationToken ct) => Task.CompletedTask;
  }

  private sealed class Fixture : IAsyncDisposable
  {
    public required NpgsqlDataSource Source { get; init; }
    public required IDbContextFactory<VmsCfgDbContext> Factory { get; init; }
    public required IntegrationRegistry Registry { get; init; }
    public required DeviceLifecycleService Devices { get; init; }

    public async ValueTask DisposeAsync() => await Source.DisposeAsync();
  }

  [Fact]
  public async Task NodesAreProjectedIntoBuiltinInstancesAndCameraAssignments()
  {
    var fixture = await OpenAsync();
    if (fixture is null) return;
    await using var f = fixture;

    var (serverId, onvifId) = await InsertNodeAsync(f);
    var cameraId = Guid.NewGuid();
    await InsertCameraAsync(f, cameraId, serverId);

    try
    {
      await f.Registry.SyncOnvifInstancesAsync(default);

      var instance = await ReadInstanceAsync(f, onvifId);
      Assert.Equal(serverId, instance.DisplayName);
      Assert.Equal(DbIntegrationInstance.ManagedBuiltin, instance.ManagedBy);
      Assert.Equal(DbIntegrationInstance.DesiredRunning, instance.DesiredState);
      Assert.Null(instance.Version);
      Assert.Null(instance.LastSeenAt);

      await using (var db = await f.Factory.CreateDbContextAsync())
      {
        var placement = await db.IntegrationInstancePlacements.AsNoTracking()
          .SingleAsync(p => p.AppId == onvifId);
        Assert.Equal(serverId, placement.DeploymentNode);

        var device = await db.Devices.AsNoTracking().SingleAsync(d => d.Id == cameraId.ToString());
        Assert.Equal(onvifId, device.InstanceAppId);
      }

      // A node with a camera on it is not removable; the projection must not make it look empty.
      var nodes = new NodeRegistry(
        f.Factory,
        new CameraStorage(f.Source, f.Factory, null!, null!, NullLogger<CameraStorage>.Instance, DeploymentProfile.FromRole("site", null)),
        NullLogger<NodeRegistry>.Instance);
      var refusal = await Assert.ThrowsAsync<RpcException>(
        () => nodes.RemoveAsync(serverId, default));
      Assert.Equal(StatusCode.FailedPrecondition, refusal.StatusCode);

      await DeleteCameraAsync(f, cameraId);
      await nodes.RemoveAsync(serverId, default);
      await f.Registry.SyncOnvifInstancesAsync(default);

      await using (var db = await f.Factory.CreateDbContextAsync())
      {
        Assert.False(await db.IntegrationInstances.AsNoTracking().AnyAsync(i => i.AppId == onvifId));
        Assert.False(await db.IntegrationInstancePlacements.AsNoTracking()
          .AnyAsync(p => p.AppId == onvifId));
      }
    }
    finally
    {
      await DeleteCameraAsync(f, cameraId);
      await DeleteNodeAsync(f, serverId);
    }
  }

  [Fact]
  public async Task ANodeProjectionYieldsToTheFirstRealRegistration()
  {
    var fixture = await OpenAsync();
    if (fixture is null) return;
    await using var f = fixture;

    // Start from the camera placeholder, whatever an earlier test left on the shared database.
    await ExecuteAsync(f.Source, "DELETE FROM integration_manifest WHERE integration_id = 'onvif';");
    await f.Registry.EnsureBuiltinAsync(default);

    var (serverId, onvifId) = await InsertNodeAsync(f);
    try
    {
      await f.Registry.SyncOnvifInstancesAsync(default);
      Assert.Equal(DbIntegrationInstance.ManagedBuiltin,
        (await ReadInstanceAsync(f, onvifId)).ManagedBy);

      // The projection is not a registration: the adapter may still replace the placeholder.
      await f.Registry.RegisterAsync(new RegisterIntegrationRequest
      {
        IntegrationId = "onvif",
        AppId = onvifId,
        ApiVersion = 1,
        Version = "1.2.3",
        ManifestJson = RegisteredCameraManifest,
      }, onvifId, default);

      var instance = await ReadInstanceAsync(f, onvifId);
      Assert.Equal(DbIntegrationInstance.ManagedRegistered, instance.ManagedBy);
      Assert.Equal("1.2.3", instance.Version);
      Assert.NotNull(instance.LastSeenAt);
      // The node's label survives the projection turning into a fact.
      Assert.Equal(serverId, instance.DisplayName);

      var onvif = (await f.Registry.ListIntegrationsAsync(default)).Integrations
        .Single(i => i.IntegrationId == "onvif");
      Assert.False(onvif.Builtin);
    }
    finally
    {
      await ExecuteAsync(f.Source,
        "DELETE FROM integration_instance WHERE integration_id = 'onvif' AND app_id = $1;",
        onvifId);
      await f.Registry.EnsureBuiltinAsync(default);
      await DeleteNodeAsync(f, serverId);
    }
  }

  [Fact]
  public async Task PartialNodeRegistrationKeepsBuiltinAndStoppedRowsOnTheirNodes()
  {
    var fixture = await OpenAsync();
    if (fixture is null) return;
    await using var f = fixture;

    // Start from the camera placeholder, whatever an earlier test left on the shared database.
    await ExecuteAsync(f.Source, "DELETE FROM integration_manifest WHERE integration_id = 'onvif';");
    await f.Registry.EnsureBuiltinAsync(default);

    var (serverA, onvifA) = await InsertNodeAsync(f);
    var (serverB, onvifB) = await InsertNodeAsync(f);
    var (serverC, onvifC) = await InsertNodeAsync(f);

    try
    {
      await f.Registry.SyncOnvifInstancesAsync(default);
      await RegisterCameraAdapterAsync(f, onvifA);
      await RegisterCameraAdapterAsync(f, onvifB);

      var listed = await ListAsync(f, onvifA, onvifB, onvifC);
      Assert.Equal(DbIntegrationInstance.ManagedRegistered, listed[onvifA].ManagedBy);
      Assert.Equal(serverA, listed[onvifA].PlacementNode);
      Assert.True(listed[onvifA].Available);

      Assert.Equal(DbIntegrationInstance.ManagedRegistered, listed[onvifB].ManagedBy);
      Assert.Equal(serverB, listed[onvifB].PlacementNode);
      Assert.True(listed[onvifB].Available);

      // A node without a live adapter stays a projection of that node, not a hand-made record.
      Assert.Equal(DbIntegrationInstance.ManagedBuiltin, listed[onvifC].ManagedBy);
      Assert.Equal(serverC, listed[onvifC].PlacementNode);
      Assert.False(listed[onvifC].Available);
      Assert.Null(listed[onvifC].LastSeenAt);

      // One registered adapter stops heartbeating; the next projection must leave it in place.
      await ExecuteAsync(f.Source, """
        UPDATE integration_instance
        SET last_seen_at = now() - interval '2 minutes'
        WHERE integration_id = 'onvif' AND app_id = $1;
        """, onvifA);
      await f.Registry.SyncOnvifInstancesAsync(default);

      listed = await ListAsync(f, onvifA, onvifB, onvifC);
      Assert.Equal(DbIntegrationInstance.ManagedRegistered, listed[onvifA].ManagedBy);
      Assert.Equal(serverA, listed[onvifA].PlacementNode);
      Assert.False(listed[onvifA].Available);
      Assert.NotNull(listed[onvifA].LastSeenAt);

      Assert.Equal(DbIntegrationInstance.ManagedRegistered, listed[onvifB].ManagedBy);
      Assert.Equal(serverB, listed[onvifB].PlacementNode);
      Assert.True(listed[onvifB].Available);

      Assert.Equal(DbIntegrationInstance.ManagedBuiltin, listed[onvifC].ManagedBy);
      Assert.Equal(serverC, listed[onvifC].PlacementNode);
      Assert.False(listed[onvifC].Available);
    }
    finally
    {
      await DeleteOnvifTestRowsAsync(f, onvifA, onvifB, onvifC);
      await DeleteNodeAsync(f, serverA);
      await DeleteNodeAsync(f, serverB);
      await DeleteNodeAsync(f, serverC);
      await ExecuteAsync(f.Source, "DELETE FROM integration_manifest WHERE integration_id = 'onvif';");
      await f.Registry.EnsureBuiltinAsync(default);
    }
  }

  [Fact]
  public async Task TheBuiltinIntegrationCannotBeDefinedByHand()
  {
    var fixture = await OpenAsync();
    if (fixture is null) return;
    await using var f = fixture;
    // The real onvif manifest may already carry a registration from an earlier test, which by
    // design replaces the builtin placeholder; the rule is tested on a fresh builtin integration.
    await StoreManifestAsync(f, BuiltinIntegrationId, builtin: true);

    await Rejects(StatusCode.FailedPrecondition, () => f.Registry.CreateInstanceAsync(
      Request(BuiltinIntegrationId, NewAppId()), default));
  }

  [Fact]
  public async Task AnAppIdBelongsToOneIntegration()
  {
    var fixture = await OpenAsync();
    if (fixture is null) return;
    await using var f = fixture;
    await StoreManifestAsync(f, OtherIntegrationId);
    var appId = NewAppId();

    await f.Registry.CreateInstanceAsync(Request(IntegrationId, appId), default);

    await Rejects(StatusCode.AlreadyExists, () => f.Registry.CreateInstanceAsync(
      Request(OtherIntegrationId, appId), default));
  }

  [Fact]
  public async Task AnInvalidInstanceConfigurationIsRejected()
  {
    var fixture = await OpenAsync();
    if (fixture is null) return;
    await using var f = fixture;

    await Rejects(StatusCode.InvalidArgument, () => f.Registry.CreateInstanceAsync(
      Request(IntegrationId, NewAppId(), config: """{"not_declared": true}"""), default));

    await Rejects(StatusCode.InvalidArgument, () => f.Registry.CreateInstanceAsync(
      Request(IntegrationId, NewAppId(),
        config: """{"poll_interval_seconds": 0}"""), default));
  }

  [Fact]
  public async Task TheStoredConfigurationCarriesTheManifestDefaults()
  {
    var fixture = await OpenAsync();
    if (fixture is null) return;
    await using var f = fixture;
    var appId = NewAppId();

    var created = await f.Registry.CreateInstanceAsync(
      Request(IntegrationId, appId, config: """{"local_ip": "10.0.0.1"}"""), default);

    var stored = JsonNode.Parse(created.ConfigJson)!.AsObject();
    Assert.Equal("10.0.0.1", stored["local_ip"]!.GetValue<string>());
    Assert.Equal(PollInterval, stored["poll_interval_seconds"]!.GetValue<long>());

    var response = await f.Registry.GetInstanceConfigAsync(appId, appId, default);
    var served = JsonNode.Parse(response.ConfigJson)!.AsObject();
    Assert.Equal("10.0.0.1", served["local_ip"]!.GetValue<string>());
    Assert.Equal(PollInterval, served["poll_interval_seconds"]!.GetValue<long>());
  }

  [Fact]
  public async Task OnlyADefinitionServesItsConfiguration()
  {
    var fixture = await OpenAsync();
    if (fixture is null) return;
    await using var f = fixture;

    // A definition with no stored config is served with the manifest's defaults.
    var defined = NewAppId();
    await f.Registry.CreateInstanceAsync(Request(IntegrationId, defined), default);

    var response = await f.Registry.GetInstanceConfigAsync(defined, defined, default);
    var config = JsonNode.Parse(response.ConfigJson)!.AsObject();
    Assert.Equal(PollInterval, config["poll_interval_seconds"]!.GetValue<long>());
    Assert.False(config.ContainsKey("local_ip"));

    // A registered row is a fact, not a definition: the adapter runs externally and takes its
    // configuration from the environment, so there is nothing for VmsCfg to serve.
    var registered = NewAppId();
    await RegisterAsync(f, registered);

    await Rejects(StatusCode.NotFound, () =>
      f.Registry.GetInstanceConfigAsync(registered, registered, default));
  }

  [Fact]
  public async Task TheAdapterCanOnlyReadItsOwnConfiguration()
  {
    var fixture = await OpenAsync();
    if (fixture is null) return;
    await using var f = fixture;
    var appId = NewAppId();
    await f.Registry.CreateInstanceAsync(Request(IntegrationId, appId), default);

    await Rejects(StatusCode.PermissionDenied, () =>
      f.Registry.GetInstanceConfigAsync(appId, "another-adapter", default));

    var unknown = NewAppId();
    await Rejects(StatusCode.NotFound, () =>
      f.Registry.GetInstanceConfigAsync(unknown, unknown, default));
  }

  [Fact]
  public async Task ARegisteredInstanceIsExternalUntilItIsAdopted()
  {
    var fixture = await OpenAsync();
    if (fixture is null) return;
    await using var f = fixture;
    var appId = NewAppId();
    await RegisterAsync(f, appId);

    await Rejects(StatusCode.FailedPrecondition, () => f.Registry.UpdateInstanceAsync(
      new UpdateIntegrationInstanceRequest { IntegrationId = IntegrationId, AppId = appId },
      default));

    await Rejects(StatusCode.FailedPrecondition, () => f.Registry.SetDesiredStateAsync(
      DesiredState(appId, DbIntegrationInstance.DesiredStopped), default));

    var registered = await ReadInstanceAsync(f, appId);
    var adopted = await f.Registry.CreateInstanceAsync(
      Request(IntegrationId, appId, displayName: "adopted"), default);

    Assert.Equal(DbIntegrationInstance.ManagedDefined, adopted.ManagedBy);
    Assert.Equal("adopted", adopted.DisplayName);
    // Adoption keeps the facts the process reported.
    Assert.Equal(registered.Version, adopted.Version);
    Assert.Equal(registered.LastSeenAt, adopted.LastSeenAt?.ToDateTime());
  }

  [Fact]
  public async Task ADefinitionWithDevicesCannotBeDeleted()
  {
    var fixture = await OpenAsync();
    if (fixture is null) return;
    await using var f = fixture;
    var appId = NewAppId();
    await f.Registry.CreateInstanceAsync(Request(IntegrationId, appId), default);
    await f.Registry.SetDesiredStateAsync(
      DesiredState(appId, DbIntegrationInstance.DesiredStopped), default);
    await CreateDeviceAsync(f, appId);

    await Rejects(StatusCode.FailedPrecondition, () =>
      f.Registry.DeleteInstanceAsync(Delete(appId), default));
  }

  [Fact]
  public async Task ARunningDefinitionCannotBeDeleted()
  {
    var fixture = await OpenAsync();
    if (fixture is null) return;
    await using var f = fixture;
    var appId = NewAppId();
    await f.Registry.CreateInstanceAsync(Request(IntegrationId, appId), default);

    // Still desired running: apply would start it again.
    await Rejects(StatusCode.FailedPrecondition, () =>
      f.Registry.DeleteInstanceAsync(Delete(appId), default));

    // Stopped, but the process heartbeated recently, so it is alive.
    await f.Registry.SetDesiredStateAsync(
      DesiredState(appId, DbIntegrationInstance.DesiredStopped), default);
    await SetLastSeenAsync(f, appId, DateTime.UtcNow);
    await Rejects(StatusCode.FailedPrecondition, () =>
      f.Registry.DeleteInstanceAsync(Delete(appId), default));

    // A stale heartbeat proves nothing either way; a stopped definition with no devices goes.
    await SetLastSeenAsync(f, appId, DateTime.UtcNow.AddHours(-1));
    await f.Registry.DeleteInstanceAsync(Delete(appId), default);

    await using var db = await f.Factory.CreateDbContextAsync();
    Assert.False(await db.IntegrationInstances.AsNoTracking().AnyAsync(i => i.AppId == appId));
  }

  [Fact]
  public async Task AProcessThatIsStillAliveRegistersItselfAgainAfterTheDefinitionGoes()
  {
    var fixture = await OpenAsync();
    if (fixture is null) return;
    await using var f = fixture;
    var appId = NewAppId();
    await f.Registry.CreateInstanceAsync(Request(IntegrationId, appId), default);
    await f.Registry.SetDesiredStateAsync(
      DesiredState(appId, DbIntegrationInstance.DesiredStopped), default);
    await f.Registry.DeleteInstanceAsync(Delete(appId), default);

    Assert.True(await RegisterAsync(f, appId));

    var instance = await ReadInstanceAsync(f, appId);
    Assert.Equal(DbIntegrationInstance.ManagedRegistered, instance.ManagedBy);
    Assert.Equal("0.1.0", instance.Version);
  }

  [Fact]
  public async Task AnAppIdCannotBeRegisteredUnderAnotherIntegration()
  {
    var fixture = await OpenAsync();
    if (fixture is null) return;
    await using var f = fixture;
    await StoreManifestAsync(f, OtherIntegrationId);

    var appId = NewAppId();
    await RegisterAsync(f, appId);

    // The unique index makes an app id one identity in the registry; the caller is told whose it
    // is rather than getting the bare constraint violation the upsert would raise.
    await Rejects(StatusCode.AlreadyExists, () =>
      f.Registry.RegisterAsync(new RegisterIntegrationRequest
      {
        IntegrationId = OtherIntegrationId,
        AppId = appId,
        ApiVersion = 1,
        Version = "0.1.0",
        ManifestJson = ManifestFor(OtherIntegrationId),
      }, appId, default));

    Assert.Equal(IntegrationId, (await ReadInstanceAsync(f, appId)).IntegrationId);
  }

  [Fact]
  public async Task UpdateChangesTheNamePlacementAndConfiguration()
  {
    var fixture = await OpenAsync();
    if (fixture is null) return;
    await using var f = fixture;
    var appId = NewAppId();
    await f.Registry.CreateInstanceAsync(Request(IntegrationId, appId), default);
    var (serverId, _) = await InsertNodeAsync(f);

    try
    {
      var updated = await f.Registry.UpdateInstanceAsync(
        new UpdateIntegrationInstanceRequest
        {
          IntegrationId = IntegrationId,
          AppId = appId,
          DisplayName = "renamed",
          PlacementNode = serverId,
          ConfigJson = """{"local_ip": "10.0.0.2"}""",
        }, default);

      Assert.Equal("renamed", updated.DisplayName);
      Assert.Equal(serverId, updated.PlacementNode);
      Assert.Contains("10.0.0.2", updated.ConfigJson);

      var cleared = await f.Registry.UpdateInstanceAsync(
        new UpdateIntegrationInstanceRequest
        {
          IntegrationId = IntegrationId,
          AppId = appId,
          PlacementNode = string.Empty,
          ConfigJson = string.Empty,
        }, default);

      Assert.Equal(string.Empty, cleared.PlacementNode);
      // The configuration is gone from the row; defaults are applied on read.
      Assert.Equal(string.Empty, cleared.ConfigJson);
      var served = await f.Registry.GetInstanceConfigAsync(appId, appId, default);
      Assert.Equal(PollInterval,
        JsonNode.Parse(served.ConfigJson)!.AsObject()["poll_interval_seconds"]!.GetValue<long>());
    }
    finally
    {
      await DeleteNodeAsync(f, serverId);
    }
  }

  [Fact]
  public async Task AnUnknownPlacementNodeIsRejected()
  {
    var fixture = await OpenAsync();
    if (fixture is null) return;
    await using var f = fixture;

    await Rejects(StatusCode.InvalidArgument, () => f.Registry.CreateInstanceAsync(
      Request(IntegrationId, NewAppId(), node: "no-such-node"), default));
  }

  [Fact]
  public async Task TheDeviceListFiltersByInstanceAndUnassigned()
  {
    var fixture = await OpenAsync();
    if (fixture is null) return;
    await using var f = fixture;

    // Zero instances: the device stays unassigned.
    var unassigned = await CreateDeviceAsync(f);

    var first = NewAppId();
    await f.Registry.CreateInstanceAsync(Request(IntegrationId, first), default);
    var assigned = await CreateDeviceAsync(f);

    var second = NewAppId();
    await f.Registry.CreateInstanceAsync(Request(IntegrationId, second), default);

    var byInstance = await f.Devices.ListAsync(
      new ListDevicesRequest { Integration = IntegrationId, InstanceAppId = first }, default);
    var device = Assert.Single(byInstance.Devices);
    Assert.Equal(assigned.Device.Summary.Id, device.Id);
    Assert.Equal(first, device.InstanceAppId);

    var unassignedOnly = await f.Devices.ListAsync(
      new ListDevicesRequest { Integration = IntegrationId, UnassignedInstance = true }, default);
    var only = Assert.Single(unassignedOnly.Devices);
    Assert.Equal(unassigned.Device.Summary.Id, only.Id);
    Assert.Equal(string.Empty, only.InstanceAppId);
  }

  [Fact]
  public async Task TheAssignmentPolicyFollowsTheInstanceCount()
  {
    var fixture = await OpenAsync();
    if (fixture is null) return;
    await using var f = fixture;

    var none = await CreateDeviceAsync(f);
    Assert.Equal(string.Empty, none.Device.Summary.InstanceAppId);

    var first = NewAppId();
    await f.Registry.CreateInstanceAsync(Request(IntegrationId, first), default);
    var sole = await CreateDeviceAsync(f);
    Assert.Equal(first, sole.Device.Summary.InstanceAppId);

    var second = NewAppId();
    await f.Registry.CreateInstanceAsync(Request(IntegrationId, second), default);
    await Rejects(StatusCode.FailedPrecondition, () => CreateDeviceAsync(f));

    // An explicit assignment is accepted even though the definition has never run.
    var explicitDevice = await CreateDeviceAsync(f, second);
    Assert.Equal(second, explicitDevice.Device.Summary.InstanceAppId);
  }

  private static async Task<Fixture?> OpenAsync()
  {
    if (string.IsNullOrWhiteSpace(Dsn))
      return null;

    await using (var migrationSource = new NpgsqlDataSourceBuilder(Dsn).Build())
    {
      await new VmsDbMigrator(
        migrationSource, "VmsCfgTest", AppContext.BaseDirectory,
        "hashtext('ta_vms_schema_migrations')").MigrateAsync();
    }

    await CleanupAsync();

    var source = new NpgsqlDataSourceBuilder(Dsn).Build();
    var options = new DbContextOptionsBuilder<VmsCfgDbContext>().UseNpgsql(source).Options;
    var factory = new PooledDbContextFactory<VmsCfgDbContext>(options);
    var registry = new IntegrationRegistry(source, factory, NullLogger<IntegrationRegistry>.Instance);
    await registry.EnsureBuiltinAsync(default);
    await StoreManifestAsync(source, registry, IntegrationId);

    var storage = new DeviceRegistryStorage(source, factory);
    var devices = new DeviceLifecycleService(
      storage,
      factory,
      registry,
      [new ManifestDeviceLifecycleHandler(storage)],
      new SilentNotifier(),
      new NoPurgeNotifier(),
      NullLogger<DeviceLifecycleService>.Instance,
      DeploymentProfile.FromRole("site", null));

    return new Fixture { Source = source, Factory = factory, Registry = registry, Devices = devices };
  }

  // A manifest is registered through the ordinary path (it validates and canonicalises), then its
  // seed instance is removed: the tests define their own.
  private static Task StoreManifestAsync(
    Fixture fixture, string integrationId, bool builtin = false) =>
    StoreManifestAsync(fixture.Source, fixture.Registry, integrationId, builtin);

  private static async Task StoreManifestAsync(
    NpgsqlDataSource source,
    IntegrationRegistry registry,
    string integrationId,
    bool builtin = false)
  {
    var seedApp = "seed-" + Guid.NewGuid().ToString("N");
    await registry.RegisterAsync(new RegisterIntegrationRequest
    {
      IntegrationId = integrationId,
      AppId = seedApp,
      ApiVersion = 1,
      Version = "0.1.0",
      ManifestJson = ManifestFor(integrationId, builtin),
    }, seedApp, default);

    await ExecuteAsync(source,
      "DELETE FROM integration_instance WHERE integration_id = $1 AND app_id = $2;",
      integrationId, seedApp);
  }

  private static async Task CleanupAsync()
  {
    await using var source = new NpgsqlDataSourceBuilder(Dsn).Build();

    // Devices first: deleting their instance would clear the assignment rather than the row.
    await ExecuteAsync(source, """
      DELETE FROM device
      WHERE integration IN ($1, $2, $4)
         OR id IN (SELECT camera_id FROM camera_setup WHERE server_id LIKE $3);
      """, IntegrationId, OtherIntegrationId, ServerPrefix + "%", BuiltinIntegrationId);
    await ExecuteAsync(source,
      "DELETE FROM integration_manifest WHERE integration_id IN ($1, $2, $3);",
      IntegrationId, OtherIntegrationId, BuiltinIntegrationId);
    await ExecuteAsync(source,
      "DELETE FROM media_server_node WHERE server_id LIKE $1;", NodePrefix + "%");
  }

  private static async Task ExecuteAsync(
    NpgsqlDataSource source, string sql, params object[] parameters)
  {
    await using var command = source.CreateCommand(sql);
    foreach (var parameter in parameters)
      command.Parameters.AddWithValue(parameter);
    await command.ExecuteNonQueryAsync();
  }

  private static async Task<(string ServerId, string OnvifId)> InsertNodeAsync(Fixture fixture)
  {
    var suffix = Guid.NewGuid().ToString("N")[..8];
    var serverId = NodePrefix + suffix;
    var onvifId = "onvif-" + suffix;

    await using var command = fixture.Source.CreateCommand("""
      INSERT INTO media_server_node (server_id, fs_id, onvif_id, logger_id, name)
      VALUES ($1, $1 || '-fs', $2, $1 || '-logger', $1);
      """);
    command.Parameters.AddWithValue(serverId);
    command.Parameters.AddWithValue(onvifId);
    await command.ExecuteNonQueryAsync();
    return (serverId, onvifId);
  }

  private static Task DeleteNodeAsync(Fixture fixture, string serverId) =>
    ExecuteAsync(fixture.Source, "DELETE FROM media_server_node WHERE server_id = $1;", serverId);

  private static async Task InsertCameraAsync(
    Fixture fixture, Guid cameraId, string serverId)
  {
    await using (var device = fixture.Source.CreateCommand("""
      INSERT INTO device (id, kind, integration, name, enabled, generation)
      VALUES ($1::uuid, 'camera', 'onvif', 'camera', true, gen_random_uuid());
      """))
    {
      device.Parameters.AddWithValue(cameraId.ToString());
      await device.ExecuteNonQueryAsync();
    }

    await using var setup = fixture.Source.CreateCommand(
      "INSERT INTO camera_setup (camera_id, server_id) VALUES ($1::uuid, $2);");
    setup.Parameters.AddWithValue(cameraId.ToString());
    setup.Parameters.AddWithValue(serverId);
    await setup.ExecuteNonQueryAsync();
  }

  private static Task DeleteCameraAsync(Fixture fixture, Guid cameraId) =>
    ExecuteAsync(fixture.Source, "DELETE FROM device WHERE id = $1::uuid;", cameraId.ToString());

  private static async Task<DbIntegrationInstance> ReadInstanceAsync(
    Fixture fixture, string appId)
  {
    await using var db = await fixture.Factory.CreateDbContextAsync();
    return await db.IntegrationInstances.AsNoTracking().SingleAsync(i => i.AppId == appId);
  }

  private static async Task RegisterCameraAdapterAsync(Fixture fixture, string appId)
  {
    var status = await fixture.Registry.RegisterAsync(new RegisterIntegrationRequest
    {
      IntegrationId = "onvif",
      AppId = appId,
      ApiVersion = 1,
      Version = "0.1.0",
      ManifestJson = RegisteredCameraManifest,
    }, appId, default);
    Assert.True(status.Success);
  }

  private static async Task<Dictionary<string, IntegrationInstance>> ListAsync(
    Fixture fixture, params string[] appIds)
  {
    var response = await fixture.Registry.ListIntegrationInstancesAsync("onvif", default);
    return response.Instances
      .Where(instance => appIds.Contains(instance.AppId))
      .ToDictionary(instance => instance.AppId);
  }

  private static async Task DeleteOnvifTestRowsAsync(
    Fixture fixture, params string[] appIds)
  {
    foreach (var appId in appIds)
    {
      await ExecuteAsync(fixture.Source,
        "DELETE FROM integration_instance WHERE integration_id = 'onvif' AND app_id = $1;",
        appId);
      await ExecuteAsync(fixture.Source,
        "DELETE FROM integration_instance_placement WHERE app_id = $1;", appId);
    }
  }

  private static Task SetLastSeenAsync(Fixture fixture, string appId, DateTime value) =>
    ExecuteAsync(fixture.Source,
      "UPDATE integration_instance SET last_seen_at = $2 WHERE app_id = $1;", appId, value);

  private static async Task<bool> RegisterAsync(Fixture fixture, string appId)
  {
    var status = await fixture.Registry.RegisterAsync(new RegisterIntegrationRequest
    {
      IntegrationId = IntegrationId,
      AppId = appId,
      ApiVersion = 1,
      Version = "0.1.0",
      ManifestJson = ManifestFor(IntegrationId),
    }, appId, default);
    return status.Success;
  }

  private static Task<CreateDeviceResponse> CreateDeviceAsync(
    Fixture fixture, string? instanceAppId = null)
  {
    var request = new CreateDeviceRequest
    {
      Kind = Kind,
      Integration = IntegrationId,
      Name = "sensor",
      Generic = new GenericConfig
      {
        Fields = new Struct { Fields = { [LabelField] = Value.ForString("sensor-a") } },
      },
    };
    if (instanceAppId is not null)
      request.InstanceAppId = instanceAppId;

    return fixture.Devices.CreateAsync(request, default);
  }

  private static CreateIntegrationInstanceRequest Request(
    string integrationId,
    string appId,
    string? displayName = null,
    string? node = null,
    string? config = null) => new()
    {
      IntegrationId = integrationId,
      AppId = appId,
      DisplayName = displayName ?? string.Empty,
      PlacementNode = node ?? string.Empty,
      ConfigJson = config ?? string.Empty,
    };

  private static SetIntegrationInstanceDesiredStateRequest DesiredState(
    string appId, string state) => new()
    {
      IntegrationId = IntegrationId,
      AppId = appId,
      DesiredState = state,
    };

  private static DeleteIntegrationInstanceRequest Delete(string appId) => new()
  {
    IntegrationId = IntegrationId,
    AppId = appId,
  };

  private static async Task Rejects(StatusCode expected, Func<Task> action)
  {
    var error = await Assert.ThrowsAsync<RpcException>(action);
    Assert.Equal(expected, error.StatusCode);
  }

  private static string NewAppId() => "app-" + Guid.NewGuid().ToString("N")[..12];

  // A camera manifest an adapter would register; different from the builtin placeholder so the
  // replacement path is what is exercised.
  private static readonly string RegisteredCameraManifest = """
    {
      "integration": { "id": "onvif", "api_version": 1, "title_key": "integration.onvif" },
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
        "states": [{ "code": "NO_VIDEO", "class": "warning" }]
      }]
    }
    """;

  private static string ManifestFor(string integrationId, bool builtin = false) => $$"""
    {
      "integration": {
        "id": "{{integrationId}}",
        "api_version": 1,
        "builtin": {{(builtin ? "true" : "false")}},
        "title_key": "integration.{{integrationId}}",
        "instance": {
          "config": [
            { "name": "local_ip", "type": "string", "required": false },
            {
              "name": "poll_interval_seconds",
              "type": "integer",
              "required": true,
              "default_value": "{{PollInterval}}",
              "min": "1"
            }
          ]
        }
      },
      "kinds": [{
        "kind": "{{Kind}}",
        "title_key": "deviceKind.instSensor",
        "container": "root",
        "config_storage": "generic",
        "connection_loss_state": "OFFLINE",
        "identity": { "rule": "server" },
        "config": [{ "name": "{{LabelField}}", "type": "string", "required": true }]
      }]
    }
    """;
}
