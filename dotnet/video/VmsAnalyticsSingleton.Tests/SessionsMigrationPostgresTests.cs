using Npgsql;

namespace VmsAnalyticsSingleton.Tests;

[Collection("analytics-postgres")]
public sealed class SessionsMigrationPostgresTests
{
  private const string CameraId = TestDetection.CameraA;
  private const string PersonKind = "person";

  [PostgresFact]
  public async Task SessionsIdempotencyMigrationKeepsDataAndCreatesConstrainedTables()
  {
    await using var fixture = await AnalyticsPostgres.OpenAsync();
    if (fixture is null) return;

    var schema = "sessions_mig_" + Guid.NewGuid().ToString("N");
    await using var connection = await fixture.DataSource.OpenConnectionAsync();
    try
    {
      await using (var create = new NpgsqlCommand($"CREATE SCHEMA \"{schema}\"", connection))
        await create.ExecuteNonQueryAsync();
      await using (var path = new NpgsqlCommand(
        $"SET search_path TO \"{schema}\", public", connection))
        await path.ExecuteNonQueryAsync();

      await AnalyticsPostgres.RunMigrationAsync(connection, "0000_init.sql");
      await AnalyticsPostgres.RunMigrationAsync(connection, "0001_identity.sql");
      await AnalyticsPostgres.RunMigrationAsync(connection, "0002_search.sql");

      long detectionId;
      await using (var insert = new NpgsqlCommand("""
        INSERT INTO detections (camera_id, track_id, kind, confidence, detected_at, event_id, object_id)
        VALUES (@camera, 1, @kind, 0.9, now(), 'evt-old', 'obj-old')
        RETURNING id
        """, connection))
      {
        insert.Parameters.AddWithValue("camera", Guid.Parse(CameraId));
        insert.Parameters.AddWithValue("kind", PersonKind);
        detectionId = (long)(await insert.ExecuteScalarAsync())!;
      }
      await using (var merge = new NpgsqlCommand(
        "INSERT INTO object_merges (left_id, right_id) VALUES ('obj-a', 'obj-b')", connection))
        await merge.ExecuteNonQueryAsync();

      await AnalyticsPostgres.RunMigrationAsync(connection, "0003_sessions_idempotency.sql");

      await using (var preserved = new NpgsqlCommand("""
        SELECT d.event_id, d.object_id,
               (SELECT count(*) FROM object_merges)::int AS "Merges",
               (SELECT count(*) FROM object_sessions)::int AS "Sessions",
               (SELECT count(*) FROM detection_deliveries)::int AS "Deliveries"
        FROM detections d WHERE d.id = @id
        """, connection))
      {
        preserved.Parameters.AddWithValue("id", detectionId);
        await using var reader = await preserved.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.Equal("evt-old", reader.GetString(0));
        Assert.Equal("obj-old", reader.GetString(1));
        Assert.Equal(1, reader.GetInt32(2));
        Assert.Equal(0, reader.GetInt32(3));
        Assert.Equal(0, reader.GetInt32(4));
      }

      await using (var invalidCrop = new NpgsqlCommand("""
        INSERT INTO detection_deliveries (camera_id, track_id, kind, detected_at, crop_state)
        VALUES (@camera, 1, @kind, now(), 'bogus')
        """, connection))
      {
        invalidCrop.Parameters.AddWithValue("camera", Guid.Parse(CameraId));
        invalidCrop.Parameters.AddWithValue("kind", PersonKind);
        var ex = await Assert.ThrowsAsync<PostgresException>(
          () => invalidCrop.ExecuteNonQueryAsync());
        Assert.Equal(PostgresErrorCodes.CheckViolation, ex.SqlState);
      }

      await using (var first = new NpgsqlCommand("""
        INSERT INTO detection_deliveries (camera_id, track_id, kind, detected_at, detection_id)
        VALUES (@camera, 1, @kind, now(), @detection)
        """, connection))
      {
        first.Parameters.AddWithValue("camera", Guid.Parse(CameraId));
        first.Parameters.AddWithValue("kind", PersonKind);
        first.Parameters.AddWithValue("detection", detectionId);
        await first.ExecuteNonQueryAsync();
      }

      await using (var duplicate = new NpgsqlCommand("""
        INSERT INTO detection_deliveries (camera_id, track_id, kind, detected_at, detection_id)
        VALUES (@camera, 2, @kind, now(), @detection)
        """, connection))
      {
        duplicate.Parameters.AddWithValue("camera", Guid.Parse(CameraId));
        duplicate.Parameters.AddWithValue("kind", PersonKind);
        duplicate.Parameters.AddWithValue("detection", detectionId);
        var ex = await Assert.ThrowsAsync<PostgresException>(
          () => duplicate.ExecuteNonQueryAsync());
        Assert.Equal(PostgresErrorCodes.UniqueViolation, ex.SqlState);
      }

      await using (var delete = new NpgsqlCommand(
        "DELETE FROM detections WHERE id = @id", connection))
      {
        delete.Parameters.AddWithValue("id", detectionId);
        await delete.ExecuteNonQueryAsync();
      }
      await using (var cascade = new NpgsqlCommand(
        "SELECT count(*) FROM detection_deliveries", connection))
        Assert.Equal(0L, (long)(await cascade.ExecuteScalarAsync())!);
    }
    finally
    {
      await using var drop = new NpgsqlCommand(
        $"DROP SCHEMA IF EXISTS \"{schema}\" CASCADE", connection);
      await drop.ExecuteNonQueryAsync();
    }
  }
}
