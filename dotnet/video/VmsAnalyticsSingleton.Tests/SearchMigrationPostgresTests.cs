using Npgsql;

namespace VmsAnalyticsSingleton.Tests;

[Collection("analytics-postgres")]
public sealed class SearchMigrationPostgresTests
{
  private const string CameraA = "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa";
  private const string CameraB = "bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb";
  private const string PersonKind = "person";
  private const string FaceKind = "face";
  private const string Model = "reid";

  [PostgresFact]
  public async Task SearchMigrationBackfillsCameraTimeAndRegistersSpaces()
  {
    await using var fixture = await AnalyticsPostgres.OpenAsync();
    if (fixture is null) return;

    var schema = "search_mig_" + Guid.NewGuid().ToString("N");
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

      var atA = new DateTime(2026, 12, 23, 10, 0, 0, DateTimeKind.Utc);
      var atB = atA.AddMinutes(5);
      var atFace = atA.AddMinutes(10);
      await InsertDetectionWithEmbeddingAsync(
        connection, CameraA, atA, PersonKind, Model, "[1,0]");
      await InsertDetectionWithEmbeddingAsync(
        connection, CameraB, atB, PersonKind, Model, "[0.6,0.8]");
      await InsertDetectionWithEmbeddingAsync(
        connection, CameraA, atFace, FaceKind, string.Empty, "[0,1]");

      await AnalyticsPostgres.RunMigrationAsync(connection, "0002_search.sql");

      await using (var rows = new NpgsqlCommand("""
        SELECT count(*)
        FROM detection_embeddings e
        JOIN detections d ON d.id = e.detection_id
        WHERE e.camera_id IS DISTINCT FROM d.camera_id
           OR e.detected_at IS DISTINCT FROM d.detected_at
        """, connection))
      {
        Assert.Equal(0L, (long)(await rows.ExecuteScalarAsync())!);
      }

      await using (var projection = new NpgsqlCommand("""
        SELECT camera_id, detected_at
        FROM detection_embeddings
        WHERE kind = @kind AND detected_at = @at
        """, connection))
      {
        projection.Parameters.AddWithValue("kind", PersonKind);
        projection.Parameters.AddWithValue("at", atA);
        await using var reader = await projection.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.Equal(Guid.Parse(CameraA), reader.GetGuid(0));
        Assert.Equal(atA, reader.GetDateTime(1));
      }

      await using (var spaces = new NpgsqlCommand(
        "SELECT kind, model, dim FROM embedding_spaces ORDER BY kind, model, dim", connection))
      await using (var reader = await spaces.ExecuteReaderAsync())
      {
        var rows = new List<(string Kind, string Model, int Dim)>();
        while (await reader.ReadAsync())
          rows.Add((reader.GetString(0), reader.GetString(1), reader.GetInt32(2)));
        Assert.Equal(
          [(FaceKind, string.Empty, 2), (PersonKind, Model, 2)],
          rows);
      }

      await using (var nullable = new NpgsqlCommand("""
        SELECT count(*)
        FROM information_schema.columns
        WHERE table_schema = @schema
          AND table_name = 'detection_embeddings'
          AND column_name IN ('camera_id', 'detected_at')
          AND is_nullable = 'YES'
        """, connection))
      {
        nullable.Parameters.AddWithValue("schema", schema);
        Assert.Equal(0L, (long)(await nullable.ExecuteScalarAsync())!);
      }
    }
    finally
    {
      await using var drop = new NpgsqlCommand(
        $"DROP SCHEMA IF EXISTS \"{schema}\" CASCADE", connection);
      await drop.ExecuteNonQueryAsync();
    }
  }

  private static async Task InsertDetectionWithEmbeddingAsync(
    NpgsqlConnection connection, string cameraId, DateTime detectedAt,
    string kind, string model, string vector)
  {
    long detectionId;
    await using (var detection = new NpgsqlCommand("""
      INSERT INTO detections (camera_id, track_id, kind, confidence, detected_at)
      VALUES (@camera, 1, @kind, 0.9, @detectedAt)
      RETURNING id
      """, connection))
    {
      detection.Parameters.AddWithValue("camera", Guid.Parse(cameraId));
      detection.Parameters.AddWithValue("kind", kind);
      detection.Parameters.AddWithValue("detectedAt", detectedAt);
      detectionId = (long)(await detection.ExecuteScalarAsync())!;
    }

    await using var embedding = new NpgsqlCommand("""
      INSERT INTO detection_embeddings (detection_id, kind, dim, embedding, model)
      VALUES (@detection, @kind, 2, CAST(CAST(@vector AS text) AS vector), @model)
      """, connection);
    embedding.Parameters.AddWithValue("detection", detectionId);
    embedding.Parameters.AddWithValue("kind", kind);
    embedding.Parameters.AddWithValue("vector", vector);
    embedding.Parameters.AddWithValue("model", model);
    await embedding.ExecuteNonQueryAsync();
  }
}
