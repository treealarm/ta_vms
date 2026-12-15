using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using VmsMap.Domain;

namespace VmsMap.Db
{
  /// <summary>
  /// Which devices the registry knows as something other than a camera. A placement row is the
  /// same for every kind, so the two readings that predate it — "a placement is a camera's" and a
  /// row for a device the tree has no node for yet — keep answering with the camera id, while a
  /// device the registry names as a panel or a sensor does not.
  /// </summary>
  internal static class DeviceKindLookup
  {
    public static async Task<HashSet<string>> NonCameraDeviceIdsAsync(
      VmsMapDbContext db,
      IReadOnlyCollection<string> deviceIds,
      CancellationToken ct)
    {
      if (deviceIds.Count == 0)
        return new HashSet<string>(StringComparer.Ordinal);

      var ids = await db.DeviceNodes.AsNoTracking()
        .Where(n => n.source_kind != DeviceObjectId.CameraSource
                    && n.part_kind == DeviceObjectId.DevicePart
                    && deviceIds.Contains(n.source_id))
        .Select(n => n.source_id)
        .Distinct()
        .ToListAsync(ct);
      return ids.ToHashSet(StringComparer.Ordinal);
    }
  }
}
