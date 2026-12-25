using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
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
  private const string StorageLockNamespace = "storage_ownership";
  private const string StorageCatalogLockNamespace = "storage_catalog";
  private const string StorageCatalogLockKey = "catalog";
  private static readonly TimeSpan LockWaitTimeout = TimeSpan.FromSeconds(10);
  private static readonly TimeSpan LockPollInterval = TimeSpan.FromMilliseconds(20);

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

  // Two nodes assigning the same storage concurrently must not both pass the ownership check
  // before either insert commits. Holding the shared storage lock makes both writers wait at the
  // same point; releasing it lets exactly one through, and the other must see the committed row.
  [Fact]
  public async Task ConcurrentAssignmentsOfOneStorageToDifferentNodesAssignItOnce()
  {
    if (Dsn is null) return;
    await using var fixture = await Fixture.OpenAsync();

    var storageId = await fixture.AddStorageAsync("root-concurrent");
    var cameraA = await fixture.AddCameraAsync(NodeA);
    var cameraB = await fixture.AddCameraAsync(NodeB);

    await using var heldLock = await fixture.HoldStorageOwnershipLockAsync(storageId);
    var first = fixture.StorageDb.SetCameraStoragesAsync(
      cameraA, [Assign(storageId)], CancellationToken.None);
    var second = fixture.StorageDb.SetCameraStoragesAsync(
      cameraB, [Assign(storageId)], CancellationToken.None);

    Assert.True(
      await WaitForStorageLockWaitersAsync(fixture, storageId, count: 2),
      "both assignments must wait on the shared storage ownership lock");
    await heldLock.ReleaseAsync();

    var outcomes = await Task.WhenAll(CaptureAsync(first), CaptureAsync(second));
    Assert.Equal(1, outcomes.Count(o => o is null));
    var error = Assert.Single(outcomes.OfType<InvalidOperationException>());
    Assert.Contains(storageId, error.Message);
    Assert.Equal(1, await fixture.CountCameraStoragesAsync(storageId));
  }

  // Moving a camera to another node and assigning its storage to a camera of the old node are
  // two decisions about one storage. Serialized, one of them always refuses; without the shared
  // lock both checks could read the pre-write state and leave one storage on two nodes.
  [Fact]
  public async Task MovingACameraAndAssigningItsStorageToAnotherCameraAreSerialized()
  {
    if (Dsn is null) return;
    await using var fixture = await Fixture.OpenAsync();

    var storageId = await fixture.AddStorageAsync("root-move-race");
    var moved = await fixture.AddCameraAsync(NodeA);
    var staying = await fixture.AddCameraAsync(NodeA);
    await fixture.StorageDb.SetCameraStoragesAsync(
      moved, [Assign(storageId)], CancellationToken.None);

    await using var heldLock = await fixture.HoldStorageOwnershipLockAsync(storageId);
    var move = fixture.Camera.SetupCameraAsync(
      new CameraSetup { CameraId = moved, ServerId = NodeB }, CancellationToken.None);
    var assign = fixture.StorageDb.SetCameraStoragesAsync(
      staying, [Assign(storageId)], CancellationToken.None);

    Assert.True(
      await WaitForStorageLockWaitersAsync(fixture, storageId, count: 2),
      "the move and the assignment must wait on the shared storage ownership lock");
    await heldLock.ReleaseAsync();

    var outcomes = await Task.WhenAll(CaptureAsync(move), CaptureAsync(assign));
    Assert.Equal(1, outcomes.Count(o => o is null));
    Assert.Single(outcomes.OfType<InvalidOperationException>());

    var owners = await fixture.ListStorageCameraNodesAsync(storageId);
    Assert.Single(owners.Select(x => x.ServerId).Distinct());
  }

  [Fact]
  public async Task DefaultStorageChoosesAnEnabledStorageCompatibleWithTheNode()
  {
    if (Dsn is null) return;
    await using var fixture = await Fixture.OpenAsync();
    // Unique node names isolate this test from storages other tests (or an earlier run on a
    // persistent scratch database) assigned to the shared NodeA/NodeB ids.
    var nodeA = $"{NodeA}-default-{Guid.NewGuid():N}";
    var nodeB = $"{NodeB}-default-{Guid.NewGuid():N}";
    var storageIds = new[] { Guid.NewGuid().ToString(), Guid.NewGuid().ToString() }
      .OrderBy(id => id, StringComparer.Ordinal)
      .ToArray();
    var otherNodeStorage = await fixture.AddStorageAsync("root-other-node");
    var disabledStorage = await fixture.AddStorageAsync("root-disabled", disabled: true);
    var freeStorage = await fixture.AddStorageAsync("root-free", storageId: storageIds[0]);
    var sameNodeStorage = await fixture.AddStorageAsync("root-same-node", storageId: storageIds[1]);
    try
    {
      var cameraA = await fixture.AddCameraAsync(nodeA);
      await fixture.StorageDb.SetCameraStoragesAsync(
        cameraA, [Assign(otherNodeStorage)], CancellationToken.None);
      var existingB = await fixture.AddCameraAsync(nodeB);
      await fixture.StorageDb.SetCameraStoragesAsync(
        existingB, [Assign(sameNodeStorage)], CancellationToken.None);
      var cameraB = await fixture.AddCameraAsync(nodeB);

      // sameNodeStorage has the larger UUID: a storage already used by this node still wins over
      // a lower-id free one.
      var chosen = await fixture.StorageDb.AssignDefaultStorageAsync(cameraB, CancellationToken.None);

      Assert.Equal(sameNodeStorage, chosen);
      Assert.NotEqual(freeStorage, chosen);
      Assert.NotEqual(otherNodeStorage, chosen);
      Assert.NotEqual(disabledStorage, chosen);
      var assigned = await fixture.StorageDb.GetCameraStoragesAsync(cameraB, CancellationToken.None);
      var only = Assert.Single(assigned);
      Assert.Equal(sameNodeStorage, only.StorageId);
      Assert.Equal(0, only.Priority);

      await fixture.DisableStorageAsync(sameNodeStorage);
      var cameraB2 = await fixture.AddCameraAsync(nodeB);
      Assert.Equal(
        freeStorage,
        await fixture.StorageDb.AssignDefaultStorageAsync(cameraB2, CancellationToken.None));
      await fixture.DisableStorageAsync(freeStorage);
      var cameraB3 = await fixture.AddCameraAsync(nodeB);
      Assert.Null(await fixture.StorageDb.AssignDefaultStorageAsync(cameraB3, CancellationToken.None));
      Assert.Empty(await fixture.StorageDb.GetCameraStoragesAsync(cameraB3, CancellationToken.None));
    }
    finally
    {
      await fixture.DeleteStoragesAsync([otherNodeStorage, disabledStorage, sameNodeStorage, freeStorage]);
    }
  }

  // Both automatic assignments read the candidate list while the only enabled storage is occupied
  // by a third node, then wait on its lock. A free storage added before they resume must not be
  // picked: it was not in the candidate set they locked, and each assignment is restricted to
  // that set. Without the restriction both would pick it and one disk would belong to two nodes.
  [Fact]
  public async Task ConcurrentDefaultAssignmentsDoNotPickAStorageAddedAfterTheirCandidateList()
  {
    if (Dsn is null) return;
    await using var fixture = await Fixture.OpenAsync();
    var nodeA = $"{NodeA}-default-race-{Guid.NewGuid():N}";
    var nodeB = $"{NodeB}-default-race-{Guid.NewGuid():N}";
    var nodeC = $"node-c-default-race-{Guid.NewGuid():N}";
    var oldStorage = await fixture.AddStorageAsync("root-old-candidate");
    var newStorage = Guid.NewGuid().ToString();
    try
    {
      var owner = await fixture.AddCameraAsync(nodeC);
      await fixture.StorageDb.SetCameraStoragesAsync(
        owner, [Assign(oldStorage)], CancellationToken.None);
      var cameraA = await fixture.AddCameraAsync(nodeA);
      var cameraB = await fixture.AddCameraAsync(nodeB);

      // Both assignments lock the candidate storages in sorted order; holding the lowest one
      // stops both after they have snapshotted the candidate list.
      var firstCandidate = await fixture.MinEnabledStorageAsync();
      do
      {
        var suffix = Guid.NewGuid().ToString("N")[20..];
        newStorage = $"00000000-0000-0000-0000-{suffix}";
      } while (string.CompareOrdinal(newStorage, firstCandidate) >= 0);

      await using var heldLock = await fixture.HoldStorageOwnershipLockAsync(firstCandidate);
      var first = fixture.StorageDb.AssignDefaultStorageAsync(cameraA, CancellationToken.None);
      var second = fixture.StorageDb.AssignDefaultStorageAsync(cameraB, CancellationToken.None);

      Assert.True(
        await WaitForStorageLockWaitersAsync(fixture, firstCandidate, count: 2),
        "both default assignments must wait on the shared storage ownership lock");
      await fixture.StorageDb.AddStorageAsync(new Storage
      {
        StorageId = newStorage,
        RootPath = $"/root-new-{newStorage}",
      }, CancellationToken.None);
      await heldLock.ReleaseAsync();

      var outcomes = await Task.WhenAll(first, second);
      Assert.All(outcomes, outcome => Assert.NotEqual(newStorage, outcome));
      Assert.Equal(0, await fixture.CountCameraStoragesAsync(newStorage));
    }
    finally
    {
      await fixture.DeleteStoragesAsync([oldStorage, newStorage]);
    }
  }

  [Fact]
  public async Task DisablingAStorageWaitsForTheStorageOwnershipLock()
  {
    if (Dsn is null) return;
    await using var fixture = await Fixture.OpenAsync();
    var storageId = await fixture.AddStorageAsync("root-disable-lock");
    try
    {
      await using var heldLock = await fixture.HoldStorageOwnershipLockAsync(storageId);
      var disable = fixture.StorageDb.AddStorageAsync(new Storage
      {
        StorageId = storageId,
        RootPath = $"/root-disabled-{storageId}",
        Disabled = true,
      }, CancellationToken.None);

      Assert.True(
        await WaitForStorageLockWaitersAsync(fixture, storageId, count: 1),
        "a catalog change to an existing storage must wait on the storage ownership lock");
      await heldLock.ReleaseAsync();
      await disable;

      var stored = Assert.Single(
        await fixture.StorageDb.ListStoragesAsync(CancellationToken.None),
        s => s.StorageId == storageId);
      Assert.True(stored.Disabled);
      Assert.Equal($"/root-disabled-{storageId}", stored.RootPath);
    }
    finally
    {
      await fixture.DeleteStoragesAsync([storageId]);
    }
  }

  [Fact]
  public async Task ConcurrentRemovalsOfDifferentStoragesCannotEmptyTheCatalog()
  {
    if (Dsn is null) return;
    var baseBuilder = new NpgsqlConnectionStringBuilder(Dsn);
    var database = $"ta_cfg_delete_{Guid.NewGuid():N}";
    await CreateDatabaseAsync(baseBuilder, database);
    try
    {
      var fixture = await Fixture.OpenAsync(DatabaseDsn(baseBuilder, database));
      try
      {
        var storageA = await fixture.AddStorageAsync("root-delete-a");
        var storageB = await fixture.AddStorageAsync("root-delete-b");

        await using var held = await fixture.HoldCatalogLockAsync();
        var first = fixture.StorageDb.RemoveStorageAsync(storageA, CancellationToken.None);
        var second = fixture.StorageDb.RemoveStorageAsync(storageB, CancellationToken.None);

        Assert.True(
          await WaitForLockWaitersAsync(
            fixture, StorageCatalogLockNamespace, StorageCatalogLockKey, count: 2),
          "both removals must wait on the shared storage catalog lock");
        await held.ReleaseAsync();

        var outcomes = await Task.WhenAll(CaptureRemovalAsync(first), CaptureRemovalAsync(second));
        var removed = Assert.Single(outcomes, o => o.Removed);
        Assert.True(removed.Removed);
        var error = Assert.Single(outcomes, o => o.Error is not null).Error;
        Assert.IsType<InvalidOperationException>(error);
        Assert.Single(await fixture.StorageDb.ListStoragesAsync(CancellationToken.None));
      }
      finally
      {
        await fixture.DisposeAsync();
      }
    }
    finally
    {
      await DropDatabaseAsync(baseBuilder, database);
    }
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

  private static CameraStorageAssignment Assign(string storageId) =>
    new() { StorageId = storageId, Priority = 0 };

  private static async Task<Exception?> CaptureAsync(Task task)
  {
    try
    {
      await task;
      return null;
    }
    catch (Exception ex)
    {
      return ex;
    }
  }

  private static async Task<(bool Removed, Exception? Error)> CaptureRemovalAsync(Task<bool> task)
  {
    try
    {
      return (await task, null);
    }
    catch (Exception ex)
    {
      return (false, ex);
    }
  }

  private static Task<bool> WaitForStorageLockWaitersAsync(
    Fixture fixture, string storageId, int count) =>
    WaitForLockWaitersAsync(fixture, StorageLockNamespace, storageId, count);

  private static async Task<bool> WaitForLockWaitersAsync(
    Fixture fixture, string lockNamespace, string lockKey, int count)
  {
    var deadline = DateTime.UtcNow + LockWaitTimeout;
    while (DateTime.UtcNow < deadline)
    {
      await using var command = fixture.Source.CreateCommand("""
        SELECT count(*)
        FROM pg_locks l
        WHERE l.locktype = 'advisory'
          AND NOT l.granted
          AND l.database = (SELECT oid FROM pg_database WHERE datname = current_database())
          AND l.classid = hashtext($1)::oid
          AND l.objid = hashtext($2)::oid
          AND l.objsubid = 2;
        """);
      command.Parameters.AddWithValue(lockNamespace);
      command.Parameters.AddWithValue(lockKey);
      if ((long)(await command.ExecuteScalarAsync() ?? 0L) >= count)
        return true;

      await Task.Delay(LockPollInterval);
    }
    return false;
  }

  private static string DatabaseDsn(NpgsqlConnectionStringBuilder baseBuilder, string database) =>
    new NpgsqlConnectionStringBuilder(baseBuilder.ConnectionString)
    {
      Database = database,
      Pooling = false,
    }.ConnectionString;

  private static async Task CreateDatabaseAsync(
    NpgsqlConnectionStringBuilder baseBuilder, string database)
  {
    await using var conn = new NpgsqlConnection(DatabaseDsn(baseBuilder, "postgres"));
    await conn.OpenAsync();
    await using var cmd = new NpgsqlCommand($"CREATE DATABASE \"{database}\";", conn);
    await cmd.ExecuteNonQueryAsync();
  }

  private static async Task DropDatabaseAsync(
    NpgsqlConnectionStringBuilder baseBuilder, string database)
  {
    await using var conn = new NpgsqlConnection(DatabaseDsn(baseBuilder, "postgres"));
    await conn.OpenAsync();
    await using var cmd = new NpgsqlCommand($"DROP DATABASE IF EXISTS \"{database}\" WITH (FORCE);", conn);
    await cmd.ExecuteNonQueryAsync();
  }

  private sealed class Fixture : IAsyncDisposable
  {
    private readonly NpgsqlDataSource _source;

    private Fixture(NpgsqlDataSource source)
    {
      _source = source;
      var options = new DbContextOptionsBuilder<VmsCfgDbContext>().UseNpgsql(source).Options;
      var factory = new PooledDbContextFactory<VmsCfgDbContext>(options);
      StorageDb = new StorageDb(factory);
      Camera = new CameraStorage(source, null!, null!, null!, NullLogger<CameraStorage>.Instance);
    }

    public StorageDb StorageDb { get; }
    public CameraStorage Camera { get; }
    public NpgsqlDataSource Source => _source;

    public Task<HeldStorageLock> HoldStorageOwnershipLockAsync(string storageId) =>
      HoldLockAsync(StorageLockNamespace, storageId);

    public Task<HeldStorageLock> HoldCatalogLockAsync() =>
      HoldLockAsync(StorageCatalogLockNamespace, StorageCatalogLockKey);

    private async Task<HeldStorageLock> HoldLockAsync(string lockNamespace, string lockKey)
    {
      var connection = await _source.OpenConnectionAsync();
      var transaction = await connection.BeginTransactionAsync();
      try
      {
        await using var command = new NpgsqlCommand(
          "SELECT pg_advisory_xact_lock(hashtext($1::text), hashtext($2::text));",
          connection, transaction);
        command.Parameters.AddWithValue(lockNamespace);
        command.Parameters.AddWithValue(lockKey);
        await command.ExecuteNonQueryAsync();
        return new HeldStorageLock(connection, transaction);
      }
      catch
      {
        await transaction.DisposeAsync();
        await connection.DisposeAsync();
        throw;
      }
    }

    public async Task<string> MinEnabledStorageAsync()
    {
      await using var command = _source.CreateCommand(
        "SELECT storage_id::text FROM storage WHERE NOT disabled ORDER BY storage_id LIMIT 1;");
      return (string)(await command.ExecuteScalarAsync())!;
    }

    public async Task<long> CountCameraStoragesAsync(string storageId)
    {
      await using var command = _source.CreateCommand(
        "SELECT count(*) FROM camera_storage WHERE storage_id = $1::uuid;");
      command.Parameters.AddWithValue(storageId);
      return (long)(await command.ExecuteScalarAsync() ?? 0L);
    }

    public async Task<List<(string CameraId, string ServerId)>> ListStorageCameraNodesAsync(
      string storageId)
    {
      await using var command = _source.CreateCommand("""
        SELECT cs.camera_id::text, cs.server_id
        FROM camera_storage a
        JOIN camera_setup cs ON cs.camera_id = a.camera_id
        WHERE a.storage_id = $1::uuid;
        """);
      command.Parameters.AddWithValue(storageId);
      var result = new List<(string, string)>();
      await using var reader = await command.ExecuteReaderAsync();
      while (await reader.ReadAsync())
        result.Add((reader.GetString(0), reader.GetString(1)));
      return result;
    }

    public static async Task<Fixture> OpenAsync(string? dsn = null)
    {
      var connectionString = dsn ?? Dsn!;
      await using (var migrationSource = new NpgsqlDataSourceBuilder(connectionString).Build())
      {
        await new VmsDbMigrator(
          migrationSource, "VmsCfgTest", AppContext.BaseDirectory,
          "hashtext('ta_vms_schema_migrations')").MigrateAsync();
      }
      return new Fixture(new NpgsqlDataSourceBuilder(connectionString).Build());
    }

    public async Task<string> AddStorageAsync(
      string name, bool disabled = false, string? storageId = null)
    {
      storageId ??= Guid.NewGuid().ToString();
      await using var cmd = _source.CreateCommand(
        "INSERT INTO storage (storage_id, root_path, reserved_bytes, disabled) VALUES ($1::uuid, $2, 0, $3);");
      cmd.Parameters.AddWithValue(storageId);
      cmd.Parameters.AddWithValue($"/{name}-{storageId}");
      cmd.Parameters.AddWithValue(disabled);
      await cmd.ExecuteNonQueryAsync();
      return storageId;
    }

    public async Task DisableStorageAsync(string storageId)
    {
      await using var cmd = _source.CreateCommand(
        "UPDATE storage SET disabled = true WHERE storage_id = $1::uuid;");
      cmd.Parameters.AddWithValue(storageId);
      await cmd.ExecuteNonQueryAsync();
    }

    public async Task DeleteStoragesAsync(IReadOnlyCollection<string> storageIds)
    {
      await using var cmd = _source.CreateCommand(
        "DELETE FROM storage WHERE storage_id = ANY($1::uuid[]);");
      cmd.Parameters.Add(new NpgsqlParameter
      {
        Value = storageIds.Select(id => Guid.Parse(id)).ToArray(),
        NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Array | NpgsqlTypes.NpgsqlDbType.Uuid,
      });
      await cmd.ExecuteNonQueryAsync();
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

    public sealed class HeldStorageLock(
      NpgsqlConnection connection, NpgsqlTransaction transaction) : IAsyncDisposable
    {
      private bool _released;

      public async Task ReleaseAsync()
      {
        if (_released) return;
        _released = true;
        await transaction.CommitAsync();
      }

      public async ValueTask DisposeAsync()
      {
        if (!_released)
        {
          try { await transaction.RollbackAsync(); } catch { }
        }
        await transaction.DisposeAsync();
        await connection.DisposeAsync();
      }
    }
  }
}
