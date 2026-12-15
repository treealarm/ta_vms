using Npgsql;

namespace VmsCfg;

/// <summary>
/// Refuses to drop VmsCfg's legacy arming columns while the settings they hold may not have been
/// imported into VmsMap by release D1. The import marker is the map's proof that the one-time
/// import finished; a database with no non-default legacy values has nothing to lose.
/// </summary>
internal static class LegacyArmingGuard
{
  internal const string ImportMarkerKey = "object-settings-seeded";
  internal const string ImportMarkerValue = "1";

  internal static async Task RequireImportedAsync(
    NpgsqlConnection connection,
    Func<CancellationToken, Task<string?>> readMarker,
    CancellationToken ct)
  {
    if (!await HasLegacySettingsAsync(connection, ct))
      return;

    var marker = await readMarker(ct);
    if (string.Equals(marker, ImportMarkerValue, StringComparison.Ordinal))
      return;

    throw new InvalidOperationException(
      "VmsCfg: this database still holds arming settings to import from release D1, but the "
      + $"state store marker '{ImportMarkerKey}' is not set. Run release D1 (VmsMap) to "
      + "completion before installing D2: this release drops the legacy columns, and they are "
      + "the only source the map can import from.");
  }

  /// <summary>
  /// True when this database is still on the pre-D2 schema and at least one camera mode or input
  /// alarm rule is non-default. A fresh database, an already migrated one and one with default
  /// values only all answer false.
  /// </summary>
  internal static async Task<bool> HasLegacySettingsAsync(
    NpgsqlConnection connection, CancellationToken ct)
  {
    await using (var columns = new NpgsqlCommand("""
      SELECT count(*) FROM information_schema.columns
      WHERE table_schema = current_schema()
        AND (
          (table_name = 'camera_states' AND column_name = 'arm_mode')
          OR (table_name = 'device_settings'
              AND column_name IN ('arm_mode', 'trigger_on', 'alarm_enabled')));
      """, connection))
    {
      if (Convert.ToInt64(await columns.ExecuteScalarAsync(ct) ?? 0L) < 4)
        return false;
    }

    await using var values = new NpgsqlCommand("""
      SELECT EXISTS (
        SELECT 1 FROM camera_states WHERE arm_mode <> 'inherit')
      OR EXISTS (
        SELECT 1 FROM device_settings
        WHERE arm_mode <> 'inherit' OR trigger_on IS NOT NULL OR alarm_enabled);
      """, connection);
    return (bool)(await values.ExecuteScalarAsync(ct) ?? false);
  }
}
