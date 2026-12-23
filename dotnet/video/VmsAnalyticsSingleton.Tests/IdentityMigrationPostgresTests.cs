using System.Buffers.Binary;
using Npgsql;
using NpgsqlTypes;
using Pgvector;

namespace VmsAnalyticsSingleton.Tests;

[Collection("analytics-postgres")]
public sealed class IdentityMigrationPostgresTests
{
  private static readonly float[][] Vectors =
  [
    [1f, 0f],
    [0.6f, 0.8f],
    [0.8f, 0.6f],
  ];

  private static readonly string?[] Models = [null, "reid", null];
  private const string PersonKind = "person";
  private const string CameraId = "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa";

  [PostgresFact]
  public async Task ByteaToVectorMigrationPreservesCosinesRowsAndModelMapping()
  {
    await using var fixture = await AnalyticsPostgres.OpenAsync();
    if (fixture is null) return;

    var schema = "mig_" + Guid.NewGuid().ToString("N");
    await using var connection = await fixture.DataSource.OpenConnectionAsync();
    try
    {
      await using (var create = new NpgsqlCommand($"CREATE SCHEMA \"{schema}\"", connection))
        await create.ExecuteNonQueryAsync();
      await using (var path = new NpgsqlCommand(
        $"SET search_path TO \"{schema}\", public", connection))
        await path.ExecuteNonQueryAsync();

      await RunScriptAsync(connection, "0000_init.sql");

      var detectionIds = new List<long>();
      for (var i = 0; i < Vectors.Length; i++)
      {
        await using var insertDetection = new NpgsqlCommand(
          "INSERT INTO detections (camera_id, track_id, kind, confidence, detected_at, object_id) "
          + "VALUES (@camera, @track, @kind, 0.9, now(), @objectId) RETURNING id",
          connection);
        insertDetection.Parameters.AddWithValue("kind", PersonKind);
        insertDetection.Parameters.AddWithValue("camera", Guid.Parse(CameraId));
        insertDetection.Parameters.AddWithValue("track", (long)(i + 1));
        insertDetection.Parameters.AddWithValue("objectId", $"obj-{i}");
        detectionIds.Add((long)(await insertDetection.ExecuteScalarAsync())!);

        var normalized = Normalized(Vectors[i]);
        await using var insertEmbedding = new NpgsqlCommand(
          "INSERT INTO detection_embeddings (detection_id, kind, dim, embedding, model) "
          + "VALUES (@detection, @kind, @dim, @embedding, @model)",
          connection);
        insertEmbedding.Parameters.AddWithValue("detection", detectionIds[i]);
        insertEmbedding.Parameters.AddWithValue("kind", PersonKind);
        insertEmbedding.Parameters.AddWithValue("dim", normalized.Length);
        insertEmbedding.Parameters.Add(new NpgsqlParameter("embedding", NpgsqlDbType.Bytea)
        {
          Value = LittleEndianBytes(normalized),
        });
        insertEmbedding.Parameters.Add(new NpgsqlParameter("model", NpgsqlDbType.Text)
        {
          Value = (object?)Models[i] ?? DBNull.Value,
        });
        await insertEmbedding.ExecuteNonQueryAsync();
      }

      long countBefore;
      await using (var count = new NpgsqlCommand("SELECT count(*) FROM detection_embeddings", connection))
        countBefore = (long)(await count.ExecuteScalarAsync())!;
      Assert.Equal(Vectors.Length, countBefore);

      await RunScriptAsync(connection, "0001_identity.sql");

      await using (var count = new NpgsqlCommand("SELECT count(*) FROM detection_embeddings", connection))
        Assert.Equal(countBefore, (long)(await count.ExecuteScalarAsync())!);

      await using (var rows = new NpgsqlCommand(
        "SELECT detection_id, embedding, model FROM detection_embeddings ORDER BY detection_id",
        connection))
      await using (var reader = await rows.ExecuteReaderAsync())
      {
        var seen = 0;
        var modelOrdinal = reader.GetOrdinal("model");
        var embeddingOrdinal = reader.GetOrdinal("embedding");
        while (await reader.ReadAsync())
        {
          var expected = Normalized(Vectors[seen]);
          Assert.Equal(Models[seen] ?? string.Empty, reader.GetString(modelOrdinal));
          var vector = reader.GetFieldValue<Vector>(embeddingOrdinal);
          var actual = vector.ToArray();
          Assert.Equal(expected.Length, actual.Length);
          Assert.InRange(Math.Abs(EmbeddingCodec.Cosine(expected, actual) - 1.0), 0, 1e-6);
          seen++;
        }
        Assert.Equal(Vectors.Length, seen);
      }

      await using (var uids = new NpgsqlCommand(
        "SELECT count(*) FROM detections WHERE uid IS NOT NULL", connection))
        Assert.Equal((long)Vectors.Length, (long)(await uids.ExecuteScalarAsync())!);

      await using (var sequence = new NpgsqlCommand(
        "SELECT count(*) FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace "
        + "WHERE n.nspname = @schema AND c.relname = 'detections_object_num_seq'",
        connection))
      {
        sequence.Parameters.AddWithValue("schema", schema);
        Assert.Equal(0L, (long)(await sequence.ExecuteScalarAsync())!);
      }
    }
    finally
    {
      await using var drop = new NpgsqlCommand(
        $"DROP SCHEMA IF EXISTS \"{schema}\" CASCADE", connection);
      await drop.ExecuteNonQueryAsync();
    }
  }

  private static async Task RunScriptAsync(NpgsqlConnection connection, string fileName)
  {
    var path = Path.Combine(AppContext.BaseDirectory, "Grpc", "migrations", fileName);
    var script = File.ReadAllText(path);
    await using var command = new NpgsqlCommand(script, connection);
    await command.ExecuteNonQueryAsync();
  }

  private static float[] Normalized(IReadOnlyList<float> source)
  {
    Assert.True(EmbeddingCodec.TryNormalize(source, out var normalized));
    return normalized;
  }

  private static byte[] LittleEndianBytes(float[] values)
  {
    var bytes = new byte[values.Length * sizeof(float)];
    for (var i = 0; i < values.Length; i++)
      BinaryPrimitives.WriteSingleLittleEndian(
        bytes.AsSpan(i * sizeof(float), sizeof(float)), values[i]);
    return bytes;
  }
}
