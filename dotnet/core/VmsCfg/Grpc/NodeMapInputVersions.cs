using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;

namespace VmsCfg;

/// <summary>
/// The VmsCfg-side dependencies of a node's executable map slice, as named versions. The map
/// slice is built for these versions and the same versions are checked again in ta_cfg before
/// the reference is stored, so a declaration change during the network round-trip forces a
/// rebuild instead of combining two states.
/// </summary>
public static class NodeMapInputVersions
{
  private const string CameraKind = "camera";
  private const string ActiveStatus = "active";

  public static async Task<IReadOnlyList<MapInputVersion>> CollectAsync(
    VmsCfgDbContext db, string serverId, CancellationToken ct)
  {
    var cameras = await (
      from camera in db.CameraSetups.AsNoTracking()
      join device in db.Devices.AsNoTracking() on camera.CameraId equals device.Id
      where camera.ServerId == serverId && device.Kind == CameraKind && device.Status == ActiveStatus
      orderby camera.CameraId
      select new { camera.CameraId, device.ConfigRevision }).ToListAsync(ct);
    var cameraIds = cameras.Select(c => c.CameraId).ToList();

    var placedAppIds = await (
      from i in db.IntegrationInstances.AsNoTracking()
      join p in db.IntegrationInstancePlacements.AsNoTracking() on i.AppId equals p.AppId
      where p.DeploymentNode == serverId
      select i.AppId).Distinct().ToListAsync(ct);
    var placedDeviceRows = placedAppIds.Count == 0
      ? []
      : await db.Devices.AsNoTracking()
          .Where(d => d.Status == ActiveStatus && d.Kind != CameraKind &&
                      d.InstanceAppId != null && placedAppIds.Contains(d.InstanceAppId))
          .OrderBy(d => d.Id)
          .Select(d => new { d.Id, d.ConfigRevision })
          .ToListAsync(ct);
    var placedDevices = placedDeviceRows
      .Select(d => (d.Id, d.ConfigRevision))
      .ToList();

    var armed = cameraIds.Count == 0
      ? new Dictionary<string, bool>(StringComparer.Ordinal)
      : (await db.CameraStates.AsNoTracking()
          .Where(s => cameraIds.Contains(s.CameraId))
          .ToListAsync(ct))
        .ToDictionary(s => s.CameraId, s => s.Armed, StringComparer.Ordinal);

    List<DbDeviceSettings> parts = cameraIds.Count == 0
      ? []
      : await (
          from part in db.DeviceSettings.AsNoTracking()
          join camera in db.CameraSetups.AsNoTracking() on part.CameraId equals camera.CameraId
          join device in db.Devices.AsNoTracking() on camera.CameraId equals device.Id
          where camera.ServerId == serverId && device.Kind == CameraKind &&
                device.Status == ActiveStatus
          orderby part.CameraId, part.Kind, part.Token
          select part).ToListAsync(ct);
    var partsByCamera = parts.GroupBy(p => p.CameraId, StringComparer.Ordinal)
      .ToDictionary(g => g.Key, PartsHash, StringComparer.Ordinal);

    var versions = new List<MapInputVersion>(cameras.Count * 3 + placedDevices.Count);
    foreach (var camera in cameras)
    {
      versions.Add(new MapInputVersion(
        $"device:{camera.CameraId}",
        camera.ConfigRevision.ToString(CultureInfo.InvariantCulture)));
      versions.Add(new MapInputVersion(
        $"armed:{camera.CameraId}", armed.GetValueOrDefault(camera.CameraId) ? "true" : "false"));
      versions.Add(new MapInputVersion(
        $"parts:{camera.CameraId}",
        partsByCamera.GetValueOrDefault(camera.CameraId, EmptyPartsHash)));
    }
    foreach (var device in placedDevices)
    {
      versions.Add(new MapInputVersion(
        $"device:{device.Id}", device.ConfigRevision.ToString(CultureInfo.InvariantCulture)));
    }
    return versions.OrderBy(v => v.Name, StringComparer.Ordinal).ToList();
  }

  private static string PartsHash(IEnumerable<DbDeviceSettings> rows)
  {
    var builder = new StringBuilder();
    foreach (var row in rows.OrderBy(r => r.Kind, StringComparer.Ordinal)
               .ThenBy(r => r.Token, StringComparer.Ordinal))
      builder.Append(row.Kind).Append('\0').Append(row.Token).Append('\0').Append(row.Name).Append('\n');
    return Hash(builder.ToString());
  }

  private static string Hash(string value) =>
    Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

  private static readonly string EmptyPartsHash = Hash(string.Empty);

}
