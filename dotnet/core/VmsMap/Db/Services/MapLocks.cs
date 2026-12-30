using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;

namespace VmsMap.Db
{
  /// <summary>
  /// The map's transitive locks in the one order they may be taken:
  /// <c>device-node → camera-state → device-placement → alarm → device-diagram → hierarchy</c>.
  ///
  /// The device-node lock serialises one device's snapshots and events: the cursor a message is
  /// compared against and the rows it writes are one value. It comes first because a device's rows
  /// are read before the states they change are written. The camera-state lock serialises the
  /// read-modify-write of an object's full state set; the alarm lock serialises the aggregation
  /// that follows it. A placement comes before the alarm because removing one recomputes alarms
  /// inside the same transaction; the hierarchy lock comes last because the paths that write the
  /// tree and then recompute alarms — <see cref="MapUpdateService"/> — take the alarm lock first,
  /// and <c>DeviceDiagramService</c> already holds camera-state and alarm when it moves a node.
  /// Taking them in another order in one handler and this order in another is a deadlock, so no
  /// new code writes <c>pg_advisory_xact_lock</c> by hand — a grep test enforces that, and this
  /// class is the only place the lock names live.
  /// <para>
  /// Which operation takes which key, and what each key protects, is the matrix in
  /// <c>docs/maps/locks.md</c>; a new write path belongs there before it writes a row.
  /// </para>
  /// </summary>
  internal static class MapLocks
  {
    public const string CameraState = "ta_map_camera_state";
    public const string Alarm = "ta_map_alarm";

    /// <summary>The tree itself: a move reads it and writes it, and the two must not interleave.</summary>
    public const string Hierarchy = "ta_map_hierarchy";

    /// <summary>Installing or removing the demo world is once-only work for the whole deployment.</summary>
    private const long DemoInstallKey = 0x74615f64656d6f31; // "ta_demo1"

    /// <summary>
    /// Serialises one device's snapshots and events. A snapshot is one observation of the whole
    /// device: the cursor it is compared against and the parts it writes must not be interleaved
    /// with another message of the same device, or the older observation lands last. It is the
    /// registry key, not user text — ids are coerced UUIDs.
    /// <para>
    /// It is the first lock of the map's order: the device's rows are read before the states they
    /// change are written, and every writer of those rows takes it before <c>camera-state</c>.
    /// </para>
    /// </summary>
    public static Task AcquireDeviceNodeAsync(
      VmsMapDbContext db, string sourceKind, string sourceId, CancellationToken ct = default) =>
      AcquireAsync(db, DeviceNodeKey(sourceKind, sourceId), ct);

    /// <summary>The advisory key of one device, as <c>pg_locks</c> reports it.</summary>
    internal static string DeviceNodeKey(string sourceKind, string sourceId) =>
      $"ta_map_device_node:{sourceKind}:{sourceId}";

    /// <summary>Must be taken before the alarm lock.</summary>
    public static Task AcquireCameraStateAsync(VmsMapDbContext db, CancellationToken ct = default) =>
      AcquireAsync(db, CameraState, ct);

    /// <summary>Taken after the camera-state lock when both are needed.</summary>
    public static Task AcquireAlarmAsync(VmsMapDbContext db, CancellationToken ct = default) =>
      AcquireAsync(db, Alarm, ct);

    /// <summary>
    /// Serialises tree changes for the whole deployment. A cycle is a property of the tree, not of
    /// one node, so the lock cannot be keyed by node; tree writes are configuration changes, not a
    /// hot path, which is what makes one key affordable. It is taken last: a writer that also
    /// recomputes alarms has already taken the alarm lock by then.
    /// </summary>
    public static Task AcquireHierarchyAsync(VmsMapDbContext db, CancellationToken ct = default) =>
      AcquireAsync(db, Hierarchy, ct);

    /// <summary>
    /// Serialises one device's placements. Two requests for the same canvas both find no picture
    /// and each would create one; the canvas is derived (geo_objects.canvas_id), so the schema
    /// cannot say "one picture per device per canvas" and the write is serialised per device.
    /// </summary>
    public static async Task AcquireDevicePlacementAsync(
      VmsMapDbContext db, string deviceId, CancellationToken ct = default)
    {
      if (!db.Database.IsRelational())
        return;
      RequireTransaction(db);

      var name = $"ta_map_device_placement:{deviceId}";
      await db.Database.ExecuteSqlInterpolatedAsync(
        $"SELECT pg_advisory_xact_lock(hashtext({name}));", ct);
    }

    /// <summary>
    /// Both of the map's transitive locks, in the one order they may be taken. An alarm transition
    /// changes a row, the object's state set and the aggregation above it, so it holds both; taking
    /// them through this method is what keeps every path on the same prefix.
    /// </summary>
    public static async Task AcquireAllAsync(VmsMapDbContext db, CancellationToken ct = default)
    {
      await AcquireCameraStateAsync(db, ct);
      await AcquireAlarmAsync(db, ct);
    }

    /// <summary>
    /// Serialises one device's diagram work: reconciliation, placement, binding and the removal
    /// that takes all of it away. The key is the device, not the slot: the device's canonical
    /// diagrams may differ by slot, but these operations of one device have to exclude each other.
    /// It is the registry key, not user text — ids are coerced UUIDs.
    /// </summary>
    public static async Task AcquireDeviceDiagramAsync(
      VmsMapDbContext db, string sourceKind, string sourceId,
      CancellationToken ct = default)
    {
      if (!db.Database.IsRelational())
        return;
      RequireTransaction(db);

      var name = $"ta_map_device_diagram:{sourceKind}:{sourceId}";
      await db.Database.ExecuteSqlInterpolatedAsync(
        $"SELECT pg_advisory_xact_lock(hashtext({name}));", ct);
    }

    /// <summary>
    /// Serialises publishing one node's executable map slice: the revision check and the insert of
    /// that revision must not interleave or two replicas would hand out different bytes under the
    /// same number. A one-time-per-revision CAS guard, not one of the five map locks.
    /// </summary>
    public static async Task AcquireNodeExecutableSliceAsync(
      VmsMapDbContext db, string serverId, CancellationToken ct = default)
    {
      if (!db.Database.IsRelational())
        return;
      RequireTransaction(db);

      const string name = "node_executable_slice";
      await db.Database.ExecuteSqlInterpolatedAsync(
        $"SELECT pg_advisory_xact_lock(hashtext({name}), hashtext({serverId}));", ct);
    }

    public static async Task AcquireDemoInstallAsync(VmsMapDbContext db, CancellationToken ct = default)
    {
      if (!db.Database.IsRelational())
        return;
      RequireTransaction(db);

      // Parameterised, even though the key is a constant: raw interpolation is what the EF
      // analyzer refuses, and there is no reason to ask for an exception here.
      await db.Database.ExecuteSqlInterpolatedAsync(
        $"SELECT pg_advisory_xact_lock({DemoInstallKey});", ct);
    }

    private static async Task AcquireAsync(
      VmsMapDbContext db, string name, CancellationToken ct)
    {
      if (!db.Database.IsRelational())
        return;
      RequireTransaction(db);

      // The name is one of the constants above, never anything built from input; the
      // parameter keeps the statement from being assembled by interpolation.
      await db.Database.ExecuteSqlInterpolatedAsync(
        $"SELECT pg_advisory_xact_lock(hashtext({name}));", ct);
    }

    /// <summary>
    /// An advisory transaction lock taken outside a transaction is released by the statement that
    /// took it, so it protects nothing — a caller would believe it is serialised when it is not.
    /// Every write path opens its transaction first; this makes a path that forgets fail loudly
    /// instead of racing. The in-memory provider the tests use has no advisory locks and no
    /// transactions, so the rule applies only to a relational provider.
    /// </summary>
    private static void RequireTransaction(VmsMapDbContext db)
    {
      if (db.Database.CurrentTransaction is null)
        throw new InvalidOperationException(
          "An advisory lock protects nothing outside a transaction: open one before taking the lock");
    }
  }
}
