using Google.Protobuf.WellKnownTypes;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Vms.Cfg;
using VmsDb;

namespace VmsCfg.Tests;

/// <summary>
/// The instance assignment is a decision two transactions can race for: a device being created and
/// the first instance registering. The per-integration advisory lock must leave exactly one
/// assignment, never a device that both committed as unassigned. Needs PostgreSQL.
/// </summary>
[Collection("VmsCfgPostgres")]
public class DeviceAssignmentConcurrencyPostgresTests
{
  private const string IntegrationId = "d1conc";
  private const string Kind = "d1_conc_sensor";
  private const string LabelField = "label";
  private const string InstanceA = "d1conc-a";
  private const string InstanceB = "d1conc-b";

  private static readonly string? Dsn = Environment.GetEnvironmentVariable("VMS_CFG_TEST_DSN");

  private sealed class Fixture : IAsyncDisposable
  {
    public required NpgsqlDataSource Source { get; init; }
    public required DeviceLifecycleService Devices { get; init; }
    public required IntegrationRegistry Integrations { get; init; }

    public async ValueTask DisposeAsync() => await Source.DisposeAsync();
  }

  private sealed class SilentNotifier : IDeviceConfigNotifier
  {
    public Task NotifyAsync(
      string kind, string integration,
      IReadOnlyList<string> deviceIds, IReadOnlyList<string> containerIds,
      CancellationToken ct) => Task.CompletedTask;
  }

  private const string Manifest = """
    {
      "integration": { "id": "d1conc", "api_version": 1 },
      "kinds": [{
        "kind": "d1_conc_sensor",
        "title_key": "deviceKind.d1ConcSensor",
        "icon": "sensor",
        "container": "root",
        "config_storage": "generic",
        "config_schema_version": 1,
        "connection_loss_state": "OFFLINE",
        "identity": { "rule": "server" },
        "config": [{ "name": "label", "type": "string", "required": true }],
        "features": [],
        "capabilities": [],
        "extensions": [],
        "states": [],
        "object_types": [{ "kind": "probe", "title_key": "deviceObject.probe" }],
        "map": { "placeable": false, "children_placeable": false },
        "commands": []
      }]
    }
    """;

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

    var source = new NpgsqlDataSourceBuilder(Dsn).Build();
    var options = new DbContextOptionsBuilder<VmsCfgDbContext>().UseNpgsql(source).Options;
    var factory = new PooledDbContextFactory<VmsCfgDbContext>(options);
    var storage = new DeviceRegistryStorage(source, factory);
    var integrations = new IntegrationRegistry(source, factory, NullLogger<IntegrationRegistry>.Instance);
    await integrations.EnsureBuiltinAsync(default);

    var devices = new DeviceLifecycleService(
      storage,
      factory,
      integrations,
      [new ManifestDeviceLifecycleHandler(storage)],
      new SilentNotifier(),
      NullLogger<DeviceLifecycleService>.Instance);

    return new Fixture { Source = source, Devices = devices, Integrations = integrations };
  }

  private static Task<OperationStatus> RegisterAsync(Fixture fixture, string appId) =>
    fixture.Integrations.RegisterAsync(new RegisterIntegrationRequest
    {
      IntegrationId = IntegrationId,
      AppId = appId,
      ApiVersion = 1,
      Version = "0.1.0",
      ManifestJson = Manifest,
    }, appId, default);

  private static Task<CreateDeviceResponse> CreateAsync(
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

  [Fact]
  public async Task AConcurrentCreateAndFirstRegistrationLeaveOneAssignment()
  {
    var f = await OpenAsync();
    if (f is null)
      return;
    await using var fixture = f;

    // The manifest exists, but no instance does: the state right before an adapter's first start.
    await RegisterAsync(fixture, InstanceA);
    await using (var command = fixture.Source.CreateCommand(
      "DELETE FROM integration_instance WHERE integration_id = $1;"))
    {
      command.Parameters.AddWithValue(IntegrationId);
      await command.ExecuteNonQueryAsync();
    }

    var create = CreateAsync(fixture);
    var register = RegisterAsync(fixture, InstanceA);
    await Task.WhenAll(create, register);

    var created = await create;
    Assert.Equal(InstanceA, await AssignedAsync(fixture, created.Device.Summary.Id));
  }

  [Fact]
  public async Task AnExplicitAssignmentSurvivesAConcurrentRegistration()
  {
    var f = await OpenAsync();
    if (f is null)
      return;
    await using var fixture = f;

    await RegisterAsync(fixture, InstanceA);
    await RegisterAsync(fixture, InstanceB);
    var created = await CreateAsync(fixture, InstanceA);
    var id = created.Device.Summary.Id;
    Assert.Equal(InstanceA, await AssignedAsync(fixture, id));

    var assign = fixture.Devices.UpdateAsync(new UpdateDeviceRequest
    {
      Id = id,
      InstanceAppId = InstanceB,
    }, default);
    var registerAgain = RegisterAsync(fixture, InstanceB);
    await Task.WhenAll(assign, registerAgain);
    await assign;

    Assert.Equal(InstanceB, await AssignedAsync(fixture, id));
  }

  private static async Task<string?> AssignedAsync(Fixture fixture, string deviceId)
  {
    await using var command = fixture.Source.CreateCommand(
      "SELECT instance_app_id FROM device WHERE id = $1::uuid;");
    command.Parameters.AddWithValue(deviceId);
    return (string?)await command.ExecuteScalarAsync();
  }
}
