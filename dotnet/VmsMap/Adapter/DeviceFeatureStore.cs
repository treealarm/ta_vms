using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using VmsMap.Db;
using VmsMap.Domain;

namespace VmsMap.Adapter
{
  /// <summary>
  /// The features a device reports, stored against its canonical node. A snapshot replaces the
  /// set; the catalog's declared set is not copied here, because a feature is what the device says
  /// about itself rather than what its kind allows.
  /// </summary>
  internal sealed class DeviceFeatureStore(VmsMapDbContext db)
  {
    public async Task ReplaceAsync(
      string canonicalObjectId,
      IReadOnlyCollection<string> features,
      CancellationToken ct)
    {
      var guid = Utils.ConvertObjectIdToGuid(canonicalObjectId);
      if (guid is null)
      {
        // An id that is not an object id cannot own rows; a malformed one is a bug in the caller.
        return;
      }

      var set = features
        .Where(feature => !string.IsNullOrWhiteSpace(feature))
        .Distinct(StringComparer.Ordinal)
        .ToList();

      if (db.Database.IsRelational())
      {
        await db.Database.ExecuteSqlInterpolatedAsync($"""
          INSERT INTO device_feature (node_id, feature)
          SELECT {guid.Value}, feature FROM unnest({set.ToArray()}::text[]) AS f(feature)
          ON CONFLICT (node_id, feature) DO NOTHING;

          DELETE FROM device_feature
          WHERE node_id = {guid.Value}
            AND NOT (feature = ANY({set.ToArray()}::text[]));
          """, ct);
        return;
      }

      var stored = await db.DeviceFeatures
        .Where(f => f.node_id == guid.Value)
        .ToListAsync(ct);

      db.DeviceFeatures.RemoveRange(stored.Where(f => !set.Contains(f.feature, StringComparer.Ordinal)));
      var existing = stored.Select(f => f.feature).ToHashSet(StringComparer.Ordinal);
      db.DeviceFeatures.AddRange(set
        .Where(feature => !existing.Contains(feature))
        .Select(feature => new DBDeviceFeature { node_id = guid.Value, feature = feature }));

      await db.SaveChangesAsync(ct);
    }

    public async Task<IReadOnlyList<string>> ListAsync(
      string canonicalObjectId, CancellationToken ct)
    {
      var guid = Utils.ConvertObjectIdToGuid(canonicalObjectId);
      if (guid is null)
        return [];

      return await db.DeviceFeatures.AsNoTracking()
        .Where(f => f.node_id == guid.Value)
        .OrderBy(f => f.feature)
        .Select(f => f.feature)
        .ToListAsync(ct);
    }
  }
}
