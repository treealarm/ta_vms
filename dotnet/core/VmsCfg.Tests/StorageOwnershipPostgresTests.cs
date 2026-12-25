using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Vms.Cfg;
using VmsDb;

namespace VmsCfg.Tests;

/// <summary>
/// A storage root belongs to one node: assigning it to a camera of another node, or moving a
/// camera that shares it with its old node, is refused when the configuration is written. Needs
/// PostgreSQL; runs only when VMS_CFG_TEST_DSN points at a scratch database.
/// </summary>
[Collection("VmsCfgPostgres")]
public sealed class StorageOwnershipPostgresTests
{
  private static readonly string? Dsn = Environment.GetEnvironmentVariable("VMS_CFG_TEST_DSN");
  private const string NodeA = "node-a";
  private const string NodeB = "node-b";

  [Fact]
  public async Task AssigningOneStorageToCamerasOfDifferentNodesIsRefused()
  {
    if (Dsn is null) return;
    await using var fixture = await Fixture.OpenAsync();

    var storageId = await fixture.AddStorageAsync("root-shared");
    var cameraA = await fixture.AddCameraAsync(NodeA);
    var cameraB = await fixture.AddCameraAsync(NodeB);

    await fixture.StorageDb.SetCameraStoragesAsync(
      cameraA, [new CameraStorageAssignment { StorageId = storageId, Priority = 0 }], CancellationToken.None);

    var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
      fixture.StorageDb.SetCameraStoragesAsync(
        cameraB, [new CameraStorageAssignment { StorageId = storageId, Priority = 0 }], CancellationToken.None));
    Assert.Contains(storageId, error.Message);
    Assert.Contains(NodeA, error.Message);
    Assert.Contains(NodeB, error.Message);
  }

  [Fact]
  public async Task CamerasOfDifferentNodesCanUseDifferentStorages()
  {
    if (Dsn is null) return;
    await using var fixture = await Fixture.OpenAsync();

    var storageA = await fixture.AddStorageAsync("root-a");
    var storageB = await fixture.AddStorageAsync("root-b");
    var cameraA = await fixture.AddCameraAsync(NodeA);
    var cameraB = await fixture.AddCameraAsync(NodeB);

    await fixture.StorageDb.SetCameraStoragesAsync(
      cameraA, [new CameraStorageAssignment { StorageId = storageA, Priority = 0 }], CancellationToken.None);
    await fixture.StorageDb.SetCameraStoragesAsync(
      cameraB, [new CameraStorageAssignment { StorageId = storageB, Priority = 0 }], CancellationToken.None);

    Assert.Single(await fixture.StorageDb.GetCameraStoragesAsync(cameraA, CancellationToken.None));
    Assert.Single(await fixture.StorageDb.GetCameraStoragesAsync(cameraB, CancellationToken.None));
  }

  [Fact]
  public async Task MovingACameraSharingAStorageWithItsOldNodeToAnotherNodeIsRefused()
  {
    if (Dsn is null) return;
    await using var fixture = await Fixture.OpenAsync();

    var storageId = await fixture.AddStorageAsync("root-move");
    var moved = await fixture.AddCameraAsync(NodeA);
    var staying = await fixture.AddCameraAsync(NodeA);
    await fixture.StorageDb.SetCameraStoragesAsync(
      moved, [new CameraStorageAssignment { StorageId = storageId, Priority = 0 }], CancellationToken.None);
    await fixture.StorageDb.SetCameraStoragesAsync(
      staying, [new CameraStorageAssignment { StorageId = storageId, Priority = 0 }], CancellationToken.None);

    var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
      fixture.Camera.SetupCameraAsync(new CameraSetup { CameraId = moved, ServerId = NodeB }, CancellationToken.None));

    Assert.Contains(storageId, error.Message);
    Assert.Contains(NodeA, error.Message);
    Assert.Contains(NodeB, error.Message);
  }

  [Fact]
  public async Task MovingACameraWithItsOwnStorageToAnotherNodeIsAllowed()
  {
    if (Dsn is null) return;
    await using var fixture = await Fixture.OpenAsync();

    var storageId = await fixture.AddStorageAsync("root-own");
    var camera = await fixture.AddCameraAsync(NodeA);
    await fixture.StorageDb.SetCameraStoragesAsync(
      camera, [new CameraStorageAssignment { StorageId = storageId, Priority = 0 }], CancellationToken.None);

    await fixture.Camera.SetupCameraAsync(new CameraSetup { CameraId = camera, ServerId = NodeB }, CancellationToken.None);

    var (found, setup) = await fixture.Camera.GetCameraConfigAsync(camera, CancellationToken.None);
    Assert.True(found);
    Assert.Equal(NodeB, setup!.ServerId);
  }

  private sealed class Fixture : IAsyncDisposable
  {
    private readonly NpgsqlDataSource _source;

    private Fixture(NpgsqlDataSource source)
    {
      _source = source;
      StorageDb = new StorageDb(source);
      Camera = new CameraStorage(source, null!, null!, null!, NullLogger<CameraStorage>.Instance);
    }

    public StorageDb StorageDb { get; }
    public CameraStorage Camera { get; }

    public static async Task<Fixture> OpenAsync()
    {
      await using (var migrationSource = new NpgsqlDataSourceBuilder(Dsn).Build())
      {
        await new VmsDbMigrator(
          migrationSource, "VmsCfgTest", AppContext.BaseDirectory,
          "hashtext('ta_vms_schema_migrations')").MigrateAsync();
      }
      return new Fixture(new NpgsqlDataSourceBuilder(Dsn).Build());
    }

    public async Task<string> AddStorageAsync(string name)
    {
      var storageId = Guid.NewGuid().ToString();
      await using var cmd = _source.CreateCommand(
        "INSERT INTO storage (storage_id, root_path, reserved_bytes) VALUES ($1::uuid, $2, 0);");
      cmd.Parameters.AddWithValue(storageId);
      cmd.Parameters.AddWithValue($"/{name}-{storageId}");
      await cmd.ExecuteNonQueryAsync();
      return storageId;
    }

    public async Task<string> AddCameraAsync(string serverId)
    {
      var cameraId = Guid.NewGuid().ToString();
      await using (var device = _source.CreateCommand("""
        INSERT INTO device (id, kind, integration, name, enabled, generation)
        VALUES ($1::uuid, 'camera', 'onvif', '', true, gen_random_uuid());
        """))
      {
        device.Parameters.AddWithValue(cameraId);
        await device.ExecuteNonQueryAsync();
      }
      await using (var setup = _source.CreateCommand("""
        INSERT INTO camera_setup (camera_id, server_id) VALUES ($1::uuid, $2);
        """))
      {
        setup.Parameters.AddWithValue(cameraId);
        setup.Parameters.AddWithValue(serverId);
        await setup.ExecuteNonQueryAsync();
      }
      return cameraId;
    }

    public async ValueTask DisposeAsync() => await _source.DisposeAsync();
  }
}
