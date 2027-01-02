using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace VmsCfg;

// The one place that reads and writes the device registry. Identity and lifecycle belong to VmsCfg;
// the camera's own detail stays in camera_setup and a manifest-driven kind's values in
// device_config, both keyed by the same device id.
//
// The list query is raw SQL on purpose: it filters by the derived container (a camera's server_id)
// and pages by a keyset over an immutable order, which the converted-string EF model cannot express
// without a join EF would not translate. It stays inside this one method and uses parameters only.
public sealed class DeviceRegistryStorage(
  NpgsqlDataSource dataSource,
  IDbContextFactory<VmsCfgDbContext> dbContextFactory)
{
  public const int DefaultPageSize = 100;
  public const int MaxPageSize = 500;

  private sealed record ListToken(string? Name, string Id);

  private sealed record TrashToken(long TrashedAtTicks, string Id);

  /// <summary>An active device, for catalog reads. Trashed and deleting rows are hidden.</summary>
  public async Task<DbDevice?> GetAsync(string id, CancellationToken ct)
  {
    if (!Guid.TryParse(id, out _))
      return null;

    await using var db = await dbContextFactory.CreateDbContextAsync(ct);
    return await db.Devices.AsNoTracking()
      .FirstOrDefaultAsync(
        d => d.Id == id
             && d.Status == DeviceStatuses.Active
             && !db.NodeCameraAssignmentFences.Any(
               f => f.CameraId == d.Id && f.StopMoveId != null)
             && !db.NodeDevicePurgeTombstones.Any(t => t.DeviceId == d.Id),
        ct);
  }

  /// <summary>The row in any status, for a mutation that decides eligibility under the lock.</summary>
  /// <summary>Highest runtime counter across the camera's streams (plan 47e §1).</summary>
  public async Task<ulong> GetCameraRuntimeVersionAsync(string cameraId, CancellationToken ct)
  {
    if (!Guid.TryParse(cameraId, out _))
      return 0;
    await using var command = dataSource.CreateCommand("""
      SELECT COALESCE(max(runtime_counter), 0) FROM camera_stream WHERE camera_id = @camera::uuid;
      """);
    command.Parameters.AddWithValue("camera", cameraId);
    var value = await command.ExecuteScalarAsync(ct);
    return value is null ? 0 : (ulong)Math.Max(0, Convert.ToInt64(value));
  }

  public async Task<DbDevice?> GetAnyAsync(string id, CancellationToken ct)
  {
    if (!Guid.TryParse(id, out _))
      return null;

    await using var db = await dbContextFactory.CreateDbContextAsync(ct);
    return await db.Devices.AsNoTracking().FirstOrDefaultAsync(d => d.Id == id, ct);
  }

  /// <summary>The row, locked until the caller's transaction ends, for a compare-before-write.</summary>
  public async Task<DbDevice?> GetForUpdateAsync(
    VmsCfgDbContext db, string id, CancellationToken ct)
  {
    if (!Guid.TryParse(id, out _))
      return null;

    return await db.Devices
      .FromSqlInterpolated($"""SELECT * FROM device WHERE id = {id}::uuid FOR UPDATE""")
      .FirstOrDefaultAsync(ct);
  }

  public async Task<string?> GetConfigAsync(string id, CancellationToken ct)
  {
    if (!Guid.TryParse(id, out _))
      return null;

    await using var db = await dbContextFactory.CreateDbContextAsync(ct);
    return await db.DeviceConfigs.AsNoTracking()
      .Where(c => c.DeviceId == id)
      .Select(c => c.Config)
      .FirstOrDefaultAsync(ct);
  }

  public async Task SetConfigAsync(
    VmsCfgDbContext db, string id, int schemaVersion, string config, CancellationToken ct)
  {
    var row = await db.DeviceConfigs.FirstOrDefaultAsync(c => c.DeviceId == id, ct);
    if (row is null)
    {
      db.DeviceConfigs.Add(new DbDeviceConfig
      {
        DeviceId = id,
        SchemaVersion = schemaVersion,
        Config = config,
      });
      return;
    }

    row.SchemaVersion = schemaVersion;
    row.Config = config;
  }

  public async Task DeleteConfigAsync(VmsCfgDbContext db, string id, CancellationToken ct)
  {
    await db.DeviceConfigs.Where(c => c.DeviceId == id).ExecuteDeleteAsync(ct);
  }

  public async Task<DeviceListPage> ListAsync(
    string kind,
    string integration,
    string containerId,
    string instanceAppId,
    string name,
    bool unassigned,
    bool unassignedInstance,
    string orderBy,
    int pageSize,
    string pageToken,
    CancellationToken ct)
  {
    var size = pageSize <= 0 ? DefaultPageSize : Math.Min(pageSize, MaxPageSize);
    var byId = string.Equals(orderBy, "id", StringComparison.Ordinal);
    var token = DecodeToken(pageToken);

    var sql = new StringBuilder("""
      SELECT id, kind, integration, name, enabled, generation, config_revision, created_at,
             instance_app_id,
             COALESCE((SELECT max(cs.runtime_counter) FROM camera_stream cs
                       WHERE cs.camera_id = device.id), 0) AS runtime_version
      FROM device
      WHERE status = 'active'
        AND NOT EXISTS (
          SELECT 1 FROM node_camera_assignment_fence f
          WHERE f.camera_id = device.id AND f.stop_move_id IS NOT NULL)
        AND NOT EXISTS (
          SELECT 1 FROM node_device_purge_tombstone t
          WHERE t.device_id = device.id)
      """);

    await using var command = dataSource.CreateCommand();

    if (!string.IsNullOrEmpty(kind))
    {
      sql.Append(" AND kind = @kind");
      command.Parameters.AddWithValue("kind", kind);
    }

    if (!string.IsNullOrEmpty(integration))
    {
      sql.Append(" AND integration = @integration");
      command.Parameters.AddWithValue("integration", integration);
    }

    if (!string.IsNullOrEmpty(containerId))
    {
      sql.Append("""
         AND EXISTS (
           SELECT 1 FROM camera_setup c
           WHERE c.camera_id = device.id AND c.server_id = @container)
        """);
      command.Parameters.AddWithValue("container", containerId);
    }

    if (!string.IsNullOrEmpty(instanceAppId))
    {
      sql.Append(" AND instance_app_id = @instance");
      command.Parameters.AddWithValue("instance", instanceAppId);
    }

    if (!string.IsNullOrWhiteSpace(name))
    {
      // The pg_trgm index on the name serves the leading wildcard; a plain B-tree could not.
      sql.Append(" AND name ILIKE '%' || @name || '%'");
      command.Parameters.AddWithValue("name", name.Trim());
    }

    if (unassigned)
    {
      // The palette's "without server" group: no camera_setup row means no deployment container.
      sql.Append("""
         AND NOT EXISTS (
           SELECT 1 FROM camera_setup c
           WHERE c.camera_id = device.id)
        """);
    }

    if (unassignedInstance)
    {
      // The device tree's "unassigned" root; distinct from no container.
      sql.Append(" AND instance_app_id IS NULL");
    }

    if (token is not null)
    {
      if (byId)
      {
        sql.Append(" AND id > @afterId::uuid");
        command.Parameters.AddWithValue("afterId", token.Id);
      }
      else
      {
        sql.Append(" AND (name, id) > (@afterName, @afterId::uuid)");
        command.Parameters.AddWithValue("afterName", token.Name ?? string.Empty);
        command.Parameters.AddWithValue("afterId", token.Id);
      }
    }

    sql.Append(byId
      ? " ORDER BY id LIMIT @size"
      : " ORDER BY name, id LIMIT @size");
    command.CommandText = sql.ToString();
    command.Parameters.AddWithValue("size", size + 1);

    var rows = new List<(DbDevice Device, ulong RuntimeVersion)>(size + 1);
    await using (var reader = await command.ExecuteReaderAsync(ct))
    {
      while (await reader.ReadAsync(ct))
      {
        rows.Add((new DbDevice
        {
          Id = reader.GetGuid(0).ToString(),
          Kind = reader.GetString(1),
          Integration = reader.GetString(2),
          Name = reader.GetString(3),
          Enabled = reader.GetBoolean(4),
          Generation = reader.GetGuid(5),
          ConfigRevision = reader.GetInt64(6),
          CreatedAt = reader.GetDateTime(7),
          InstanceAppId = reader.IsDBNull(8) ? null : reader.GetString(8),
        }, (ulong)Math.Max(0, reader.GetInt64(9))));
      }
    }

    var hasMore = rows.Count > size;
    if (hasMore)
      rows.RemoveAt(rows.Count - 1);

    var devicesOnly = rows.Select(r => r.Device).ToList();
    var containers = await ContainerIdsAsync(devicesOnly, ct);
    var devices = rows
      .Select(row => new DeviceListRow(
        row.Device, containers.GetValueOrDefault(row.Device.Id, string.Empty), row.RuntimeVersion))
      .ToList();

    var nextToken = hasMore && rows.Count > 0
      ? EncodeToken(rows[^1].Device, byId)
      : string.Empty;

    return new DeviceListPage(devices, nextToken);
  }

  public async Task<TrashPage> ListTrashedAsync(
    int pageSize, string pageToken, CancellationToken ct)
  {
    var size = pageSize <= 0 ? DefaultPageSize : Math.Min(pageSize, MaxPageSize);
    var token = DecodeTrashToken(pageToken);

    var sql = new StringBuilder("""
      SELECT id, kind, integration, name, status, trashed_at
      FROM device
      WHERE status <> 'active'
      """);

    await using var command = dataSource.CreateCommand();

    if (token is not null)
    {
      sql.Append(" AND (trashed_at, id) < (@afterAt, @afterId::uuid)");
      command.Parameters.AddWithValue(
        "afterAt", new DateTime(token.TrashedAtTicks, DateTimeKind.Utc));
      command.Parameters.AddWithValue("afterId", token.Id);
    }

    sql.Append(" ORDER BY trashed_at DESC, id DESC LIMIT @size");
    command.CommandText = sql.ToString();
    command.Parameters.AddWithValue("size", size + 1);

    var rows = new List<DbDevice>(size + 1);
    await using (var reader = await command.ExecuteReaderAsync(ct))
    {
      while (await reader.ReadAsync(ct))
      {
        rows.Add(new DbDevice
        {
          Id = reader.GetGuid(0).ToString(),
          Kind = reader.GetString(1),
          Integration = reader.GetString(2),
          Name = reader.GetString(3),
          Status = reader.GetString(4),
          TrashedAt = reader.IsDBNull(5) ? null : reader.GetDateTime(5),
        });
      }
    }

    var hasMore = rows.Count > size;
    if (hasMore)
      rows.RemoveAt(rows.Count - 1);

    var nextToken = hasMore && rows.Count > 0
      ? EncodeTrashToken(rows[^1])
      : string.Empty;

    return new TrashPage(rows, nextToken);
  }

  /// <summary>Every device whose history is still being purged, oldest trash entry first.</summary>
  public async Task<List<DbDevice>> ListPendingPurgeAsync(CancellationToken ct)
  {
    await using var db = await dbContextFactory.CreateDbContextAsync(ct);
    return await db.Devices.AsNoTracking()
      .Where(d => d.Status == DeviceStatuses.Deleting)
      .OrderBy(d => d.TrashedAt)
      .ThenBy(d => d.Id)
      .ToListAsync(ct);
  }

  private async Task<Dictionary<string, string>> ContainerIdsAsync(
    IReadOnlyList<DbDevice> devices, CancellationToken ct)
  {
    var cameraIds = devices
      .Where(d => string.Equals(d.Kind, DeviceKinds.Camera, StringComparison.Ordinal))
      .Select(d => d.Id)
      .ToList();

    if (cameraIds.Count == 0)
      return [];

    await using var db = await dbContextFactory.CreateDbContextAsync(ct);
    var rows = await db.CameraSetups.AsNoTracking()
      .Where(c => cameraIds.Contains(c.CameraId))
      .Select(c => new { c.CameraId, c.ServerId })
      .ToListAsync(ct);

    return rows.ToDictionary(c => c.CameraId, c => c.ServerId, StringComparer.Ordinal);
  }

  private static string EncodeTrashToken(DbDevice last)
  {
    var at = last.TrashedAt ?? throw new InvalidOperationException(
      "a device in the trash has no trashed_at timestamp");
    var token = new TrashToken(at.ToUniversalTime().Ticks, last.Id);
    var json = JsonSerializer.Serialize(token);
    return Convert.ToBase64String(Encoding.UTF8.GetBytes(json));
  }

  private static TrashToken? DecodeTrashToken(string token)
  {
    if (string.IsNullOrEmpty(token))
      return null;

    try
    {
      var json = Encoding.UTF8.GetString(Convert.FromBase64String(token));
      var parsed = JsonSerializer.Deserialize<TrashToken>(json);
      return parsed is { Id: not null } && Guid.TryParse(parsed.Id, out _) ? parsed : null;
    }
    catch (FormatException)
    {
      return null;
    }
    catch (JsonException)
    {
      return null;
    }
  }

  private static string EncodeToken(DbDevice last, bool byId)
  {
    var token = byId
      ? new ListToken(null, last.Id)
      : new ListToken(last.Name, last.Id);
    var json = JsonSerializer.Serialize(token);
    return Convert.ToBase64String(Encoding.UTF8.GetBytes(json));
  }

  private static ListToken? DecodeToken(string token)
  {
    if (string.IsNullOrEmpty(token))
      return null;

    try
    {
      var json = Encoding.UTF8.GetString(Convert.FromBase64String(token));
      var parsed = JsonSerializer.Deserialize<ListToken>(json);
      return parsed is { Id: not null } && Guid.TryParse(parsed.Id, out _) ? parsed : null;
    }
    catch (FormatException)
    {
      return null;
    }
    catch (JsonException)
    {
      return null;
    }
  }
}

public sealed record DeviceListRow(DbDevice Device, string ContainerId, ulong RuntimeVersion = 0);

public sealed record DeviceListPage(IReadOnlyList<DeviceListRow> Rows, string NextPageToken);

public sealed record TrashPage(IReadOnlyList<DbDevice> Rows, string NextPageToken);

public static class DeviceKinds
{
  public const string Camera = "camera";
  public const string Onvif = "onvif";
}
