using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using VmsMap.Db;
using VmsMap.Domain;

namespace VmsMap.Adapter
{
  /// <summary>
  /// The kind's own tables when its device leaves the map. The canonical node, the parts, the
  /// replicas and the diagrams are the tree's business and are removed by DeviceNodeService; what
  /// has no foreign key into the tree is the handler's.
  /// </summary>
  internal interface IDeviceRemovalHandler
  {
    bool Handles(string kind);

    Task PrepareAsync(VmsMapDbContext db, string kind, string id, CancellationToken ct);
  }

  /// <summary>Every kind without tables of its own: the tree removal is the whole removal.</summary>
  internal sealed class GenericDeviceRemovalHandler : IDeviceRemovalHandler
  {
    public static readonly GenericDeviceRemovalHandler Instance = new();

    public bool Handles(string kind) => true;

    public Task PrepareAsync(VmsMapDbContext db, string kind, string id, CancellationToken ct) =>
      Task.CompletedTask;
  }

  /// <summary>
  /// A camera's observations outlive its device row because they are placed by survey and stored
  /// in the map's own tables. They have no foreign key to VmsCfg, so they go here.
  /// </summary>
  internal sealed class CameraDeviceRemovalHandler : IDeviceRemovalHandler
  {
    public bool Handles(string kind) =>
      string.Equals(kind, DeviceObjectId.CameraSource, StringComparison.Ordinal);

    public async Task PrepareAsync(
      VmsMapDbContext db, string kind, string id, CancellationToken ct)
    {
      db.DevicePlacements.RemoveRange(
        await db.DevicePlacements.Where(p => p.device_id == id).ToListAsync(ct));
      db.PtzGeoObservations.RemoveRange(
        await db.PtzGeoObservations.Where(o => o.camera_id == id).ToListAsync(ct));
      db.GroundObservations.RemoveRange(
        await db.GroundObservations.Where(o => o.camera_id == id).ToListAsync(ct));
      await db.SaveChangesAsync(ct);
    }
  }
}
