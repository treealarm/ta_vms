using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;

namespace VmsAnalytics;

/// <summary>
/// Durable tombstone of a camera whose analytics history is being purged (plan 47d §3). The
/// purger writes it before deleting rows, delayed detections for the camera are dropped, and it
/// survives restarts. A genuinely new camera incarnation clears it when its watch starts again.
/// </summary>
public sealed class DeviceHistoryTombstoneStore(IDbContextFactory<AnalyticsDbContext> dbFactory)
{
  private readonly ConcurrentDictionary<string, bool> _cache = new(StringComparer.Ordinal);

  public async Task<bool> IsTombstonedAsync(string cameraId, CancellationToken ct)
  {
    var key = Normalize(cameraId);
    if (key is null)
      return false;
    if (_cache.TryGetValue(key, out var cached))
      return cached;
    await using var db = await dbFactory.CreateDbContextAsync(ct);
    var exists = await db.DeviceHistoryTombstones.AsNoTracking()
      .AnyAsync(t => t.CameraId == key, ct);
    _cache[key] = exists;
    return exists;
  }

  public async Task MarkAsync(string cameraId, CancellationToken ct)
  {
    var key = Normalize(cameraId);
    if (key is null)
      return;
    await using var db = await dbFactory.CreateDbContextAsync(ct);
    if (!await db.DeviceHistoryTombstones.AnyAsync(t => t.CameraId == key, ct))
    {
      db.DeviceHistoryTombstones.Add(new DbDeviceHistoryTombstone
      {
        CameraId = key,
        PurgedAt = DateTime.UtcNow,
      });
      await db.SaveChangesAsync(ct);
    }
    _cache[key] = true;
  }

  public async Task ClearAsync(string cameraId, CancellationToken ct)
  {
    var key = Normalize(cameraId);
    if (key is null)
      return;
    await using var db = await dbFactory.CreateDbContextAsync(ct);
    var row = await db.DeviceHistoryTombstones.SingleOrDefaultAsync(t => t.CameraId == key, ct);
    if (row is not null)
    {
      db.DeviceHistoryTombstones.Remove(row);
      await db.SaveChangesAsync(ct);
    }
    _cache.TryRemove(key, out _);
  }

  private static string? Normalize(string cameraId) =>
    Guid.TryParse(cameraId, out var id) ? id.ToString("D") : null;
}
