using Grpc.Core;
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
[Collection("VmsCfgPostgres")]
public class DeviceRegistryPostgresTests
{
  private const string ServerId = "d1-srv1";
  private const string FsId = "d1-fs1";
  private const string OnvifAppId = "vmsonvif-d1-srv1";
  private const string IntegrationId = "d1test";
  private const string SensorKind = "d1_sensor";
  private const string PanelKind = "d1_panel";
  private const string LabelField = "label";
  private const int PageSize = 2;

  private static readonly string? Dsn = Environment.GetEnvironmentVariable("VMS_CFG_TEST_DSN");

  private sealed class Fixture : IAsyncDisposable
  {
    public required NpgsqlDataSource Source { get; init; }
    public required IDbContextFactory<VmsCfgDbContext> DbFactory { get; init; }
    public required DeviceLifecycleService Devices { get; init; }
    public required DeviceRegistryStorage Storage { get; init; }
    public required CameraStorage Camera { get; init; }
    public required IntegrationRegistry Integrations { get; init; }
    public required RecordingDeviceNotifier DeviceEvents { get; init; }
    public required RecordingPurgeNotifier PurgeEvents { get; init; }

    public async ValueTask DisposeAsync() => await Source.DisposeAsync();
  }

  private sealed class RecordingDeviceNotifier : IDeviceConfigNotifier
  {
    public List<(string Kind, string Integration, IReadOnlyList<string> Ids, IReadOnlyList<string> Containers)> Calls { get; } = [];
    public List<(IReadOnlyList<string> CameraIds, IReadOnlyDictionary<string, string>? OldServers)> CameraCalls { get; } = [];

    public Task NotifyAsync(
      string kind, string integration,
      IReadOnlyList<string> deviceIds, IReadOnlyList<string> containerIds,
      CancellationToken ct)
    {
      Calls.Add((kind, integration, deviceIds, containerIds));
      return Task.CompletedTask;
    }

    public Task NotifyCameraConfigAsync(
      IReadOnlyList<string> cameraIds,
      IReadOnlyDictionary<string, string>? oldServerIdsByCamera,
      CancellationToken ct)
    {
      CameraCalls.Add((cameraIds, oldServerIdsByCamera));
      return Task.CompletedTask;
    }
  }

  private sealed class RecordingPurgeNotifier : IDevicePurgeNotifier
  {
    public List<(string Kind, string Id)> Calls { get; } = [];

    public Task NotifyAsync(string kind, string id, CancellationToken ct)
    {
      Calls.Add((kind, id));
      return Task.CompletedTask;
    }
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

    var siteProfile = DeploymentProfile.FromRole("site", null);
    var storage = new CameraStorage(
      source, factory, null!, null!, NullLogger<CameraStorage>.Instance, siteProfile);
    var integrations = new IntegrationRegistry(source, factory, NullLogger<IntegrationRegistry>.Instance);
    await integrations.EnsureBuiltinAsync(default);
    await EnsureOnvifInstanceAsync(source, factory);
    await ResetSensorIntegrationAsync(source);
    await RegisterSensorAsync(integrations);

    var deviceEvents = new RecordingDeviceNotifier();
    var purgeEvents = new RecordingPurgeNotifier();
    var cameraConfig = new CameraConfigService(
      storage,
      new NodeRegistry(factory, storage, NullLogger<NodeRegistry>.Instance),
      new StorageDb(factory),
      factory,
      deviceEvents,
      NullLogger<CameraConfigService>.Instance,
      siteProfile);

    var registry = new DeviceRegistryStorage(source, factory);
    var devices = new DeviceLifecycleService(
      registry,
      factory,
      integrations,
      [new CameraLifecycleHandler(cameraConfig, storage), new ManifestDeviceLifecycleHandler(registry)],
      deviceEvents,
      purgeEvents,
      NullLogger<DeviceLifecycleService>.Instance,
      siteProfile);

    return new Fixture
    {
      Source = source,
      DbFactory = factory,
      Devices = devices,
      Storage = registry,
      Camera = storage,
      Integrations = integrations,
      DeviceEvents = deviceEvents,
      PurgeEvents = purgeEvents,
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
      }, {
        "kind": "d1_panel",
        "title_key": "deviceKind.d1Panel",
        "icon": "panel",
        "container": "root",
        "config_storage": "generic",
        "config_schema_version": 1,
        "connection_loss_state": "OFFLINE",
        "identity": { "rule": "uuid5", "namespace": "panel", "fields": ["label"] },
        "config": [
          { "name": "label", "type": "string", "required": true, "pattern": "^.{1,64}$" }
        ],
        "features": [],
        "capabilities": [],
        "extensions": [],
        "states": [],
        "object_types": [{ "kind": "zone", "title_key": "deviceObject.zone" }],
        "map": { "placeable": true, "children_placeable": false },
        "commands": []
      }]
    }
    """;

  private static CameraSetup Camera(string id, string name = "Hall", string? serverId = null) => new()
  {
    CameraId = id,
    ServerId = serverId ?? ServerId,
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
  public async Task MovingACameraThroughUpdateDeviceIsRefusedByTheSiteMoveOperation()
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

    var newNode = await CreateServerAsync(fixture);
    fixture.DeviceEvents.Calls.Clear();

    var refused = await Assert.ThrowsAsync<RpcException>(() => fixture.Devices.UpdateAsync(
      new UpdateDeviceRequest
      {
        Id = cameraId,
        Camera = Camera(cameraId, serverId: newNode),
      }, default));
    Assert.Equal(StatusCode.FailedPrecondition, refused.StatusCode);
    Assert.Contains("BeginCameraMove", refused.Status.Detail);
    await using (var command = fixture.Source.CreateCommand(
      "SELECT server_id FROM camera_setup WHERE camera_id = $1::uuid;"))
    {
      command.Parameters.AddWithValue(cameraId);
      Assert.Equal(ServerId, await command.ExecuteScalarAsync() as string);
    }
    Assert.Empty(fixture.DeviceEvents.Calls);
  }

  [Fact]
  public async Task ANewCameraDeclarationCancelsAnUnfinishedMove()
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
    var newNode = await CreateServerAsync(fixture);
    await using (var storage = fixture.Source.CreateCommand("""
      INSERT INTO storage (storage_id, root_path, reserved_bytes, disabled, owner_server_id, local_storage_id)
      VALUES ($1::uuid, $2, 1000, false, $3, $4::uuid);
      """))
    {
      storage.Parameters.AddWithValue(Guid.NewGuid().ToString());
      storage.Parameters.AddWithValue("/tmp/move-target-" + Guid.NewGuid().ToString("N"));
      storage.Parameters.AddWithValue(newNode);
      storage.Parameters.AddWithValue(Guid.NewGuid().ToString());
      await storage.ExecuteNonQueryAsync();
    }
    // The target node runs its own ONVIF instance, placed on that node.
    await using (var instance = fixture.Source.CreateCommand("""
      INSERT INTO integration_instance (
        integration_id, app_id, display_name, desired_state, managed_by)
      VALUES ('onvif', $1, $2, 'running', 'builtin');
      """))
    {
      instance.Parameters.AddWithValue(newNode + "-onvif");
      instance.Parameters.AddWithValue(newNode);
      await instance.ExecuteNonQueryAsync();
    }
    await using (var placement = fixture.Source.CreateCommand("""
      INSERT INTO integration_instance_placement (app_id, deployment_node)
      VALUES ($1, $2);
      """))
    {
      placement.Parameters.AddWithValue(newNode + "-onvif");
      placement.Parameters.AddWithValue(newNode);
      await placement.ExecuteNonQueryAsync();
    }
    var moves = new CameraMoveService(
      fixture.DbFactory, fixture.DeviceEvents, NullLogger<CameraMoveService>.Instance);
    var move = await moves.BeginAsync(cameraId, newNode, [], CancellationToken.None);
    Assert.Equal(CameraMovePhases.StoppingOld, move.Phase);

    var renamed = await fixture.Devices.UpdateAsync(new UpdateDeviceRequest
    {
      Id = cameraId,
      Name = "Hall renamed",
      Camera = Camera(cameraId, "Hall renamed"),
    }, default);
    Assert.Equal("Hall renamed", renamed.Device.Summary.Name);
    var cancelled = (await moves.GetAsync(move.MoveId, null, CancellationToken.None))!;
    Assert.Equal(CameraMovePhases.Cancelled, cancelled.Phase);
    await using (var command = fixture.Source.CreateCommand("""
      SELECT assignment_revision, server_id FROM camera_setup WHERE camera_id = $1::uuid;
      """))
    {
      command.Parameters.AddWithValue(cameraId);
      await using var reader = await command.ExecuteReaderAsync();
      Assert.True(await reader.ReadAsync());
      Assert.Equal(3L, reader.GetInt64(0));
      Assert.Equal(ServerId, reader.GetString(1));
    }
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

    var trashed = await fixture.Devices.TrashAsync(id, default);
    Assert.True(trashed.Success);
    Assert.False((await fixture.Devices.GetAsync(id, default)).Found);

    var restored = await fixture.Devices.RestoreAsync(id, default);
    Assert.True(restored.Success);
    Assert.True((await fixture.Devices.GetAsync(id, default)).Found);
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
  public async Task TrashingACameraKeepsItsConfigurationAndAnnouncesTheNode()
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

    fixture.DeviceEvents.Calls.Clear();
    await fixture.Devices.TrashAsync(cameraId, default);

    await using var db = await fixture.DbFactory.CreateDbContextAsync();
    var row = await db.Devices.AsNoTracking().SingleAsync(d => d.Id == cameraId);
    Assert.Equal(DeviceStatuses.Trashed, row.Status);
    Assert.NotNull(row.TrashedAt);
    Assert.True(await db.CameraSetups.AnyAsync(c => c.CameraId == cameraId));
    // Trashing a camera on a node still names that node, so video_srv stops recording it.
    var trashed = Assert.Single(fixture.DeviceEvents.Calls);
    Assert.Equal([cameraId], trashed.Ids);
    Assert.Equal([ServerId], trashed.Containers);

    fixture.DeviceEvents.Calls.Clear();
    await fixture.Devices.RestoreAsync(cameraId, default);
    var restored = await SummaryAsync(fixture, cameraId);
    Assert.False(restored.Enabled);
    var restoredCall = Assert.Single(fixture.DeviceEvents.Calls);
    Assert.Equal([cameraId], restoredCall.Ids);
    Assert.Equal([ServerId], restoredCall.Containers);
  }

  [Fact]
  public async Task ARuntimeArmingWriteDoesNotMoveTheRevisionNorAnnounceConfiguration()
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

    var revision = await RevisionAsync(fixture, cameraId);
    fixture.DeviceEvents.Calls.Clear();

    await fixture.Camera.SetCameraEffectiveArmedAsync(cameraId, true, default);

    Assert.Equal(revision, await RevisionAsync(fixture, cameraId));
    Assert.Empty(fixture.DeviceEvents.Calls);
  }

  [Fact]
  public async Task ListDevicesPagesByNameAndReportsTheContainer()
  {
    var f = await OpenAsync();
    if (f is null)
      return;
    await using var fixture = f;

    var serverId = await CreateServerAsync(fixture);
    var prefix = "cam-" + Guid.NewGuid().ToString("N")[..8];
    var names = new[] { $"{prefix}-alpha", $"{prefix}-bravo", $"{prefix}-charlie" };
    var byName = new Dictionary<string, string>(StringComparer.Ordinal);
    foreach (var name in names)
    {
      var cameraId = Guid.NewGuid().ToString();
      await fixture.Devices.CreateAsync(new CreateDeviceRequest
      {
        Id = cameraId,
        Kind = DeviceKinds.Camera,
        Integration = DeviceKinds.Onvif,
        Name = name,
        Camera = Camera(cameraId, name, serverId),
      }, default);
      byName[name] = cameraId;
    }

    var all = await AllAsync(fixture, new ListDevicesRequest
    {
      Kind = DeviceKinds.Camera,
      ContainerId = serverId,
      OrderBy = "name",
      PageSize = PageSize,
    });

    Assert.All(all, device => Assert.Equal(serverId, device.ContainerId));
    Assert.True(all.Count > PageSize, "the page size must have split the list");
    Assert.Equal(
      names.Select(name => byName[name]),
      all.Select(device => device.Id));
    Assert.Equal(names.Length, all.Select(device => device.Id).Distinct().Count());
  }

  [Fact]
  public async Task AnIdWalkDoesNotSkipADeviceRenamedBetweenPages()
  {
    var f = await OpenAsync();
    if (f is null)
      return;
    await using var fixture = f;

    var serverId = await CreateServerAsync(fixture);
    var prefix = "id-" + Guid.NewGuid().ToString("N")[..8];
    var ids = new List<string>();
    foreach (var name in new[] { $"{prefix}-a", $"{prefix}-b", $"{prefix}-c" })
    {
      var cameraId = Guid.NewGuid().ToString();
      await fixture.Devices.CreateAsync(new CreateDeviceRequest
      {
        Id = cameraId,
        Kind = DeviceKinds.Camera,
        Integration = DeviceKinds.Onvif,
        Name = name,
        Camera = Camera(cameraId, name, serverId),
      }, default);
      ids.Add(cameraId);
    }

    var first = await fixture.Devices.ListAsync(new ListDevicesRequest
    {
      Kind = DeviceKinds.Camera,
      ContainerId = serverId,
      OrderBy = "id",
      PageSize = PageSize,
    }, default);
    Assert.Equal(PageSize, first.Devices.Count);
    Assert.False(string.IsNullOrEmpty(first.NextPageToken));

    var pending = ids.Except(first.Devices.Select(device => device.Id)).Single();

    // A name-ordered cursor would now sit past this device; an id-ordered one must not.
    await fixture.Devices.UpdateAsync(new UpdateDeviceRequest
    {
      Id = pending,
      Name = $"{prefix}-000",
    }, default);

    var second = await fixture.Devices.ListAsync(new ListDevicesRequest
    {
      Kind = DeviceKinds.Camera,
      ContainerId = serverId,
      OrderBy = "id",
      PageSize = PageSize,
      PageToken = first.NextPageToken,
    }, default);

    Assert.Contains(second.Devices, device => device.Id == pending);
    Assert.Equal(
      ids.Count,
      first.Devices.Select(device => device.Id)
        .Concat(second.Devices.Select(device => device.Id))
        .Distinct()
        .Count());
  }

  [Fact]
  public async Task ListDevicesSearchesByNameAndWithoutAContainer()
  {
    var f = await OpenAsync();
    if (f is null)
      return;
    await using var fixture = f;

    var serverId = await CreateServerAsync(fixture);
    var prefix = "Find-" + Guid.NewGuid().ToString("N")[..8];
    var names = new[] { $"{prefix} Lobby North", $"{prefix} lobby south", $"{prefix} Yard" };
    var cameraIds = new List<string>();
    foreach (var name in names)
    {
      var cameraId = Guid.NewGuid().ToString();
      await fixture.Devices.CreateAsync(new CreateDeviceRequest
      {
        Id = cameraId,
        Kind = DeviceKinds.Camera,
        Integration = DeviceKinds.Onvif,
        Name = name,
        Camera = Camera(cameraId, name, serverId),
      }, default);
      cameraIds.Add(cameraId);
    }

    var unassignedName = $"{prefix} Lobby Sensor";
    var sensor = await fixture.Devices.CreateAsync(new CreateDeviceRequest
    {
      Kind = SensorKind,
      Integration = IntegrationId,
      Name = unassignedName,
      Generic = Labeled(unassignedName),
    }, default);

    // The search is case-insensitive and matches a substring, not a prefix.
    var lobby = await fixture.Devices.ListAsync(new ListDevicesRequest
    {
      Name = $"{prefix} lobby",
      PageSize = 100,
    }, default);
    Assert.Contains(lobby.Devices, device => device.Id == cameraIds[0]);
    Assert.Contains(lobby.Devices, device => device.Id == cameraIds[1]);
    Assert.DoesNotContain(lobby.Devices, device => device.Id == cameraIds[2]);

    // The kind narrows the same search, which is how the palette narrows cameras.
    var lobbyCameras = await fixture.Devices.ListAsync(new ListDevicesRequest
    {
      Kind = DeviceKinds.Camera,
      Name = $"{prefix} lobby",
      PageSize = 100,
    }, default);
    Assert.Equal(
      new[] { cameraIds[0], cameraIds[1] }.OrderBy(id => id, StringComparer.Ordinal),
      lobbyCameras.Devices.Select(device => device.Id).OrderBy(id => id, StringComparer.Ordinal));

    // "Without a container" is the palette's "no server" group: a sensor has none, a camera does.
    var withoutContainer = await fixture.Devices.ListAsync(new ListDevicesRequest
    {
      Name = $"{prefix} lobby",
      Unassigned = true,
      PageSize = 100,
    }, default);
    Assert.Contains(withoutContainer.Devices, device => device.Id == sensor.Device.Summary.Id);
    Assert.DoesNotContain(withoutContainer.Devices, device => device.Id == cameraIds[0]);
    Assert.All(withoutContainer.Devices, device => Assert.True(string.IsNullOrEmpty(device.ContainerId)));
  }

  [Fact]
  public async Task ClearingTheAssignmentLeavesTheDeviceWaitingForAnAdapter()
  {
    var f = await OpenAsync();
    if (f is null)
      return;
    await using var fixture = f;

    var created = await SensorAsync(fixture, "sensor-a");
    var id = created.Device.Summary.Id;
    Assert.Equal("d1-sensor-adapter", await AssignedAsync(fixture, id));

    await fixture.Devices.UpdateAsync(new UpdateDeviceRequest
    {
      Id = id,
      ClearInstanceAssignment = true,
    }, default);
    Assert.Null(await AssignedAsync(fixture, id));

    // A sole registered instance answers the route while the device waits to be assigned again.
    var route = await fixture.Integrations.ResolveRouteAsync(IntegrationId, id, default);
    Assert.Equal("d1-sensor-adapter", route.AppId);
    Assert.True(route.Available);

    var empty = await Assert.ThrowsAsync<RpcException>(() => fixture.Devices.UpdateAsync(
      new UpdateDeviceRequest { Id = id, InstanceAppId = string.Empty }, default));
    Assert.Equal(StatusCode.InvalidArgument, empty.StatusCode);
    Assert.Null(await AssignedAsync(fixture, id));

    await fixture.Devices.UpdateAsync(new UpdateDeviceRequest
    {
      Id = id,
      InstanceAppId = "d1-sensor-adapter",
    }, default);
    Assert.Equal("d1-sensor-adapter", await AssignedAsync(fixture, id));
  }

  [Fact]
  public async Task ListDevicesFiltersByTheAssignedInstance()
  {
    var f = await OpenAsync();
    if (f is null)
      return;
    await using var fixture = f;

    const string secondAppId = "d1-sensor-adapter-2";
    await fixture.Integrations.RegisterAsync(new RegisterIntegrationRequest
    {
      IntegrationId = IntegrationId,
      AppId = secondAppId,
      ApiVersion = 1,
      Version = "0.1.0",
      ManifestJson = SensorManifest,
    }, secondAppId, default);

    var first = await fixture.Devices.CreateAsync(new CreateDeviceRequest
    {
      Kind = SensorKind,
      Integration = IntegrationId,
      Name = "sensor",
      Generic = Labeled("assigned-first-" + Guid.NewGuid().ToString("N")[..8]),
      InstanceAppId = "d1-sensor-adapter",
    }, default);
    var second = await fixture.Devices.CreateAsync(new CreateDeviceRequest
    {
      Kind = SensorKind,
      Integration = IntegrationId,
      Name = "sensor",
      Generic = Labeled("assigned-second-" + Guid.NewGuid().ToString("N")[..8]),
      InstanceAppId = secondAppId,
    }, default);

    var firsts = await AllAsync(fixture, new ListDevicesRequest
    {
      Kind = SensorKind,
      Integration = IntegrationId,
      InstanceAppId = "d1-sensor-adapter",
    });
    Assert.Contains(firsts, device => device.Id == first.Device.Summary.Id);
    Assert.DoesNotContain(firsts, device => device.Id == second.Device.Summary.Id);

    var everyOne = await AllAsync(fixture, new ListDevicesRequest
    {
      Kind = SensorKind,
      Integration = IntegrationId,
    });
    Assert.Contains(everyOne, device => device.Id == first.Device.Summary.Id);
    Assert.Contains(everyOne, device => device.Id == second.Device.Summary.Id);
  }

  [Fact]
  public async Task AnUpdateWithAStaleRevisionIsRejectedAndWritesNothing()
  {
    var f = await OpenAsync();
    if (f is null)
      return;
    await using var fixture = f;

    var label = "sensor-" + Guid.NewGuid().ToString("N")[..8];
    var created = await SensorAsync(fixture, label);
    var id = created.Device.Summary.Id;
    var revision = await RevisionAsync(fixture, id);

    var moved = await fixture.Devices.UpdateAsync(new UpdateDeviceRequest
    {
      Id = id,
      ExpectedConfigRevision = revision,
      Generic = Labeled(label + "-b"),
    }, default);
    Assert.Equal(revision + 1, moved.Device.Summary.ConfigRevision);

    var stale = await Assert.ThrowsAsync<RpcException>(() => fixture.Devices.UpdateAsync(
      new UpdateDeviceRequest
      {
        Id = id,
        ExpectedConfigRevision = revision,
        Generic = Labeled(label + "-c"),
      }, default));
    Assert.Equal(StatusCode.Aborted, stale.StatusCode);

    var stored = await fixture.Devices.GetAsync(id, default);
    Assert.Equal(
      label + "-b", stored.Device.Generic.Fields.Fields[LabelField].StringValue);
    Assert.Equal(revision + 1, await RevisionAsync(fixture, id));
  }

  [Fact]
  public async Task IdentityAndConfigurationAreValidatedBeforeAWrite()
  {
    var f = await OpenAsync();
    if (f is null)
      return;
    await using var fixture = f;

    var withCallerId = await Assert.ThrowsAsync<RpcException>(() => fixture.Devices.CreateAsync(
      new CreateDeviceRequest
      {
        Id = Guid.NewGuid().ToString(),
        Kind = SensorKind,
        Integration = IntegrationId,
        Name = "sensor",
        Generic = Labeled("sensor-a"),
      }, default));
    Assert.Equal(StatusCode.InvalidArgument, withCallerId.StatusCode);

    var missingLabel = await Assert.ThrowsAsync<RpcException>(() => fixture.Devices.CreateAsync(
      new CreateDeviceRequest
      {
        Kind = SensorKind,
        Integration = IntegrationId,
        Name = "sensor",
        Generic = new GenericConfig { Fields = new Google.Protobuf.WellKnownTypes.Struct() },
      }, default));
    Assert.Equal(StatusCode.InvalidArgument, missingLabel.StatusCode);

    var cameraWithGeneric = await Assert.ThrowsAsync<RpcException>(() => fixture.Devices.CreateAsync(
      new CreateDeviceRequest
      {
        Id = Guid.NewGuid().ToString(),
        Kind = DeviceKinds.Camera,
        Integration = DeviceKinds.Onvif,
        Name = "Hall",
        Generic = Labeled("hall"),
      }, default));
    Assert.Equal(StatusCode.InvalidArgument, cameraWithGeneric.StatusCode);

    var sensorWithCamera = await Assert.ThrowsAsync<RpcException>(() => fixture.Devices.CreateAsync(
      new CreateDeviceRequest
      {
        Kind = SensorKind,
        Integration = IntegrationId,
        Name = "sensor",
        Camera = Camera(Guid.NewGuid().ToString()),
      }, default));
    Assert.Equal(StatusCode.InvalidArgument, sensorWithCamera.StatusCode);
  }

  [Fact]
  public async Task AUuid5DeviceCannotChangeItsIdentityOnUpdate()
  {
    var f = await OpenAsync();
    if (f is null)
      return;
    await using var fixture = f;

    // The derived id is stable across runs, so the label carries one of its own.
    var label = "panel-" + Guid.NewGuid().ToString("N")[..8];
    var created = await fixture.Devices.CreateAsync(new CreateDeviceRequest
    {
      Kind = PanelKind,
      Integration = IntegrationId,
      Name = "panel",
      Generic = Labeled(label),
    }, default);
    var id = created.Device.Summary.Id;

    var duplicate = await Assert.ThrowsAsync<RpcException>(() => fixture.Devices.CreateAsync(
      new CreateDeviceRequest
      {
        Kind = PanelKind,
        Integration = IntegrationId,
        Name = "panel",
        Generic = Labeled(label),
      }, default));
    Assert.Equal(StatusCode.AlreadyExists, duplicate.StatusCode);

    var changedIdentity = await Assert.ThrowsAsync<RpcException>(() => fixture.Devices.UpdateAsync(
      new UpdateDeviceRequest { Id = id, Generic = Labeled(label + "-b") }, default));
    Assert.Equal(StatusCode.InvalidArgument, changedIdentity.StatusCode);

    var sameIdentity = await fixture.Devices.UpdateAsync(
      new UpdateDeviceRequest { Id = id, Generic = Labeled(label) }, default);
    Assert.Equal(id, sameIdentity.Device.Summary.Id);
  }

  [Fact]
  public async Task ATrashedSensorIsRestoredWithTheSameIdAndConfiguration()
  {
    var f = await OpenAsync();
    if (f is null)
      return;
    await using var fixture = f;

    const string label = "sensor";
    var created = await SensorAsync(fixture, label);
    var id = created.Device.Summary.Id;
    var generation = created.Device.Summary.Generation;

    await fixture.Devices.TrashAsync(id, default);
    Assert.False((await fixture.Devices.GetAsync(id, default)).Found);

    var trashed = await fixture.Devices.ListTrashedAsync(new ListTrashedDevicesRequest(), default);
    var row = trashed.Devices.Single(d => d.Id == id);
    Assert.Equal(DeviceStatuses.Trashed, row.Status);
    Assert.NotNull(row.TrashedAt);

    var restored = await fixture.Devices.RestoreAsync(id, default);
    Assert.True(restored.Success);

    var fetched = await fixture.Devices.GetAsync(id, default);
    Assert.True(fetched.Found);
    Assert.Equal(id, fetched.Device.Summary.Id);
    Assert.Equal(label, fetched.Device.Generic.Fields.Fields[LabelField].StringValue);
    Assert.NotEqual(generation, fetched.Device.Summary.Generation);
  }

  [Fact]
  public async Task TrashAndRestoreRejectInvalidTransitions()
  {
    var f = await OpenAsync();
    if (f is null)
      return;
    await using var fixture = f;

    var created = await SensorAsync(fixture, "sensor");
    var id = created.Device.Summary.Id;

    var restoreActive = await Assert.ThrowsAsync<RpcException>(
      () => fixture.Devices.RestoreAsync(id, default));
    Assert.Equal(StatusCode.FailedPrecondition, restoreActive.StatusCode);

    await fixture.Devices.TrashAsync(id, default);

    var trashAgain = await Assert.ThrowsAsync<RpcException>(
      () => fixture.Devices.TrashAsync(id, default));
    Assert.Equal(StatusCode.FailedPrecondition, trashAgain.StatusCode);

    var updateTrashed = await Assert.ThrowsAsync<RpcException>(
      () => fixture.Devices.UpdateAsync(
        new UpdateDeviceRequest { Id = id, Name = "changed" }, default));
    Assert.Equal(StatusCode.FailedPrecondition, updateTrashed.StatusCode);

    var enableTrashed = await Assert.ThrowsAsync<RpcException>(
      () => fixture.Devices.SetEnabledAsync(id, true, default));
    Assert.Equal(StatusCode.FailedPrecondition, enableTrashed.StatusCode);

    await fixture.Devices.RestoreAsync(id, default);
    var restoreAgain = await Assert.ThrowsAsync<RpcException>(
      () => fixture.Devices.RestoreAsync(id, default));
    Assert.Equal(StatusCode.FailedPrecondition, restoreAgain.StatusCode);
  }

  [Fact]
  public async Task TrashedDevicesAreHiddenFromListsAndPagesOverTheTrash()
  {
    var f = await OpenAsync();
    if (f is null)
      return;
    await using var fixture = f;

    var first = await SensorAsync(fixture, "trash-a-" + Guid.NewGuid().ToString("N")[..8]);
    var second = await SensorAsync(fixture, "trash-b-" + Guid.NewGuid().ToString("N")[..8]);
    await fixture.Devices.TrashAsync(first.Device.Summary.Id, default);
    await fixture.Devices.TrashAsync(second.Device.Summary.Id, default);

    var active = await fixture.Devices.ListAsync(
      new ListDevicesRequest { Kind = SensorKind, PageSize = 500 }, default);
    Assert.DoesNotContain(active.Devices, d => d.Id == first.Device.Summary.Id);
    Assert.DoesNotContain(active.Devices, d => d.Id == second.Device.Summary.Id);

    const int pageSize = 1;
    var seen = new List<string>();
    var token = string.Empty;
    do
    {
      var page = await fixture.Devices.ListTrashedAsync(
        new ListTrashedDevicesRequest { PageSize = pageSize, PageToken = token }, default);
      seen.AddRange(page.Devices.Select(d => d.Id));
      token = page.NextPageToken;
    }
    while (!string.IsNullOrEmpty(token));

    Assert.Contains(first.Device.Summary.Id, seen);
    Assert.Contains(second.Device.Summary.Id, seen);
  }

  [Fact]
  public async Task AnalyticsWatchesListOnlyActiveCameras()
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
    await fixture.Camera.UpsertAnalyticsWatchAsync(new AnalyticsWatch
    {
      CameraId = cameraId,
      StreamName = "main",
      Enabled = true,
    }, default);

    Assert.Contains(
      await fixture.Camera.ListAnalyticsWatchesAsync(cameraId, null, default),
      watch => watch.CameraId == cameraId);

    await fixture.Devices.TrashAsync(cameraId, default);
    Assert.DoesNotContain(
      await fixture.Camera.ListAnalyticsWatchesAsync(cameraId, null, default),
      watch => watch.CameraId == cameraId);

    await fixture.Devices.RestoreAsync(cameraId, default);
    Assert.Contains(
      await fixture.Camera.ListAnalyticsWatchesAsync(cameraId, null, default),
      watch => watch.CameraId == cameraId);
  }

  [Fact]
  public async Task AnalyticsWatchesCanBeFilteredByTheCamerasNode()
  {
    var f = await OpenAsync();
    if (f is null)
      return;
    await using var fixture = f;
    const string OtherServer = "d1-other";
    await using (var node = fixture.Source.CreateCommand("""
      INSERT INTO media_server_node (server_id, fs_id, onvif_id, logger_id, name)
      VALUES ($1, 'd1-fs-other', 'd1-onvif-other', 'd1-logger-other', 'Other node')
      ON CONFLICT (server_id) DO NOTHING;
      """))
    {
      node.Parameters.AddWithValue(OtherServer);
      await node.ExecuteNonQueryAsync();
    }
    var cameraA = Guid.NewGuid().ToString();
    var cameraB = Guid.NewGuid().ToString();
    await fixture.Devices.CreateAsync(new CreateDeviceRequest
    {
      Id = cameraA, Kind = DeviceKinds.Camera, Integration = DeviceKinds.Onvif, Name = "Hall A",
      Camera = Camera(cameraA),
    }, default);
    await fixture.Devices.CreateAsync(new CreateDeviceRequest
    {
      Id = cameraB, Kind = DeviceKinds.Camera, Integration = DeviceKinds.Onvif, Name = "Hall B",
      Camera = Camera(cameraB, serverId: OtherServer),
    }, default);
    await fixture.Camera.UpsertAnalyticsWatchAsync(
      new AnalyticsWatch { CameraId = cameraA, StreamName = "main", Enabled = true }, default);
    await fixture.Camera.UpsertAnalyticsWatchAsync(
      new AnalyticsWatch { CameraId = cameraB, StreamName = "main", Enabled = true }, default);

    var own = await fixture.Camera.ListAnalyticsWatchesAsync(null, ServerId, default);
    Assert.Contains(own, w => w.CameraId == cameraA);
    Assert.DoesNotContain(own, w => w.CameraId == cameraB);

    var other = await fixture.Camera.ListAnalyticsWatchesAsync(null, OtherServer, default);
    Assert.Contains(other, w => w.CameraId == cameraB);
    Assert.DoesNotContain(other, w => w.CameraId == cameraA);

    var all = await fixture.Camera.ListAnalyticsWatchesAsync(null, null, default);
    Assert.Contains(all, w => w.CameraId == cameraA);
    Assert.Contains(all, w => w.CameraId == cameraB);
  }

  [Fact]
  public async Task AnUpdateWaitingOnTrashRechecksTheStatusAfterTheLock()
  {
    var f = await OpenAsync();
    if (f is null)
      return;
    await using var fixture = f;

    var created = await SensorAsync(fixture, "race-" + Guid.NewGuid().ToString("N")[..8]);
    var id = created.Device.Summary.Id;

    await using var holder = await fixture.DbFactory.CreateDbContextAsync();
    await using var tx = await holder.Database.BeginTransactionAsync();
    var row = await holder.Devices
      .FromSqlInterpolated($"SELECT * FROM device WHERE id = {id}::uuid FOR UPDATE")
      .SingleAsync();
    row.Status = DeviceStatuses.Trashed;
    row.TrashedAt = DateTime.UtcNow;
    await holder.SaveChangesAsync();

    // The update read the row outside the lock and saw 'active'; it now waits for the row lock.
    var update = fixture.Devices.UpdateAsync(
      new UpdateDeviceRequest { Id = id, Name = "changed" }, default);

    await WaitForDeviceLockWaiterAsync(fixture.Source, id);
    await tx.CommitAsync();

    var failure = await Assert.ThrowsAsync<RpcException>(() => update);
    Assert.Equal(StatusCode.FailedPrecondition, failure.StatusCode);

    var fetched = await fixture.Devices.GetAsync(id, default);
    Assert.False(fetched.Found);
  }

  [Fact]
  public async Task BeginningAPurgeMovesATrashedDeviceToDeletingAndAnnouncesItOnce()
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

    var active = await Assert.ThrowsAsync<RpcException>(
      () => fixture.Devices.BeginPurgeAsync(cameraId, default));
    Assert.Equal(StatusCode.FailedPrecondition, active.StatusCode);

    await fixture.Devices.TrashAsync(cameraId, default);
    fixture.PurgeEvents.Calls.Clear();
    var began = await fixture.Devices.BeginPurgeAsync(cameraId, default);
    Assert.True(began.Success);
    Assert.Equal((DeviceKinds.Camera, cameraId), Assert.Single(fixture.PurgeEvents.Calls));

    await using (var db = await fixture.DbFactory.CreateDbContextAsync())
    {
      var row = await db.Devices.AsNoTracking().SingleAsync(d => d.Id == cameraId);
      Assert.Equal(DeviceStatuses.Deleting, row.Status);
      Assert.NotNull(row.TrashedAt);
    }

    // Calling Begin again while deleting is an idempotent success, not a second signal.
    var again = await fixture.Devices.BeginPurgeAsync(cameraId, default);
    Assert.True(again.Success);
    Assert.Single(fixture.PurgeEvents.Calls);

    var restore = await Assert.ThrowsAsync<RpcException>(
      () => fixture.Devices.RestoreAsync(cameraId, default));
    Assert.Equal(StatusCode.FailedPrecondition, restore.StatusCode);
    var trash = await Assert.ThrowsAsync<RpcException>(
      () => fixture.Devices.TrashAsync(cameraId, default));
    Assert.Equal(StatusCode.FailedPrecondition, trash.StatusCode);

    var pending = await fixture.Devices.ListPendingPurgeAsync(default);
    var pendingRow = pending.Devices.Single(d => d.Id == cameraId);
    Assert.Equal(DeviceKinds.Camera, pendingRow.Kind);
    Assert.False(pendingRow.BarrierReady);
    Assert.Contains(pendingRow.Owners, o => o.ServerId == ServerId && o.ExecutorId == ServerId && !o.Confirmed);
    var trashList = await fixture.Devices.ListTrashedAsync(new ListTrashedDevicesRequest(), default);
    var listed = trashList.Devices.Single(d => d.Id == cameraId);
    Assert.Equal(DeviceStatuses.Deleting, listed.Status);
    Assert.False(listed.PurgeReady);
    Assert.False((await fixture.Devices.GetAsync(cameraId, default)).Found);

    // Completion is refused until every known owner of intervals and queues confirmed the stop.
    var early = await Assert.ThrowsAsync<RpcException>(() => fixture.Devices.CompletePurgeAsync(
      new CompleteDevicePurgeRequest { Id = cameraId, Kind = DeviceKinds.Camera }, default));
    Assert.Equal(StatusCode.FailedPrecondition, early.StatusCode);
    Assert.Equal(DeviceStatuses.Deleting, await ScalarAsync(
      fixture.Source, "SELECT status FROM device WHERE id = $1::uuid;", cameraId));

    await ConfirmCameraPurgeOwnersAsync(fixture, cameraId);
    var ready = (await fixture.Devices.ListPendingPurgeAsync(default))
      .Devices.Single(d => d.Id == cameraId);
    Assert.True(ready.BarrierReady);
    Assert.All(ready.Owners, o => Assert.True(o.Confirmed));
    await fixture.Devices.CompletePurgeAsync(
      new CompleteDevicePurgeRequest { Id = cameraId, Kind = DeviceKinds.Camera }, default);
  }

  [Fact]
  public async Task CompletePurgeDeletesTheKindDetailsAndFreesTheId()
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
    await fixture.Camera.UpsertAnalyticsWatchAsync(new AnalyticsWatch
    {
      CameraId = cameraId,
      StreamName = "main",
      Enabled = true,
    }, default);
    await using (var db = await fixture.DbFactory.CreateDbContextAsync())
    {
      db.CameraStreams.Add(new DbCameraStream
      {
        CameraId = cameraId,
        StreamName = "main",
      });
      await db.SaveChangesAsync();
    }

    await fixture.Devices.TrashAsync(cameraId, default);
    await fixture.Devices.BeginPurgeAsync(cameraId, default);
    await ConfirmCameraPurgeOwnersAsync(fixture, cameraId);
    var completed = await fixture.Devices.CompletePurgeAsync(
      new CompleteDevicePurgeRequest { Id = cameraId, Kind = DeviceKinds.Camera }, default);
    Assert.True(completed.Success);

    await using (var db = await fixture.DbFactory.CreateDbContextAsync())
    {
      Assert.False(await db.Devices.AnyAsync(d => d.Id == cameraId));
      Assert.False(await db.CameraSetups.AnyAsync(c => c.CameraId == cameraId));
      Assert.False(await db.CameraStreams.AnyAsync(s => s.CameraId == cameraId));
      Assert.False(await db.AnalyticsWatches.AnyAsync(w => w.CameraId == cameraId));
    }

    var pending = await fixture.Devices.ListPendingPurgeAsync(default);
    Assert.DoesNotContain(pending.Devices, d => d.Id == cameraId);
    var trash = await fixture.Devices.ListTrashedAsync(new ListTrashedDevicesRequest(), default);
    Assert.DoesNotContain(trash.Devices, d => d.Id == cameraId);

    // A repeated Complete for the already-deleted device is a quiet no-op; the id is free again
    // and a new device may take it.
    var repeat = await fixture.Devices.CompletePurgeAsync(
      new CompleteDevicePurgeRequest { Id = cameraId, Kind = DeviceKinds.Camera }, default);
    Assert.True(repeat.Success);
    var recreated = await fixture.Devices.CreateAsync(new CreateDeviceRequest
    {
      Id = cameraId,
      Kind = DeviceKinds.Camera,
      Integration = DeviceKinds.Onvif,
      Name = "Hall again",
      Camera = Camera(cameraId, "Hall again"),
    }, default);
    Assert.Equal(cameraId, recreated.Device.Summary.Id);
    await using (var db = await fixture.DbFactory.CreateDbContextAsync())
    {
      Assert.True(await db.Devices.AnyAsync(d => d.Id == cameraId));
      Assert.True(await db.CameraSetups.AnyAsync(c => c.CameraId == cameraId));
    }

    var unknown = await fixture.Devices.CompletePurgeAsync(
      new CompleteDevicePurgeRequest { Id = Guid.NewGuid().ToString() }, default);
    Assert.True(unknown.Success);
  }

  [Fact]
  public async Task CompletePurgeRemovesAManifestDevicesConfigAndRejectsOtherStatuses()
  {
    var f = await OpenAsync();
    if (f is null)
      return;
    await using var fixture = f;

    var label = "panel-" + Guid.NewGuid().ToString("N")[..8];
    var created = await fixture.Devices.CreateAsync(new CreateDeviceRequest
    {
      Kind = PanelKind,
      Integration = IntegrationId,
      Name = "panel",
      Generic = Labeled(label),
    }, default);
    var id = created.Device.Summary.Id;

    var active = await Assert.ThrowsAsync<RpcException>(() => fixture.Devices.CompletePurgeAsync(
      new CompleteDevicePurgeRequest { Id = id, Kind = PanelKind }, default));
    Assert.Equal(StatusCode.FailedPrecondition, active.StatusCode);

    await fixture.Devices.TrashAsync(id, default);
    var stillTrashed = await Assert.ThrowsAsync<RpcException>(() => fixture.Devices.CompletePurgeAsync(
      new CompleteDevicePurgeRequest { Id = id, Kind = PanelKind }, default));
    Assert.Equal(StatusCode.FailedPrecondition, stillTrashed.StatusCode);

    await fixture.Devices.BeginPurgeAsync(id, default);
    var wrongKind = await Assert.ThrowsAsync<RpcException>(() => fixture.Devices.CompletePurgeAsync(
      new CompleteDevicePurgeRequest { Id = id, Kind = SensorKind }, default));
    Assert.Equal(StatusCode.FailedPrecondition, wrongKind.StatusCode);

    var completed = await fixture.Devices.CompletePurgeAsync(
      new CompleteDevicePurgeRequest { Id = id, Kind = PanelKind }, default);
    Assert.True(completed.Success);
    await using (var db = await fixture.DbFactory.CreateDbContextAsync())
    {
      Assert.False(await db.Devices.AnyAsync(d => d.Id == id));
      Assert.False(await db.DeviceConfigs.AnyAsync(c => c.DeviceId == id));
    }

    // A uuid5 id is derived from the config, so recreating the same identity is now accepted.
    var recreated = await fixture.Devices.CreateAsync(new CreateDeviceRequest
    {
      Kind = PanelKind,
      Integration = IntegrationId,
      Name = "panel",
      Generic = Labeled(label),
    }, default);
    Assert.Equal(id, recreated.Device.Summary.Id);
  }

  [Fact]
  public async Task PendingPurgeListsEveryDeletingDeviceWithItsKind()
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
    var sensor = await SensorAsync(fixture, "sensor-" + Guid.NewGuid().ToString("N")[..8]);
    var sensorId = sensor.Device.Summary.Id;
    var trashedOnly = await SensorAsync(fixture, "sensor-" + Guid.NewGuid().ToString("N")[..8]);
    var trashedOnlyId = trashedOnly.Device.Summary.Id;

    await fixture.Devices.TrashAsync(cameraId, default);
    await fixture.Devices.TrashAsync(sensorId, default);
    await fixture.Devices.TrashAsync(trashedOnlyId, default);
    await fixture.Devices.BeginPurgeAsync(cameraId, default);
    await fixture.Devices.BeginPurgeAsync(sensorId, default);

    var pending = await fixture.Devices.ListPendingPurgeAsync(default);
    Assert.Contains(pending.Devices, d => d.Id == cameraId && d.Kind == DeviceKinds.Camera);
    Assert.Contains(pending.Devices, d => d.Id == sensorId && d.Kind == SensorKind);
    Assert.DoesNotContain(pending.Devices, d => d.Id == trashedOnlyId);

    await ConfirmCameraPurgeOwnersAsync(fixture, cameraId);
    await fixture.Devices.CompletePurgeAsync(
      new CompleteDevicePurgeRequest { Id = cameraId, Kind = DeviceKinds.Camera }, default);
    await fixture.Devices.CompletePurgeAsync(
      new CompleteDevicePurgeRequest { Id = sensorId, Kind = SensorKind }, default);
    await fixture.Devices.RestoreAsync(trashedOnlyId, default);
  }

  [Fact]
  public async Task PurgeBarrierWaitsForEveryOwnerAndAcceptsRetiredNodeCarrierDisposition()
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

    // Trash alone is not a purge: no barrier, no deleting transition.
    await fixture.Devices.TrashAsync(cameraId, default);
    Assert.Equal(0L, await ScalarAsync(fixture.Source, 
      "SELECT count(*) FROM device_purge_barrier WHERE device_id = $1::uuid;", cameraId));
    Assert.Equal(DeviceStatuses.Trashed, await ScalarAsync(
      fixture.Source, "SELECT status FROM device WHERE id = $1::uuid;", cameraId));

    await fixture.Devices.BeginPurgeAsync(cameraId, default);
    var pending = (await fixture.Devices.ListPendingPurgeAsync(default))
      .Devices.Single(d => d.Id == cameraId);
    Assert.False(pending.BarrierReady);
    Assert.Equal(
      new[] { FsId, OnvifAppId, ServerId }.OrderBy(id => id, StringComparer.Ordinal),
      pending.Owners.Select(o => o.ExecutorId).OrderBy(id => id, StringComparer.Ordinal));
    Assert.All(pending.Owners, o => Assert.Equal(ServerId, o.ServerId));
    Assert.Single(pending.Owners.Select(o => o.ServerId).Distinct());
    Assert.NotEqual(Guid.Empty.ToString("D"), pending.DeviceGeneration);

    // An unavailable node's owners are not confirmed: a partial stop keeps the device deleting.
    await DevicePurgeBarrierStorage.RecordNodeReportsAsync(
      fixture.DbFactory, ServerId,
      [
        new DevicePurgeStopReport(cameraId, ServerId, string.Empty),
        new DevicePurgeStopReport(cameraId, FsId, string.Empty),
      ], default);
    Assert.False((await fixture.Devices.ListPendingPurgeAsync(default))
      .Devices.Single(d => d.Id == cameraId).BarrierReady);
    var refused = await Assert.ThrowsAsync<RpcException>(() => fixture.Devices.CompletePurgeAsync(
      new CompleteDevicePurgeRequest { Id = cameraId, Kind = DeviceKinds.Camera }, default));
    Assert.Equal(StatusCode.FailedPrecondition, refused.StatusCode);

    await DevicePurgeBarrierStorage.RecordNodeReportsAsync(
      fixture.DbFactory, ServerId,
      [new DevicePurgeStopReport(cameraId, OnvifAppId, string.Empty)], default);
    Assert.True((await fixture.Devices.ListPendingPurgeAsync(default))
      .Devices.Single(d => d.Id == cameraId).BarrierReady);
    var trash = await fixture.Devices.ListTrashedAsync(new ListTrashedDevicesRequest(), default);
    Assert.True(trash.Devices.Single(d => d.Id == cameraId).PurgeReady);
    var completed = await fixture.Devices.CompletePurgeAsync(
      new CompleteDevicePurgeRequest { Id = cameraId, Kind = DeviceKinds.Camera }, default);
    Assert.True(completed.Success);
    Assert.Equal(0L, await ScalarAsync(fixture.Source, 
      "SELECT count(*) FROM device_purge_barrier WHERE device_id = $1::uuid;", cameraId));

    // A permanently retired node (no active registry row) cannot report: an administrator
    // records the fate of its storage instead, and only for that node.
    const string retiredServer = "d1-retired";
    const string retiredFs = "d1-retired-fs";
    const string retiredOnvif = "vmsonvif-d1-retired";
    await ExecAsync(fixture.Source, """
      INSERT INTO media_server_node (
        server_id, fs_id, onvif_id, logger_id, roi_id, analytics_id, name, active, configured)
      VALUES ($1, $2, $3, 'd1-retired-logger', '', '', $1, true, false);
      """, retiredServer, retiredFs, retiredOnvif);
    var retiredCamera = Guid.NewGuid().ToString();
    await fixture.Devices.CreateAsync(new CreateDeviceRequest
    {
      Id = retiredCamera,
      Kind = DeviceKinds.Camera,
      Integration = DeviceKinds.Onvif,
      Name = "Warehouse",
      Camera = Camera(retiredCamera, "Warehouse", retiredServer),
    }, default);
    await fixture.Devices.TrashAsync(retiredCamera, default);
    await fixture.Devices.BeginPurgeAsync(retiredCamera, default);

    var notOwner = await DevicePurgeBarrierStorage.ConfirmCarrierAsync(
      fixture.DbFactory, retiredCamera, ServerId, "archive_retained", "admin", default);
    Assert.False(notOwner.Success);
    Assert.Contains("not a known owner", notOwner.Message);

    // While the node is still active its own confirmation is required; carrier disposition is
    // refused so an unreachable active node is never treated as cleaned.
    var stillActive = await DevicePurgeBarrierStorage.ConfirmCarrierAsync(
      fixture.DbFactory, retiredCamera, retiredServer, "archive_retained", "admin", default);
    Assert.False(stillActive.Success);
    Assert.Contains("still active", stillActive.Message);

    await ExecAsync(fixture.Source, 
      "DELETE FROM media_server_node WHERE server_id = $1;", retiredServer);
    var retiredSnapshot = (await fixture.Devices.ListPendingPurgeAsync(default))
      .Devices.Single(d => d.Id == retiredCamera);
    Assert.False(retiredSnapshot.BarrierReady);
    Assert.All(retiredSnapshot.Owners, o => Assert.True(o.Retired));
    Assert.All(retiredSnapshot.Owners, o => Assert.Equal(string.Empty, o.Disposition));

    var wrongDisposition = await DevicePurgeBarrierStorage.ConfirmCarrierAsync(
      fixture.DbFactory, retiredCamera, retiredServer, "dropped", "admin", default);
    Assert.False(wrongDisposition.Success);
    var noAdmin = await DevicePurgeBarrierStorage.ConfirmCarrierAsync(
      fixture.DbFactory, retiredCamera, retiredServer, "archive_retained", "", default);
    Assert.False(noAdmin.Success);

    var disposed = await DevicePurgeBarrierStorage.ConfirmCarrierAsync(
      fixture.DbFactory, retiredCamera, retiredServer, "archive_retained", "admin", default);
    Assert.True(disposed.Success);
    var ready = (await fixture.Devices.ListPendingPurgeAsync(default))
      .Devices.Single(d => d.Id == retiredCamera);
    Assert.True(ready.BarrierReady);
    Assert.All(ready.Owners, o =>
    {
      Assert.True(o.Retired);
      Assert.Equal("archive_retained", o.Disposition);
      Assert.Equal("admin", o.ConfirmedBy);
    });
    var retiredCompleted = await fixture.Devices.CompletePurgeAsync(
      new CompleteDevicePurgeRequest { Id = retiredCamera, Kind = DeviceKinds.Camera }, default);
    Assert.True(retiredCompleted.Success);
    Assert.Equal(false, await ScalarAsync(
      fixture.Source, "SELECT EXISTS (SELECT 1 FROM device WHERE id = $1::uuid);", retiredCamera));
  }

  [Fact]
  public async Task RemovingANodeWithHistoryIntervalsDoesNotStartAPurge()
  {
    var f = await OpenAsync();
    if (f is null)
      return;
    await using var fixture = f;

    const string oldServer = "d1-detached";
    const string oldFs = "d1-detached-fs";
    const string oldOnvif = "vmsonvif-d1-detached";
    await ExecAsync(fixture.Source, """
      INSERT INTO media_server_node (
        server_id, fs_id, onvif_id, logger_id, roi_id, analytics_id, name, active, configured)
      VALUES ($1, $2, $3, 'd1-detached-logger', '', '', $1, true, false);
      """, oldServer, oldFs, oldOnvif);
    var cameraId = Guid.NewGuid().ToString();
    await fixture.Devices.CreateAsync(new CreateDeviceRequest
    {
      Id = cameraId,
      Kind = DeviceKinds.Camera,
      Integration = DeviceKinds.Onvif,
      Name = "Dock",
      Camera = Camera(cameraId, "Dock", oldServer),
    }, default);

    // The camera leaves the node (its ownership interval stays); removing the node is a detach of
    // a hardware owner, not a device deletion: no deleting status, no purge barrier.
    await ExecAsync(fixture.Source, """
      UPDATE camera_setup SET server_id = $2, assignment_revision = 2
      WHERE camera_id = $1::uuid;
      """, cameraId, ServerId);
    var nodes = new NodeRegistry(
      fixture.DbFactory,
      fixture.Camera,
      NullLogger<NodeRegistry>.Instance,
      DeploymentProfile.FromRole("site", null));
    await nodes.RemoveAsync(oldServer, default);

    Assert.Equal(DeviceStatuses.Active, await ScalarAsync(
      fixture.Source, "SELECT status FROM device WHERE id = $1::uuid;", cameraId));
    Assert.Equal(0L, await ScalarAsync(fixture.Source, 
      "SELECT count(*) FROM device_purge_barrier WHERE device_id = $1::uuid;", cameraId));
    Assert.Equal(2L, await ScalarAsync(fixture.Source, 
      "SELECT count(*) FROM camera_assignment_interval WHERE camera_id = $1::uuid;", cameraId));
  }

  private static async Task ExecAsync(
    NpgsqlDataSource source, string sql, params object[] values)
  {
    await using var command = source.CreateCommand(sql);
    foreach (var value in values)
      command.Parameters.AddWithValue(value);
    await command.ExecuteNonQueryAsync();
  }

  private static async Task<object?> ScalarAsync(
    NpgsqlDataSource source, string sql, params object[] values)
  {
    await using var command = source.CreateCommand(sql);
    foreach (var value in values)
      command.Parameters.AddWithValue(value);
    return await command.ExecuteScalarAsync();
  }

  private static async Task ConfirmCameraPurgeOwnersAsync(Fixture fixture, string cameraId)
  {
    await DevicePurgeBarrierStorage.RecordNodeReportsAsync(
      fixture.DbFactory,
      ServerId,
      [
        new DevicePurgeStopReport(cameraId, ServerId, string.Empty),
        new DevicePurgeStopReport(cameraId, FsId, string.Empty),
        new DevicePurgeStopReport(cameraId, OnvifAppId, string.Empty),
      ],
      default);
  }

  private static async Task WaitForDeviceLockWaiterAsync(NpgsqlDataSource source, string deviceId)
  {
    var deadline = DateTime.UtcNow.AddSeconds(10);
    while (DateTime.UtcNow < deadline)
    {
      await using var command = source.CreateCommand("""
        SELECT count(*)
        FROM pg_locks
        WHERE NOT granted;
        """);
      if (Convert.ToInt64(await command.ExecuteScalarAsync()) > 0)
        return;
      await Task.Delay(20);
    }

    throw new TimeoutException($"the update for device '{deviceId}' did not wait for the device row lock");
  }

  private static GenericConfig Labeled(string label) => new()
  {
    Fields = new Google.Protobuf.WellKnownTypes.Struct
    {
      Fields = { [LabelField] = Google.Protobuf.WellKnownTypes.Value.ForString(label) },
    },
  };

  private static Task<CreateDeviceResponse> SensorAsync(Fixture fixture, string label) =>
    fixture.Devices.CreateAsync(new CreateDeviceRequest
    {
      Kind = SensorKind,
      Integration = IntegrationId,
      Name = "sensor",
      Generic = Labeled(label),
    }, default);

  private static async Task<string> CreateServerAsync(Fixture fixture)
  {
    var serverId = "d1-page-" + Guid.NewGuid().ToString("N")[..8];
    await using var command = fixture.Source.CreateCommand("""
      INSERT INTO media_server_node (server_id, fs_id, onvif_id, logger_id, name)
      VALUES ($1, $1 || '-fs', $1 || '-onvif', $1 || '-logger', $1);
      """);
    command.Parameters.AddWithValue(serverId);
    await command.ExecuteNonQueryAsync();
    return serverId;
  }

  private static async Task<List<DeviceSummary>> AllAsync(
    Fixture fixture, ListDevicesRequest request)
  {
    var devices = new List<DeviceSummary>();
    var token = string.Empty;
    do
    {
      request.PageToken = token;
      var page = await fixture.Devices.ListAsync(request, default);
      devices.AddRange(page.Devices);
      token = page.NextPageToken;
    }
    while (!string.IsNullOrEmpty(token));

    return devices;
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
