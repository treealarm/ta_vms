using Npgsql;

namespace VmsCfg.Tests;

// cameras now have a registry row the camera_setup foreign key points at. Tests that seed a camera
// directly use this helper; cleanup goes through the device row, whose cascade removes the rest.
internal static class CameraFixtures
{
  public static async Task InsertCameraAsync(
    NpgsqlDataSource source,
    string cameraId,
    string serverId = "srv1",
    string name = "Hall",
    bool enabled = true)
  {
    await using (var device = source.CreateCommand("""
      INSERT INTO device (id, kind, integration, name, enabled, generation)
      VALUES ($1::uuid, 'camera', 'onvif', $2, $3, gen_random_uuid());
      """))
    {
      device.Parameters.AddWithValue(cameraId);
      device.Parameters.AddWithValue(name);
      device.Parameters.AddWithValue(enabled);
      await device.ExecuteNonQueryAsync();
    }

    await using var camera = source.CreateCommand("""
      INSERT INTO camera_setup (camera_id, server_id, name)
      VALUES ($1::uuid, $2, $3);
      """);
    camera.Parameters.AddWithValue(cameraId);
    camera.Parameters.AddWithValue(serverId);
    camera.Parameters.AddWithValue(name);
    await camera.ExecuteNonQueryAsync();
  }

  public static async Task DeleteCameraAsync(NpgsqlDataSource source, string cameraId)
  {
    await using var command = source.CreateCommand(
      "DELETE FROM device WHERE id = $1::uuid;");
    command.Parameters.AddWithValue(cameraId);
    await command.ExecuteNonQueryAsync();
  }
}
