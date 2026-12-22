using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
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
  private const string DeletionPrefix = "d1conc-del-";

  // A bound on the deletion reaching the lock, not a bet on how fast it is: the poll below reads
  // the waiting lock out of PostgreSQL, so a slow machine only makes the wait longer.
  private static readonly TimeSpan LockWaitTimeout = TimeSpan.FromSeconds(10);
  private static readonly TimeSpan LockPollInterval = TimeSpan.FromMilliseconds(20);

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

    public Task NotifyCameraConfigAsync(
      IReadOnlyList<string> cameraIds,
      IReadOnlyDictionary<string, string>? oldServerIdsByCamera,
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
      new NoPurgeNotifier(),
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

  // A device's creation and the deletion of the instance it names are two transactions on the
  // same rows. Without the shared assignment lock the deletion's device check runs before the
  // create commits, and the instance_app_id foreign key then silently clears the assignment of
  // the device the user created for that instance.
  [Fact]
  public async Task ADeletionCannotClearTheAssignmentOfADeviceBeingCreated()
  {
    var f = await OpenAsync();
    if (f is null) return;
    await using var fixture = f;

    // The manifest, then a stopped definition no process is heartbeating: deletion would be
    // allowed if no device existed.
    await RegisterAsync(fixture, InstanceA);
    var appId = DeletionPrefix + Guid.NewGuid().ToString("N")[..8];
    await fixture.Integrations.CreateInstanceAsync(new CreateIntegrationInstanceRequest
    {
      IntegrationId = IntegrationId,
      AppId = appId,
    }, default);
    await fixture.Integrations.SetDesiredStateAsync(new SetIntegrationInstanceDesiredStateRequest
    {
      IntegrationId = IntegrationId,
      AppId = appId,
      DesiredState = DbIntegrationInstance.DesiredStopped,
    }, default);

    var deviceId = Guid.NewGuid();
    try
    {
      // A create in flight: it holds the assignment lock and its device row is not committed yet.
      await using var creating = await fixture.Source.OpenConnectionAsync();
      await using var transaction = await creating.BeginTransactionAsync();
      await IntegrationLocks.AcquireDeviceAssignmentAsync(
        creating, transaction, IntegrationId, default);
      await using (var insert = new NpgsqlCommand("""
        INSERT INTO device (id, kind, integration, name, enabled, generation, instance_app_id)
        VALUES ($1::uuid, $2, $3, 'sensor', true, gen_random_uuid(), $4);
        """, creating, transaction))
      {
        insert.Parameters.AddWithValue(deviceId.ToString());
        insert.Parameters.AddWithValue(Kind);
        insert.Parameters.AddWithValue(IntegrationId);
        insert.Parameters.AddWithValue(appId);
        await insert.ExecuteNonQueryAsync();
      }

      var deletion = fixture.Integrations.DeleteInstanceAsync(new DeleteIntegrationInstanceRequest
      {
        IntegrationId = IntegrationId,
        AppId = appId,
      }, default);

      var blocked = await WaitUntilBlockedOnAssignmentAsync(fixture, IntegrationId);

      await transaction.CommitAsync();

      Assert.True(blocked, "the deletion never waited on the assignment lock");

      // The committed device now owns the instance, so the deletion has to refuse.
      await Assert.ThrowsAsync<RpcException>(() => deletion);
      Assert.Equal(appId, await AssignedAsync(fixture, deviceId.ToString()));
    }
    finally
    {
      await ExecuteAsync(fixture, "DELETE FROM device WHERE id = $1::uuid;", deviceId.ToString());
      await ExecuteAsync(fixture,
        "DELETE FROM integration_instance WHERE app_id = $1;", appId);
    }
  }

  private static async Task ExecuteAsync(
    Fixture fixture, string sql, params object[] parameters)
  {
    await using var command = fixture.Source.CreateCommand(sql);
    foreach (var parameter in parameters)
      command.Parameters.AddWithValue(parameter);
    await command.ExecuteNonQueryAsync();
  }

  // A deletion that is merely slow has not been proven to synchronise. Wait for PostgreSQL to
  // report an ungranted advisory lock on this integration's key: the two-argument form stores its
  // arguments as classid/objid with objsubid 2. Only a lock a backend is waiting for is listed.
  private static async Task<bool> WaitUntilBlockedOnAssignmentAsync(
    Fixture fixture, string integrationId)
  {
    var deadline = DateTime.UtcNow + LockWaitTimeout;
    while (DateTime.UtcNow < deadline)
    {
      await using var command = fixture.Source.CreateCommand("""
        SELECT EXISTS (
          SELECT 1
          FROM pg_locks l
          WHERE l.locktype = 'advisory'
            AND NOT l.granted
            AND l.database = (SELECT oid FROM pg_database WHERE datname = current_database())
            AND l.classid = hashtext('device_assignment')::oid
            AND l.objid = hashtext($1)::oid
            AND l.objsubid = 2);
        """);
      command.Parameters.AddWithValue(integrationId);
      if (await command.ExecuteScalarAsync() is true)
        return true;

      await Task.Delay(LockPollInterval);
    }

    return false;
  }

  private static async Task<string?> AssignedAsync(Fixture fixture, string deviceId)
  {
    await using var command = fixture.Source.CreateCommand(
      "SELECT instance_app_id FROM device WHERE id = $1::uuid;");
    command.Parameters.AddWithValue(deviceId);
    return (string?)await command.ExecuteScalarAsync();
  }
}
