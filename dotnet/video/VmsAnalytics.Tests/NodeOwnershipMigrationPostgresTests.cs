using Npgsql;

namespace VmsAnalytics.Tests;

[Collection("analytics-postgres")]
public sealed class NodeOwnershipMigrationPostgresTests
{
  private const string CameraId = TestDetection.CameraA;
  private const string PersonKind = "person";

  [PostgresFact]
  public async Task NodeOwnershipMigrationBackfillsVmsAndRequiresServerIdOnNewRows()
  {
    await using var fixture = await AnalyticsPostgres.OpenAsync();
    if (fixture is null) return;

    var schema = "ownership_mig_" + Guid.NewGuid().ToString("N");
    await using var connection = await fixture.DataSource.OpenConnectionAsync();
    try
    {
      await using (var create = new NpgsqlCommand($"CREATE SCHEMA \"{schema}\"", connection))
        await create.ExecuteNonQueryAsync();
      await using (var path = new NpgsqlCommand(
        $"SET search_path TO \"{schema}\", public", connection))
        await path.ExecuteNonQueryAsync();

      foreach (var file in new[]
               {
                 "0000_init.sql", "0001_identity.sql", "0002_search.sql",
                 "0003_sessions_idempotency.sql",
               })
        await AnalyticsPostgres.RunMigrationAsync(connection, file);

      long detectionId;
      await using (var insert = new NpgsqlCommand("""
        INSERT INTO detections (camera_id, track_id, kind, confidence, detected_at)
        VALUES (@camera, 1, @kind, 0.9, now()) RETURNING id
        """, connection))
      {
        insert.Parameters.AddWithValue("camera", Guid.Parse(CameraId));
        insert.Parameters.AddWithValue("kind", PersonKind);
        detectionId = (long)(await insert.ExecuteScalarAsync())!;
      }
      await using (var delivery = new NpgsqlCommand("""
        INSERT INTO detection_deliveries (camera_id, track_id, kind, detected_at, detection_id)
        VALUES (@camera, 1, @kind, now(), @detection)
        """, connection))
      {
        delivery.Parameters.AddWithValue("camera", Guid.Parse(CameraId));
        delivery.Parameters.AddWithValue("kind", PersonKind);
        delivery.Parameters.AddWithValue("detection", detectionId);
        await delivery.ExecuteNonQueryAsync();
      }

      await AnalyticsPostgres.RunMigrationAsync(connection, "0004_node_ownership.sql");

      await using (var preserved = new NpgsqlCommand("""
        SELECT (SELECT server_id FROM detections WHERE id = @id),
               (SELECT server_id FROM detection_deliveries WHERE detection_id = @id),
               (SELECT count(*)
                FROM information_schema.columns
                WHERE table_schema = @schema
                  AND table_name IN ('detections', 'detection_deliveries')
                  AND column_name = 'server_id'
                  AND column_default IS NULL)
        """, connection))
      {
        preserved.Parameters.AddWithValue("id", detectionId);
        preserved.Parameters.AddWithValue("schema", schema);
        await using var reader = await preserved.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.Equal(ExpectedLegacyServer, reader.GetString(0));
        Assert.Equal(ExpectedLegacyServer, reader.GetString(1));
        Assert.Equal(2L, reader.GetInt64(2));
      }

      await using (var missing = new NpgsqlCommand("""
        INSERT INTO detections (camera_id, track_id, kind, confidence, detected_at)
        VALUES (@camera, 2, @kind, 0.9, now())
        """, connection))
      {
        missing.Parameters.AddWithValue("camera", Guid.Parse(CameraId));
        missing.Parameters.AddWithValue("kind", PersonKind);
        var ex = await Assert.ThrowsAsync<PostgresException>(() => missing.ExecuteNonQueryAsync());
        Assert.Equal(PostgresErrorCodes.NotNullViolation, ex.SqlState);
      }

      await using (var explicitOwner = new NpgsqlCommand("""
        INSERT INTO detections (camera_id, track_id, kind, confidence, detected_at, server_id)
        VALUES (@camera, 3, @kind, 0.9, now(), 'vms-hall')
        """, connection))
      {
        explicitOwner.Parameters.AddWithValue("camera", Guid.Parse(CameraId));
        explicitOwner.Parameters.AddWithValue("kind", PersonKind);
        await explicitOwner.ExecuteNonQueryAsync();
      }
    }
    finally
    {
      await using var drop = new NpgsqlCommand(
        $"DROP SCHEMA IF EXISTS \"{schema}\" CASCADE", connection);
      await drop.ExecuteNonQueryAsync();
    }
  }

  private const string ExpectedLegacyServer = "vms";
}
