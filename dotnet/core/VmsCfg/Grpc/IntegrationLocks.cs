using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace VmsCfg;

// The advisory locks the registry and the device lifecycle share. An assignment decision and the
// deletion of the instance it names are decisions on the same rows, so every path that makes one
// takes the same lock — a deletion that checked before a concurrent create committed would
// otherwise clear the new assignment through the instance_app_id foreign key instead of refusing.
internal static class IntegrationLocks
{
  // Keyed by integration: one integration's devices do not serialise against another's.
  private const string DeviceAssignment = "device_assignment";

  public static async Task AcquireDeviceAssignmentAsync(
    NpgsqlConnection connection,
    NpgsqlTransaction transaction,
    string integrationId,
    CancellationToken ct)
  {
    await using var command = new NpgsqlCommand("""
      SELECT pg_advisory_xact_lock(hashtext('device_assignment'), hashtext(@integration_id));
      """, connection, transaction);
    command.Parameters.AddWithValue("integration_id", integrationId);
    await command.ExecuteNonQueryAsync(ct);
  }

  public static Task AcquireDeviceAssignmentAsync(
    VmsCfgDbContext db, string integrationId, CancellationToken ct) =>
    db.Database.ExecuteSqlInterpolatedAsync($"""
      SELECT pg_advisory_xact_lock(hashtext({DeviceAssignment}), hashtext({integrationId}));
      """, ct);
}
