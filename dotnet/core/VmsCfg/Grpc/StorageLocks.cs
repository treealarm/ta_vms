using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;

namespace VmsCfg;

// The advisory locks every write that decides a storage's node ownership takes: assigning storages
// to a camera and moving a camera to another node both read the assignments before writing, and
// without a shared lock two transactions can both pass the read before either commits.
internal static class StorageLocks
{
  private const string Catalog = "storage_catalog";
  private const string CatalogKey = "catalog";
  private const string Camera = "camera_storage_ownership";
  private const string Storage = "storage_ownership";

  // Catalog mutations take this lock before any storage lock, so two removals cannot both pass
  // the last-storage check and leave the catalog empty. It is never taken after a storage lock,
  // keeping the order catalog -> camera -> sorted storage ids.
  public static async Task AcquireCatalogAsync(
    NpgsqlConnection connection,
    NpgsqlTransaction transaction,
    CancellationToken ct)
  {
    await using var command = new NpgsqlCommand(
      "SELECT pg_advisory_xact_lock(hashtext($1::text), hashtext($2::text));", connection, transaction);
    command.Parameters.AddWithValue(Catalog);
    command.Parameters.AddWithValue(CatalogKey);
    await command.ExecuteNonQueryAsync(ct);
  }

  public static Task AcquireCatalogAsync(VmsCfgDbContext db, CancellationToken ct) =>
    AcquireCatalogAsync(Connection(db), Transaction(db), ct);

  // A lock on the camera serialises every ownership write for that camera. Taking it before any
  // storage lock gives all callers one order: camera first, then storage ids sorted, so two moves
  // or assignments touching the same storage cannot deadlock.
  public static async Task AcquireCameraAsync(
    NpgsqlConnection connection,
    NpgsqlTransaction transaction,
    string cameraId,
    CancellationToken ct)
  {
    await using var command = new NpgsqlCommand(
      "SELECT pg_advisory_xact_lock(hashtext($1::text), hashtext($2::text));", connection, transaction);
    command.Parameters.AddWithValue(Camera);
    command.Parameters.AddWithValue(Normalize(cameraId));
    await command.ExecuteNonQueryAsync(ct);
  }

  public static async Task AcquireStoragesAsync(
    NpgsqlConnection connection,
    NpgsqlTransaction transaction,
    IEnumerable<string> storageIds,
    CancellationToken ct)
  {
    var ids = storageIds
      .Where(id => !string.IsNullOrWhiteSpace(id))
      .Select(Normalize)
      .Distinct(StringComparer.Ordinal)
      .OrderBy(id => id, StringComparer.Ordinal);
    foreach (var id in ids)
    {
      await using var command = new NpgsqlCommand(
        "SELECT pg_advisory_xact_lock(hashtext($1::text), hashtext($2::text));", connection, transaction);
      command.Parameters.AddWithValue(Storage);
      command.Parameters.AddWithValue(id);
      await command.ExecuteNonQueryAsync(ct);
    }
  }

  public static Task AcquireCameraAsync(
    VmsCfgDbContext db,
    string cameraId,
    CancellationToken ct) =>
    AcquireCameraAsync(Connection(db), Transaction(db), cameraId, ct);

  public static Task AcquireStorageAsync(
    VmsCfgDbContext db,
    string storageId,
    CancellationToken ct) =>
    AcquireStoragesAsync(Connection(db), Transaction(db), [storageId], ct);

  public static Task AcquireStoragesAsync(
    VmsCfgDbContext db,
    IEnumerable<string> storageIds,
    CancellationToken ct) =>
    AcquireStoragesAsync(Connection(db), Transaction(db), storageIds, ct);

  private static NpgsqlConnection Connection(VmsCfgDbContext db) =>
    (NpgsqlConnection)db.Database.GetDbConnection();

  private static NpgsqlTransaction Transaction(VmsCfgDbContext db) =>
    (NpgsqlTransaction)(db.Database.CurrentTransaction?.GetDbTransaction()
      ?? throw new InvalidOperationException("Storage locks require an active transaction"));

  private static string Normalize(string id) =>
    Guid.TryParse(id, out var guid) ? guid.ToString("D") : id;
}
