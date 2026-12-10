using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Vms.Cfg;
using VmsDb;

namespace VmsCfg.Tests;

/// <summary>
/// The device registry in D1: a camera and a manifest-driven kind, the one-transaction camera
/// write, the revision rules and the instance assignment. Needs PostgreSQL; runs only when
/// VMS_CFG_TEST_DSN points at a scratch database.
/// </summary>
public class DeviceRegistryPostgresTests
{
  private const string ServerId = "d1-srv1";
  private const string OnvifAppId = "vmsonvif-d1-srv1";
  private const string IntegrationId = "d1test";
  private const string SensorKind = "d1_sensor";
  private const string LabelField = "label";

  private static readonly string? Dsn = Environment.GetEnvironmentVariable("VMS_CFG_TEST_DSN");

  private sealed class Fixture : IAsyncDisposable
  {
    public required NpgsqlDataSource Source { get; init; }
    public required IDbContextFactory<VmsCfgDbContext> DbFactory { get; init; }
    public required DeviceLifecycleService Devices { get; init; }
    public required DeviceRegistryStorage Storage { get; init; }
    public required IntegrationRegistry Integrations { get; init; }
    public required RecordingDeviceNotifier DeviceEvents { get; init; }
    public required RecordingConfigNotifier ConfigEvents { get; init; }

    public async ValueTask DisposeAsync() => await Source.DisposeAsync();
  }

  private sealed class RecordingDeviceNotifier : IDeviceConfigNotifier
  {
    public List<(string Kind, string Integration, IReadOnlyList<string> Ids, IReadOnlyList<string> Containers)> Calls { get; } = [];

    public Task NotifyAsync(
      string kind, string integration,
      IReadOnlyList<string> deviceIds, IReadOnlyList<string> containerIds,
      CancellationToken ct)
    {
      Calls.Add((kind, integration, deviceIds, containerIds));
      return Task.CompletedTask;
    }
  }

  private sealed class RecordingConfigNotifier : IConfigNotifier
  {
    public string PubSubName => "test";
    public List<string> Invalidated { get; } = [];
    public List<(string ServerId, string CameraId)> Notified { get; } = [];

    public void InvalidateFsCache(string cameraId) => Invalidated.Add(cameraId);

    public void NotifyCameraChanged(string serverId, string cameraId) =>
      Notified.Add((serverId, cameraId));

    public Task PublishServerConfigChangedAsync(
      string serverId, IReadOnlyList<string> cameraIds, CancellationToken ct) =>
      Task.CompletedTask;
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

    var source = new NpgsqlDataSourceBuilder(Dsn).Build();
    var options = new DbContextOptionsBuilder<VmsCfgDbContext>().UseNpgsql(source).Options;
    var factory = new PooledDbContextFactory<VmsCfgDbContext>(options);

    await EnsureServerAsync(source);

    var storage = new CameraStorage(
      source, factory, null!, null!, NullLogger<CameraStorage>.Instance);
    var integrations = new IntegrationRegistry(source, factory, NullLogger<IntegrationRegistry>.Instance);
    await integrations.EnsureBuiltinAsync(default);
    await EnsureOnvifInstanceAsync(source, factory);
    await ResetSensorIntegrationAsync(source);
    await RegisterSensorAsync(integrations);

    var deviceEvents = new RecordingDeviceNotifier();
    var configEvents = new RecordingConfigNotifier();
    var cameraConfig = new CameraConfigService(
      storage,
      new NodeRegistry(factory, storage, NullLogger<NodeRegistry>.Instance),
      new StorageDb(source),
      configEvents,
      factory,
      deviceEvents,
      NullLogger<CameraConfigService>.Instance);

    var registry = new DeviceRegistryStorage(source, factory);
    var devices = new DeviceLifecycleService(
      registry,
      factory,
      integrations,
      [new CameraLifecycleHandler(cameraConfig, storage), new ManifestDeviceLifecycleHandler(registry)],
      deviceEvents,
      NullLogger<DeviceLifecycleService>.Instance);

    return new Fixture
    {
      Source = source,
      DbFactory = factory,
      Devices = devices,
      Storage = registry,
      Integrations = integrations,
      DeviceEvents = deviceEvents,
      ConfigEvents = configEvents,
    };
  }

  private static async Task EnsureServerAsync(NpgsqlDataSource source)
  {
    await using var command = source.CreateCommand("""
      INSERT INTO media_server_node (server_id, fs_id, onvif_id, logger_id, name)
      VALUES ($1, 'd1-fs1', $2, 'd1-logger1', 'D1 node')
      ON CONFLICT (server_id) DO NOTHING;
      """);
    command.Parameters.AddWithValue(ServerId);
    command.Parameters.AddWithValue(OnvifAppId);
    await command.ExecuteNonQueryAsync();
  }

  private static async Task EnsureOnvifInstanceAsync(
    NpgsqlDataSource source, IDbContextFactory<VmsCfgDbContext> factory)
  {
    await using var db = await factory.CreateDbContextAsync();
    if (!await db.IntegrationInstances.AnyAsync(i =>
          i.IntegrationId == "onvif" && i.AppId == OnvifAppId))
    {
      db.IntegrationInstances.Add(new DbIntegrationInstance
      {
        IntegrationId = "onvif",
        AppId = OnvifAppId,
        Version = "0.1.0",
        LastSeenAt = DateTime.UtcNow,
      });
      await db.SaveChangesAsync();
    }
  }

  private static async Task ResetSensorIntegrationAsync(NpgsqlDataSource source)
  {
    await using var command = source.CreateCommand(
      "DELETE FROM integration_manifest WHERE integration_id = $1;");
    command.Parameters.AddWithValue(IntegrationId);
    await command.ExecuteNonQueryAsync();
  }

  private static async Task RegisterSensorAsync(IntegrationRegistry integrations)
  {
    var request = new RegisterIntegrationRequest
    {
      IntegrationId = IntegrationId,
      AppId = "d1-sensor-adapter",
      ApiVersion = 1,
      Version = "0.1.0",
      ManifestJson = SensorManifest,
    };
    await integrations.RegisterAsync(request, request.AppId, default);
  }

  private const string SensorManifest = """
    {
      "integration": { "id": "d1test", "api_version": 1 },
      "kinds": [{
        "kind": "d1_sensor",
        "title_key": "deviceKind.d1Sensor",
        "icon": "sensor",
        "container": "root",
        "config_storage": "generic",
        "config_schema_version": 1,
        "connection_loss_state": "OFFLINE",
        "identity": { "rule": "server" },
        "config": [
          { "name": "label", "type": "string", "required": true, "pattern": "^.{1,64}$" },
          { "name": "threshold", "type": "integer", "default_value": "10", "min": "0", "max": "1000" }
        ],
        "features": ["telemetry"],
        "capabilities": [],
        "extensions": [],
        "states": [{ "code": "D1_SENSOR_OPEN", "class": "warning" }],
        "object_types": [{ "kind": "probe", "title_key": "deviceObject.probe" }],
        "map": { "placeable": true, "children_placeable": false },
        "commands": [{ "id": "ping", "title_key": "command.ping", "idempotent": true, "params": [] }]
      }]
    }
    """;

  private static CameraSetup Camera(string id, string name = "Hall") => new()
  {
    CameraId = id,
    ServerId = ServerId,
    Name = name,
  };

  [Fact]
  public async Task TheMigrationSeedsACameraDeviceAndTheCameraWriteKeepsBothRows()
  {
    var f = await OpenAsync();
    if (f is null)
      return;
    await using var fixture = f;

    var cameraId = Guid.NewGuid().ToString();
    var created = await fixture.Devices.CreateAsync(new CreateDeviceRequest
    {
      Id = cameraId,
      Kind = DeviceKinds.Camera,
      Integration = DeviceKinds.Onvif,
      Name = "Hall",
      Camera = Camera(cameraId),
    }, default);

    Assert.Equal(cameraId, created.Device.Summary.Id);
    Assert.True(created.Device.Summary.Enabled);
    Assert.Equal(ServerId, created.Device.Summary.ContainerId);
    Assert.Equal("camera", created.Device.Summary.Kind);
    Assert.Equal(OnvifAppId, await AssignedAsync(fixture, cameraId));

    await using var db = await fixture.DbFactory.CreateDbContextAsync();
    Assert.True(await db.Devices.AnyAsync(d => d.Id == cameraId));
    Assert.True(await db.CameraSetups.AnyAsync(c => c.CameraId == cameraId));
    Assert.DoesNotContain(
      await db.CameraSetups.Where(c => c.CameraId == cameraId).Select(c => c.ServerId).ToListAsync(),
      s => string.IsNullOrEmpty(s));
  }

  [Fact]
  public async Task AnIdenticalCameraUpdateDoesNotMoveTheRevisionAndARealChangeMovesItOnce()
  {
    var f = await OpenAsync();
    if (f is null)
      return;
    await using var fixture = f;

    var cameraId = Guid.NewGuid().ToString();
    await fixture.Devices.CreateAsync(new CreateDeviceRequest
    {
      Id = cameraId,
      Kind = DeviceKinds.Camera,
      Integration = DeviceKinds.Onvif,
      Name = "Hall",
      Camera = Camera(cameraId),
    }, default);

    var afterCreate = await RevisionAsync(fixture, cameraId);

    var noOp = await fixture.Devices.UpdateAsync(new UpdateDeviceRequest
    {
      Id = cameraId,
      Camera = Camera(cameraId),
    }, default);
    Assert.Equal(afterCreate, noOp.Device.Summary.ConfigRevision);

    var renamed = await fixture.Devices.UpdateAsync(new UpdateDeviceRequest
    {
      Id = cameraId,
      Name = "Yard",
      Camera = Camera(cameraId, "Yard"),
    }, default);
    Assert.Equal(afterCreate + 1, renamed.Device.Summary.ConfigRevision);
  }

  [Fact]
  public async Task AManifestDrivenKindIsCreatedAndEditedWithoutAKindTable()
  {
    var f = await OpenAsync();
    if (f is null)
      return;
    await using var fixture = f;

    var created = await fixture.Devices.CreateAsync(new CreateDeviceRequest
    {
      Kind = SensorKind,
      Integration = IntegrationId,
      Name = "sensor",
      Generic = new GenericConfig
      {
        Fields = new Google.Protobuf.WellKnownTypes.Struct
        {
          Fields = { [LabelField] = Google.Protobuf.WellKnownTypes.Value.ForString("sensor-a") },
        },
      },
    }, default);

    var id = created.Device.Summary.Id;
    Assert.Equal(SensorKind, created.Device.Summary.Kind);
    Assert.Equal(IntegrationId, created.Device.Summary.Integration);
    Assert.Equal(10, created.Device.Generic.Fields.Fields["threshold"].NumberValue);
    Assert.Equal("d1-sensor-adapter", await AssignedAsync(fixture, id));

    var fetched = await fixture.Devices.GetAsync(id, default);
    Assert.True(fetched.Found);
    Assert.Equal("sensor-a", fetched.Device.Generic.Fields.Fields[LabelField].StringValue);

    var revision = fetched.Device.Summary.ConfigRevision;
    var same = await fixture.Devices.UpdateAsync(new UpdateDeviceRequest
    {
      Id = id,
      Generic = new GenericConfig
      {
        Fields = new Google.Protobuf.WellKnownTypes.Struct
        {
          Fields = { [LabelField] = Google.Protobuf.WellKnownTypes.Value.ForString("sensor-a") },
        },
      },
    }, default);
    Assert.Equal(revision, same.Device.Summary.ConfigRevision);

    var removed = await fixture.Devices.DeleteAsync(id, default);
    Assert.True(removed.Success);
    Assert.False((await fixture.Devices.GetAsync(id, default)).Found);
  }

  [Fact]
  public async Task ASecondInstanceDoesNotTakeOverAnAssignedDevice()
  {
    var f = await OpenAsync();
    if (f is null)
      return;
    await using var fixture = f;

    var created = await fixture.Devices.CreateAsync(new CreateDeviceRequest
    {
      Kind = SensorKind,
      Integration = IntegrationId,
      Name = "sensor",
      Generic = new GenericConfig
      {
        Fields = new Google.Protobuf.WellKnownTypes.Struct
        {
          Fields = { [LabelField] = Google.Protobuf.WellKnownTypes.Value.ForString("sensor-a") },
        },
      },
    }, default);

    var id = created.Device.Summary.Id;
    Assert.Equal("d1-sensor-adapter", await AssignedAsync(fixture, id));

    var second = new RegisterIntegrationRequest
    {
      IntegrationId = IntegrationId,
      AppId = "d1-sensor-adapter-b",
      ApiVersion = 1,
      Version = "0.1.0",
      ManifestJson = SensorManifest,
    };
    await fixture.Integrations.RegisterAsync(second, second.AppId, default);

    Assert.Equal("d1-sensor-adapter", await AssignedAsync(fixture, id));

    var route = await fixture.Integrations.ResolveRouteAsync(IntegrationId, id, default);
    Assert.Equal("d1-sensor-adapter", route.AppId);
    Assert.True(route.Available);
  }

  [Fact]
  public async Task EnablingAndDeletingACameraMoveTheRegistryAndTheCameraTogether()
  {
    var f = await OpenAsync();
    if (f is null)
      return;
    await using var fixture = f;

    var cameraId = Guid.NewGuid().ToString();
    await fixture.Devices.CreateAsync(new CreateDeviceRequest
    {
      Id = cameraId,
      Kind = DeviceKinds.Camera,
      Integration = DeviceKinds.Onvif,
      Name = "Hall",
      Camera = Camera(cameraId),
    }, default);

    await fixture.Devices.SetEnabledAsync(cameraId, false, default);
    var disabled = await SummaryAsync(fixture, cameraId);
    Assert.False(disabled.Enabled);

    await fixture.Devices.DeleteAsync(cameraId, default);

    await using var db = await fixture.DbFactory.CreateDbContextAsync();
    Assert.False(await db.Devices.AnyAsync(d => d.Id == cameraId));
    Assert.False(await db.CameraSetups.AnyAsync(c => c.CameraId == cameraId));
    Assert.Contains(fixture.ConfigEvents.Notified, n => n.CameraId == cameraId);
  }

  private static async Task<string?> AssignedAsync(Fixture fixture, string deviceId)
  {
    await using var db = await fixture.DbFactory.CreateDbContextAsync();
    return await db.Devices.AsNoTracking()
      .Where(d => d.Id == deviceId)
      .Select(d => d.InstanceAppId)
      .FirstAsync();
  }

  private static async Task<ulong> RevisionAsync(Fixture fixture, string deviceId)
  {
    await using var db = await fixture.DbFactory.CreateDbContextAsync();
    return (ulong)await db.Devices.AsNoTracking()
      .Where(d => d.Id == deviceId)
      .Select(d => d.ConfigRevision)
      .FirstAsync();
  }

  private static async Task<DeviceSummary> SummaryAsync(Fixture fixture, string deviceId)
  {
    var page = await fixture.Devices.ListAsync(
      new ListDevicesRequest { Kind = DeviceKinds.Camera, PageSize = 500 }, default);
    return page.Devices.Single(d => d.Id == deviceId);
  }
}
