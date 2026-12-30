using System.Net;
using Dapr.Client;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using VmsDb;

namespace VmsCfg;

// The VmsCfg half of the migration step: the advisory lock key it has always used and the seeds
// that must exist before the first request. The migration machinery itself is VmsDb's.
public class DbMigrator(
  NpgsqlDataSource dataSource,
  IWebHostEnvironment environment,
  IDbContextFactory<VmsCfgDbContext> dbContextFactory,
  DaprClient dapr,
  DeploymentProfile? profile = null)
{
  private static readonly TimeSpan MarkerProbeInterval = TimeSpan.FromSeconds(2);
  private const int MarkerProbeAttempts = 5;

  private readonly NpgsqlDataSource _dataSource = dataSource;
  private readonly IWebHostEnvironment _environment = environment;
  private readonly IDbContextFactory<VmsCfgDbContext> _dbContextFactory = dbContextFactory;
  private readonly DaprClient _dapr = dapr;
  private readonly DeploymentProfile _profile = profile ?? DeploymentProfile.FromEnvironment();

  private static string StateStoreName =>
    Environment.GetEnvironmentVariable("DAPR_STATE_STORE_NAME")
      ?? throw new InvalidOperationException(
        "Required environment variable 'DAPR_STATE_STORE_NAME' is not set");

  public async Task MigrateAsync(CancellationToken ct = default) =>
    await new VmsDbMigrator(
      _dataSource,
      "VmsCfg",
      _environment.ContentRootPath,
      "hashtext('ta_vms_schema_migrations')",
      afterMigrations: SeedAsync,
      beforeMigrations: CheckLegacyArmingImportAsync).MigrateAsync(ct);

  private Task CheckLegacyArmingImportAsync(NpgsqlConnection connection, CancellationToken ct) =>
    LegacyArmingGuard.RequireImportedAsync(connection, ReadLegacyImportMarkerAsync, ct);

  private async Task<string?> ReadLegacyImportMarkerAsync(CancellationToken ct)
  {
    Exception? lastError = null;
    for (var attempt = 1; attempt <= MarkerProbeAttempts; attempt++)
    {
      try
      {
        return await _dapr.GetStateAsync<string>(
          StateStoreName, LegacyArmingGuard.ImportMarkerKey, cancellationToken: ct);
      }
      catch (OperationCanceledException) when (ct.IsCancellationRequested)
      {
        throw;
      }
      catch (Exception ex)
      {
        lastError = ex;
        if (attempt < MarkerProbeAttempts)
          await Task.Delay(MarkerProbeInterval, ct);
      }
    }

    throw new InvalidOperationException(
      "VmsCfg: could not read the D1 import marker "
      + $"'{LegacyArmingGuard.ImportMarkerKey}' from the state store; refusing to drop the "
      + "legacy arming columns until it can be checked.", lastError);
  }

  internal async Task SeedAsync(NpgsqlConnection connection, CancellationToken ct)
  {
    if (_profile.NodeProfile)
    {
      // A Node's local ta_cfg is filled only by an applied Site slice; startup must not import
      // MEDIA_SERVER_PAIRS, seed a MediaMTX row, a storage or any local node of its own.
      return;
    }
    if (_profile.NewSiteProfile)
    {
      // A new Site owns its registry in the database and must not fabricate a node, a storage or
      // a MediaMTX row at startup. A legacy configuration import is one-time and gives no membership.
      await NodeRegistry.ImportConfiguredOnceAsync(connection, _profile, ct);
      return;
    }

    await SeedDefaultMediaMtxServerAsync(connection, ct);
    await NodeRegistry.SeedConfiguredAsync(connection, ct);
    await SeedDefaultStorageAsync(ct);
  }

  // Inserts a default Media Router from VMS_MTX_HOST when the table is empty, then performs the
  // one-time credential backfill used when upgrading from a schema that had no per-router auth.
  // MediaMTX credential env vars are seed-only: runtime consumers read this row through VmsCfg.
  private static async Task SeedDefaultMediaMtxServerAsync(NpgsqlConnection connection, CancellationToken ct)
  {
    var host = Environment.GetEnvironmentVariable("VMS_MTX_HOST");
    var publishUser = (Environment.GetEnvironmentVariable("VMS_MEDIAMTX_PUBLISH_USER") ?? string.Empty).Trim();
    var publishPass = Environment.GetEnvironmentVariable("VMS_MEDIAMTX_PUBLISH_PASS") ?? string.Empty;
    var readUser = (Environment.GetEnvironmentVariable("VMS_MEDIAMTX_READ_USER") ?? string.Empty).Trim();
    var readPass = Environment.GetEnvironmentVariable("VMS_MEDIAMTX_READ_PASS") ?? string.Empty;

    if (!string.IsNullOrWhiteSpace(host))
    {
      await using var insertCmd = new NpgsqlCommand("""
        INSERT INTO media_mtx_server (
          name, host, webrtc_host, rtsp_port, webrtc_port, api_port, stun_url,
          publish_user, publish_pass, read_user, read_pass)
        SELECT 'Default', $1, '', 8554, 8889, 9997, 'stun:stun.l.google.com:19302',
               $2, $3, $4, $5
        WHERE NOT EXISTS (SELECT 1 FROM media_mtx_server);
        """, connection);
      insertCmd.Parameters.AddWithValue(host);
      insertCmd.Parameters.AddWithValue(publishUser);
      insertCmd.Parameters.AddWithValue(publishPass);
      insertCmd.Parameters.AddWithValue(readUser);
      insertCmd.Parameters.AddWithValue(readPass);
      await insertCmd.ExecuteNonQueryAsync(ct);
    }

    // A standalone installation that became a deployment's core seeded its row with the loopback,
    // which no other machine can reach; VMS_MTX_HOST names the core's address now. Only an IP
    // address counts: a host name (compose's "mediamtx") says nothing about other machines.
    if (IPAddress.TryParse(host, out var address) && !IPAddress.IsLoopback(address))
    {
      await using var rehostCmd = new NpgsqlCommand("""
        UPDATE media_mtx_server SET host = $1
        WHERE host IN ('127.0.0.1', 'localhost', '::1');
        """, connection);
      rehostCmd.Parameters.AddWithValue(host!);
      await rehostCmd.ExecuteNonQueryAsync(ct);
    }

    if (publishUser.Length == 0 && readUser.Length == 0)
      return;

    await using var backfillCmd = new NpgsqlCommand("""
      UPDATE media_mtx_server
      SET publish_user = $1, publish_pass = $2, read_user = $3, read_pass = $4
      WHERE name = 'Default' AND publish_user = '' AND read_user = '';
      """, connection);
    backfillCmd.Parameters.AddWithValue(publishUser);
    backfillCmd.Parameters.AddWithValue(publishPass);
    backfillCmd.Parameters.AddWithValue(readUser);
    backfillCmd.Parameters.AddWithValue(readPass);
    await backfillCmd.ExecuteNonQueryAsync(ct);
  }

  // Inserts a default storage pointing at VMS_STORAGE_BASE_PATH if the table is empty,
  // so a fresh deployment has a usable storage instead of an empty list.
  private async Task SeedDefaultStorageAsync(CancellationToken ct)
  {
    var rootPath = Environment.GetEnvironmentVariable("VMS_STORAGE_BASE_PATH");
    if (string.IsNullOrWhiteSpace(rootPath))
      return;

    await using var db = await _dbContextFactory.CreateDbContextAsync(ct);
    if (await db.Storages.AnyAsync(ct))
      return;

    // Same reservation a storage created by hand starts with: recording must not be allowed to
    // consume the last byte of the volume, which on a single-box install also holds the database
    // and the logs.
    const long defaultReservedBytes = 5L * 1024 * 1024 * 1024;
    // Storage ids are UUIDs; this well-known one names the volume the deployment started with, so
    // a reinstall that recreates the database and seeds again lands on the same id. On the
    // legacy single-database layout the logical id and the node-local id are the same row, and
    // the owner is the node this machine's configuration names.
    const string defaultStorageId = "00000000-0000-0000-0000-0000000000d1";
    var ownerServerId = await db.MediaServerNodes.AsNoTracking()
      .Where(n => n.Configured)
      .OrderBy(n => n.ServerId)
      .Select(n => n.ServerId)
      .FirstOrDefaultAsync(ct) ?? string.Empty;
    db.Storages.Add(new DbStorage
    {
      StorageId = defaultStorageId,
      RootPath = rootPath,
      ReservedBytes = defaultReservedBytes,
      OwnerServerId = ownerServerId,
      LocalStorageId = defaultStorageId,
    });
    await db.SaveChangesAsync(ct);
  }
}
