using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;
using NpgsqlTypes;
using Vms.Cfg;

namespace VmsCfg;

public class StorageDb(IDbContextFactory<VmsCfgDbContext> dbFactory)
{
  private readonly IDbContextFactory<VmsCfgDbContext> _dbFactory = dbFactory;

  public async Task AddStorageAsync(Storage storage, CancellationToken ct)
  {
    if (string.IsNullOrWhiteSpace(storage.OwnerServerId))
      throw new InvalidOperationException(
        "owner_server_id is required: a storage belongs to exactly one node");
    var ownerServerId = storage.OwnerServerId.Trim();

    await using var db = await _dbFactory.CreateDbContextAsync(ct);
    await using var tx = await db.Database.BeginTransactionAsync(ct);

    // Serialise catalog changes with each other, then with automatic assignment of this storage:
    // disabling or re-pointing a storage while a camera is choosing one must not let the choice
    // use a stale view of the catalog.
    await StorageLocks.AcquireCatalogAsync(db, ct);
    await StorageLocks.AcquireStorageAsync(db, storage.StorageId, ct);

    var existing = await db.Storages.FirstOrDefaultAsync(s => s.StorageId == storage.StorageId, ct);
    string localStorageId;
    if (existing is null)
    {
      if (!string.IsNullOrWhiteSpace(storage.LocalStorageId))
      {
        if (!Guid.TryParse(storage.LocalStorageId, out var requestedLocal))
          throw new InvalidOperationException("local_storage_id must be a UUID");
        localStorageId = requestedLocal.ToString("D");
      }
      else
      {
        localStorageId = Guid.NewGuid().ToString("D");
      }

      if (await db.Storages.AsNoTracking().AnyAsync(
            s => s.OwnerServerId == ownerServerId && s.LocalStorageId == localStorageId, ct))
        throw new InvalidOperationException(
          $"Storage '{storage.StorageId}' cannot reuse local storage id '{localStorageId}' on node '{ownerServerId}'");

      existing = new DbStorage
      {
        StorageId = storage.StorageId,
        OwnerServerId = ownerServerId,
        LocalStorageId = localStorageId,
      };
      db.Storages.Add(existing);
    }
    else
    {
      if (!string.Equals(existing.OwnerServerId, ownerServerId, StringComparison.Ordinal))
        throw new InvalidOperationException(
          $"Storage '{storage.StorageId}' belongs to node '{existing.OwnerServerId}' and cannot be " +
          $"moved to node '{ownerServerId}'");
      localStorageId = existing.LocalStorageId;
      if (!string.IsNullOrWhiteSpace(storage.LocalStorageId))
      {
        if (!Guid.TryParse(storage.LocalStorageId, out var requestedLocal) ||
            !string.Equals(localStorageId, requestedLocal.ToString("D"), StringComparison.Ordinal))
          throw new InvalidOperationException(
            $"Storage '{storage.StorageId}' keeps its local storage id '{localStorageId}'; " +
            "a new local id is never issued for an existing disk");
      }
    }

    var overlapping = await db.Storages.AsNoTracking()
      .Where(s => s.OwnerServerId == ownerServerId && s.StorageId != storage.StorageId)
      .Select(s => new { s.StorageId, s.RootPath })
      .ToListAsync(ct);
    foreach (var other in overlapping.Where(s => PathsOverlap(s.RootPath, storage.RootPath)))
    {
      throw new InvalidOperationException(
        $"Storage root '{storage.RootPath}' overlaps storage '{other.StorageId}' " +
        $"('{other.RootPath}') on node '{ownerServerId}'");
    }

    existing.RootPath = storage.RootPath;
    existing.ReservedBytes = (long)storage.ReservedBytes;
    existing.Disabled = storage.Disabled;

    await db.SaveChangesAsync(ct);
    await tx.CommitAsync(ct);
  }

  /// <summary>
  /// Same rule the installer uses for host path reservations (47a): after normalizing separators
  /// and trailing slashes, paths overlap when equal or one contains the other. Comparison is
  /// case-insensitive so a Windows node cannot record one storage into another's subtree.
  /// </summary>
  internal static bool PathsOverlap(string left, string right)
  {
    var l = NormalizeStoragePath(left);
    var r = NormalizeStoragePath(right);
    if (l.Length == 0 || r.Length == 0)
      return false;
    if (l == "/" || r == "/")
      return true;
    return string.Equals(l, r, StringComparison.OrdinalIgnoreCase) ||
           l.StartsWith(r + "/", StringComparison.OrdinalIgnoreCase) ||
           r.StartsWith(l + "/", StringComparison.OrdinalIgnoreCase);
  }

  private static string NormalizeStoragePath(string path)
  {
    var value = path.Trim().Replace('\\', '/');
    while (value.Length > 1 && value.EndsWith('/'))
      value = value[..^1];
    return value;
  }

  /// <summary>
  /// Removes a storage, unless it is the last one.
  /// </summary>
  /// <remarks>
  /// What is protected is the last storage, not the seeded one: once a second volume
  /// exists there is nothing special about the first, and refusing to delete it by name would
  /// leave an installation stuck with a path it has outgrown. Leaving zero storages is the case
  /// worth refusing — nothing records afterwards, and the failure is silent.
  ///
  /// Deleting a storage that cameras use is allowed, but it is not free: camera_storage cascades
  /// on the foreign key, so their assignments go with it and cannot be recovered. Storage.CameraCount
  /// exists so the operator is told that before confirming, and Disabled exists so a disk out for
  /// maintenance never has to be deleted at all.
  /// </remarks>
  public async Task<bool> RemoveStorageAsync(string storageId, CancellationToken ct)
  {
    await using var db = await _dbFactory.CreateDbContextAsync(ct);
    await using var tx = await db.Database.BeginTransactionAsync(ct);

    // Serialise catalog mutations so two removals cannot both see more than one storage and delete
    // both. Then hold the storage's ownership lock while deleting it, so a concurrent assignment
    // either sees the row before the delete or not at all, and never inserts an assignment into a
    // gone storage.
    await StorageLocks.AcquireCatalogAsync(db, ct);
    await StorageLocks.AcquireStorageAsync(db, storageId, ct);

    var storage = await db.Storages.FirstOrDefaultAsync(s => s.StorageId == storageId, ct);
    if (storage is null)
      return false;

    if (await db.Storages.CountAsync(s => s.OwnerServerId == storage.OwnerServerId, ct) <= 1)
      throw new InvalidOperationException(
        "The last storage of the node cannot be removed — without one nothing records. Disable it instead.");

    db.Storages.Remove(storage);
    await db.SaveChangesAsync(ct);
    await tx.CommitAsync(ct);
    return true;
  }

  public async Task<List<Storage>> ListStoragesAsync(CancellationToken ct)
  {
    await using var db = await _dbFactory.CreateDbContextAsync(ct);
    var rows = await db.Storages.AsNoTracking()
      .OrderBy(s => s.StorageId)
      .Select(s => new
      {
        s.StorageId,
        s.RootPath,
        s.ReservedBytes,
        s.Disabled,
        s.OwnerServerId,
        s.LocalStorageId,
        CameraCount = db.CameraStorages.Count(cs => cs.StorageId == s.StorageId),
      })
      .ToListAsync(ct);

    return rows.Select(s => new Storage
    {
      StorageId = s.StorageId,
      RootPath = s.RootPath,
      ReservedBytes = (ulong)s.ReservedBytes,
      Disabled = s.Disabled,
      CameraCount = (uint)s.CameraCount,
      OwnerServerId = s.OwnerServerId,
      LocalStorageId = s.LocalStorageId,
    }).ToList();
  }

  public async Task SetCameraStoragesAsync(
    string cameraId,
    IReadOnlyList<CameraStorageAssignment> assignments,
    CancellationToken ct)
  {
    await using var db = await _dbFactory.CreateDbContextAsync(ct);
    await using var tx = await db.Database.BeginTransactionAsync(ct);

    // Serialise with every other write that decides storage ownership, including a camera moving
    // to another node, before reading the assignments the check below depends on.
    await StorageLocks.AcquireCameraAsync(db, cameraId, ct);

    // A storage is one node's disk: every camera assigned to it must belong to the same node,
    // or one node's cleaners would delete files over another node's filesystem.
    var cameraServerId = await db.CameraSetups.AsNoTracking()
      .Where(c => c.CameraId == cameraId)
      .Select(c => c.ServerId)
      .FirstOrDefaultAsync(ct);

    // The write adds these storages and takes this camera off its previous ones; lock all of
    // them so a concurrent assignment or move cannot pass its check against a stale view.
    var storageIds = await db.CameraStorages.AsNoTracking()
      .Where(cs => cs.CameraId == cameraId)
      .Select(cs => cs.StorageId)
      .ToListAsync(ct);
    storageIds.AddRange(assignments.Select(a => a.StorageId));
    await StorageLocks.AcquireStoragesAsync(db, storageIds, ct);

    if (cameraServerId is not null)
    {
      var assignedIds = assignments.Select(a => a.StorageId).Distinct(StringComparer.Ordinal).ToList();
      var storages = await db.Storages.AsNoTracking()
        .Where(s => assignedIds.Contains(s.StorageId))
        .Select(s => new { s.StorageId, s.OwnerServerId })
        .ToListAsync(ct);
      foreach (var assignment in assignments)
      {
        var storage = storages.FirstOrDefault(s => s.StorageId == assignment.StorageId);
        if (storage is null)
          throw new InvalidOperationException($"Storage '{assignment.StorageId}' not found");
        if (!string.Equals(storage.OwnerServerId, cameraServerId, StringComparison.Ordinal))
        {
          throw new InvalidOperationException(
            $"Storage '{assignment.StorageId}' belongs to node '{storage.OwnerServerId}'; " +
            $"a storage belongs to one node and cannot be assigned to camera '{cameraId}' " +
            $"on node '{cameraServerId}'");
        }
      }
    }

    await db.CameraStorages.Where(cs => cs.CameraId == cameraId).ExecuteDeleteAsync(ct);
    db.CameraStorages.AddRange(assignments.Select(a => new DbCameraStorage
    {
      CameraId = cameraId,
      StorageId = a.StorageId,
      Priority = a.Priority,
    }));
    await db.SaveChangesAsync(ct);
    // The assignment is part of the camera's declarative configuration: its new revision and the
    // removal of a pending default request commit with the rows they describe.
    await CameraStorage.BumpConfigRevisionsAsync(db, [cameraId], ct);
    if (assignments.Count > 0)
      await ClearDefaultStoragePendingAsync(Connection(db), Transaction(db), cameraId, ct);
    await tx.CommitAsync(ct);
  }

  /// <summary>
  /// Records, inside the camera's own transaction, that a created camera still needs its default
  /// storage. A camera that already has an assignment or has gone gets no request.
  /// </summary>
  public async Task MarkDefaultStoragePendingAsync(
    string cameraId,
    NpgsqlConnection connection,
    NpgsqlTransaction transaction,
    CancellationToken ct)
  {
    await using var command = new NpgsqlCommand("""
      INSERT INTO camera_storage_assignment_pending (camera_id)
      SELECT $1::uuid
      WHERE EXISTS (SELECT 1 FROM camera_setup WHERE camera_id = $1::uuid)
        AND NOT EXISTS (SELECT 1 FROM camera_storage WHERE camera_id = $1::uuid)
      ON CONFLICT (camera_id) DO NOTHING;
      """, connection, transaction);
    command.Parameters.AddWithValue(cameraId);
    await command.ExecuteNonQueryAsync(ct);
  }

  /// <summary>
  /// Gives a camera with no storage assignment the first non-disabled storage that is free or
  /// already owned only by cameras of the same node; returns null when none is compatible or the
  /// camera already has an assignment.
  /// </summary>
  /// <remarks>
  /// Serialized through the same camera/storage ownership locks as an explicit assignment. The
  /// candidate set is fixed before its storages are locked and the pick is restricted to those
  /// locked ids: a storage added concurrently is left for the next camera, and a catalog change of
  /// an existing candidate waits on its lock, so the check cannot race another writer. A storage
  /// already used by this node is preferred over a free one. Disabled storages are never chosen.
  /// </remarks>
  public async Task<string?> AssignDefaultStorageAsync(string cameraId, CancellationToken ct)
  {
    await using var db = await _dbFactory.CreateDbContextAsync(ct);
    await using var tx = await db.Database.BeginTransactionAsync(ct);
    await StorageLocks.AcquireCameraAsync(db, cameraId, ct);
    var chosen = await AssignDefaultStorageLockedAsync(db, cameraId, bumpRevision: true, ct);
    await tx.CommitAsync(ct);
    return chosen;
  }

  /// <summary>
  /// The in-transaction form for a newly created camera. The creation already gives the camera its
  /// first configuration revision, so an assignment committed with it carries no extra bump; when
  /// no compatible volume is ready yet the caller records a durable pending request instead.
  /// </summary>
  internal async Task<string?> AssignDefaultStorageInCreateAsync(
    VmsCfgDbContext db, string cameraId, CancellationToken ct)
  {
    await StorageLocks.AcquireCameraAsync(db, cameraId, ct);
    return await AssignDefaultStorageLockedAsync(db, cameraId, bumpRevision: false, ct);
  }

  private async Task<string?> AssignDefaultStorageLockedAsync(
    VmsCfgDbContext db, string cameraId, bool bumpRevision, CancellationToken ct)
  {
    var connection = Connection(db);
    var transaction = Transaction(db);

    var serverId = await db.CameraSetups.AsNoTracking()
      .Where(c => c.CameraId == cameraId)
      .Select(c => c.ServerId)
      .FirstOrDefaultAsync(ct);
    if (string.IsNullOrWhiteSpace(serverId))
      return null;

    if (await db.CameraStorages.AsNoTracking().AnyAsync(cs => cs.CameraId == cameraId, ct))
    {
      await ClearDefaultStoragePendingAsync(connection, transaction, cameraId, ct);
      return null;
    }

    // Lock every candidate storage of this node in the shared order before choosing, matching
    // SetCameraStorages and CameraStorage.SetupCameraAsync so a concurrent catalog change cannot
    // race the choice. A storage explicitly owned by another node is never a candidate.
    var candidateIds = await db.Storages.AsNoTracking()
      .Where(s => !s.Disabled && s.OwnerServerId == serverId)
      .Select(s => s.StorageId)
      .ToListAsync(ct);
    await StorageLocks.AcquireStoragesAsync(db, candidateIds, ct);
    if (candidateIds.Count == 0)
      return null;

    // Re-read only what was locked: a newly inserted storage is not a candidate for this camera,
    // and a storage disabled while we waited on its lock is now seen as disabled.
    var enabledIds = await db.Storages.AsNoTracking()
      .Where(s => candidateIds.Contains(s.StorageId) && !s.Disabled && s.OwnerServerId == serverId)
      .Select(s => s.StorageId)
      .ToListAsync(ct);
    if (enabledIds.Count == 0)
      return null;

    var compatible = enabledIds
      .OrderBy(id => id, StringComparer.Ordinal)
      .ToList();

    // Prefer a volume this node already records to over a fresh one, still within its own owner.
    var ownedByNode = await db.CameraStorages.AsNoTracking()
      .Where(cs => compatible.Contains(cs.StorageId))
      .Join(
        db.CameraSetups.AsNoTracking(),
        cs => cs.CameraId,
        setup => setup.CameraId,
        (cs, setup) => new { cs.StorageId, setup.ServerId })
      .Where(x => x.ServerId == serverId)
      .Select(x => x.StorageId)
      .Distinct()
      .ToListAsync(ct);
    var alreadyUsed = ownedByNode.ToHashSet(StringComparer.Ordinal);
    var chosen = compatible.FirstOrDefault(alreadyUsed.Contains) ?? compatible[0];

    db.CameraStorages.Add(new DbCameraStorage
    {
      CameraId = cameraId,
      StorageId = chosen,
      Priority = 0,
    });
    await db.SaveChangesAsync(ct);
    if (bumpRevision)
      await CameraStorage.BumpConfigRevisionsAsync(db, [cameraId], ct);
    await ClearDefaultStoragePendingAsync(connection, transaction, cameraId, ct);
    return chosen;
  }

  /// <summary>
  /// Finishes the default storage assignment requested by created cameras: each pending camera
  /// with a compatible volume gets its assignment, its configuration revision and the removal of
  /// its request in one transaction. A camera with no compatible volume yet stays pending, so a
  /// restart or a later volume re-runs this safely. Returns the cameras whose assignment appeared.
  /// </summary>
  public async Task<IReadOnlyList<string>> CompletePendingStorageAssignmentsAsync(
    IReadOnlyList<string>? cameraIds, CancellationToken ct)
  {
    await using var db = await _dbFactory.CreateDbContextAsync(ct);
    await using var tx = await db.Database.BeginTransactionAsync(ct);
    await StorageLocks.AcquireCatalogAsync(db, ct);

    var connection = Connection(db);
    var transaction = Transaction(db);
    var pending = await ListPendingStorageAssignmentsAsync(
      connection, transaction, cameraIds, ct);
    if (pending.Count == 0)
      return [];

    var completed = new List<string>();
    foreach (var cameraId in pending)
    {
      await StorageLocks.AcquireCameraAsync(db, cameraId, ct);
      // Another writer may have completed this camera while we waited for its lock.
      if (!await HasPendingStorageAssignmentAsync(connection, transaction, cameraId, ct))
        continue;

      var chosen = await AssignDefaultStorageLockedAsync(db, cameraId, bumpRevision: true, ct);
      if (chosen is not null)
        completed.Add(cameraId);
    }

    await tx.CommitAsync(ct);
    return completed;
  }

  private static async Task<List<string>> ListPendingStorageAssignmentsAsync(
    NpgsqlConnection connection,
    NpgsqlTransaction transaction,
    IReadOnlyList<string>? cameraIds,
    CancellationToken ct)
  {
    Guid[]? filter = cameraIds is null
      ? null
      : cameraIds
        .Select(id => Guid.TryParse(id, out var guid) ? guid : (Guid?)null)
        .Where(id => id.HasValue)
        .Select(id => id!.Value)
        .Distinct()
        .ToArray();
    if (filter is { Length: 0 })
      return [];

    var sql = filter is null
      ? """
        SELECT camera_id::text
        FROM camera_storage_assignment_pending
        ORDER BY camera_id::text;
        """
      : """
        SELECT camera_id::text
        FROM camera_storage_assignment_pending
        WHERE camera_id = ANY($1::uuid[])
        ORDER BY camera_id::text;
        """;
    await using var command = new NpgsqlCommand(sql, connection, transaction);
    if (filter is not null)
      command.Parameters.Add(new NpgsqlParameter
      {
        Value = filter,
        NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid,
      });

    var result = new List<string>();
    await using var reader = await command.ExecuteReaderAsync(ct);
    while (await reader.ReadAsync(ct))
      result.Add(reader.GetString(0));
    return result;
  }

  private static async Task<bool> HasPendingStorageAssignmentAsync(
    NpgsqlConnection connection,
    NpgsqlTransaction transaction,
    string cameraId,
    CancellationToken ct)
  {
    await using var command = new NpgsqlCommand(
      "SELECT EXISTS (SELECT 1 FROM camera_storage_assignment_pending WHERE camera_id = $1::uuid);",
      connection, transaction);
    command.Parameters.AddWithValue(cameraId);
    return (bool)(await command.ExecuteScalarAsync(ct) ?? false);
  }

  private static async Task ClearDefaultStoragePendingAsync(
    NpgsqlConnection connection,
    NpgsqlTransaction transaction,
    string cameraId,
    CancellationToken ct)
  {
    await using var command = new NpgsqlCommand(
      "DELETE FROM camera_storage_assignment_pending WHERE camera_id = $1::uuid;",
      connection, transaction);
    command.Parameters.AddWithValue(cameraId);
    await command.ExecuteNonQueryAsync(ct);
  }

  private static NpgsqlConnection Connection(VmsCfgDbContext db) =>
    (NpgsqlConnection)db.Database.GetDbConnection();

  private static NpgsqlTransaction Transaction(VmsCfgDbContext db) =>
    (NpgsqlTransaction)(db.Database.CurrentTransaction?.GetDbTransaction()
      ?? throw new InvalidOperationException("StorageDb requires an active transaction"));

  public async Task<List<CameraStorageAssignment>> GetCameraStoragesAsync(
    string cameraId,
    CancellationToken ct)
  {
    await using var db = await _dbFactory.CreateDbContextAsync(ct);
    return await db.CameraStorages.AsNoTracking()
      .Where(cs => cs.CameraId == cameraId)
      .OrderBy(cs => cs.Priority)
      .Select(cs => new CameraStorageAssignment
      {
        CameraId = cs.CameraId,
        StorageId = cs.StorageId,
        Priority = cs.Priority,
      })
      .ToListAsync(ct);
  }
}
