using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace VmsAnalytics.Tests;

[Collection("analytics-postgres")]
public sealed class SearchPlanPostgresTests
{
  private const string CameraA = "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa";
  private const string PersonKind = "person";
  private const string Model = "reid";
  private const int Dim = 4;
  private const int OldRows = 2995;
  private const int NarrowRows = 5;
  private const int PlanOldRows = 195;
  private const int PlanLimit = 10;
  private const int PlanPool = 40;
  private const int EfSearch = 40;
  private const int Pool = NarrowRows;
  private const int MaxScanTuples = 20_000;
  private static readonly DateTime At = new(2026, 12, 23, 12, 0, 0, DateTimeKind.Utc);
  private static readonly string[] ForcedScanOptions =
    ["-c", "enable_seqscan=off", "-c", "enable_bitmapscan=off"];

  [PostgresFact]
  public async Task GenericPlanWithNpgsqlParametersUsesHnswIndex()
  {
    await using var fixture = await AnalyticsPostgres.OpenAsync();
    if (fixture is null) return;
    await using var schema = await SearchTestSchema.CreateAsync(
      fixture, string.Join(' ', ForcedScanOptions));
    await DropSecondaryIndexesAsync(schema);
    await SeedAsync(schema, PlanOldRows, NarrowRows);
    await BuildHnswAsync(schema);

    var query = new EmbeddingSearchQuery(
      PersonKind, Model, [new float[] { 1f, 0f, 0f, 0f }],
      At.AddDays(-1), At.AddMinutes(1), [CameraA], Limit: PlanLimit);
    await using var connection = await schema.DataSource.OpenConnectionAsync();
    await using var tx = await connection.BeginTransactionAsync();
    await ExecuteAsync(connection, tx, "SET LOCAL plan_cache_mode = force_generic_plan");
    await ExecuteAsync(connection, tx, "SET LOCAL hnsw.iterative_scan = relaxed_order");
    await using var command = PostgresEmbeddingSearchStore.BuildCandidatesCommand(
      connection, tx, query, pool: PlanPool);
    command.CommandText = "EXPLAIN (COSTS OFF) " + command.CommandText;

    var plan = new List<string>();
    await using (var reader = await command.ExecuteReaderAsync())
      while (await reader.ReadAsync())
        plan.Add(reader.GetString(0));

    var text = string.Join('\n', plan);
    var indexName = EmbeddingSearchIndexer.IndexName(PersonKind, Model, Dim);
    Assert.Contains(indexName, text, StringComparison.Ordinal);
    Assert.DoesNotContain("Seq Scan", text, StringComparison.Ordinal);
  }

  [PostgresFact]
  public async Task IterativeScanFillsFilteredLimitWhileOffUnderfills()
  {
    await using var fixture = await AnalyticsPostgres.OpenAsync();
    if (fixture is null) return;
    await using var schema = await SearchTestSchema.CreateAsync(
      fixture, string.Join(' ', ForcedScanOptions));
    await DropSecondaryIndexesAsync(schema);
    await SeedAsync(schema, OldRows, NarrowRows);
    await BuildHnswAsync(schema);

    var options = new SearchBudgetOptions(EfSearch, MaxScanTuples, 30_000, Overfetch: 1);
    var store = new PostgresEmbeddingSearchStore(schema.Factory, options);
    var query = new EmbeddingSearchQuery(
      PersonKind, Model, [new float[] { 1f, 0f, 0f, 0f }],
      At.AddMinutes(-10), At.AddMinutes(1), [], Limit: Pool);

    var result = await store.SearchAsync(query, default);
    Assert.Equal(Pool, result.Candidates.Count);

    await using var connection = await schema.DataSource.OpenConnectionAsync();
    await using var tx = await connection.BeginTransactionAsync();
    await ExecuteAsync(connection, tx, "SET LOCAL hnsw.iterative_scan = off");
    await ExecuteAsync(connection, tx, $"SET LOCAL hnsw.ef_search = {EfSearch}");
    await ExecuteAsync(connection, tx, $"SET LOCAL hnsw.max_scan_tuples = {MaxScanTuples}");
    await using var command = PostgresEmbeddingSearchStore.BuildCandidatesCommand(
      connection, tx, query, Pool);
    var offCount = 0;
    await using (var reader = await command.ExecuteReaderAsync())
      while (await reader.ReadAsync())
        offCount++;
    Assert.True(offCount < Pool, $"expected underfill with iterative_scan=off, got {offCount}");
  }

  [PostgresFact]
  public async Task BudgetSettingsAndRemainingTimeoutApplyInTransaction()
  {
    await using var fixture = await AnalyticsPostgres.OpenAsync();
    if (fixture is null) return;
    var options = new SearchBudgetOptions(EfSearch: 111, MaxScanTuples: 12_345, TimeoutMs: 5000, Overfetch: 3);
    var store = new PostgresEmbeddingSearchStore(fixture.Factory, options);
    await using var db = await fixture.Factory.CreateDbContextAsync();
    await using var tx = await db.Database.BeginTransactionAsync();

    await store.ApplySettingsAsync(db, new SearchBudget(5000, () => 1000), default);

    Assert.Equal("111", await CurrentSettingAsync(db, "hnsw.ef_search"));
    Assert.Equal("relaxed_order", await CurrentSettingAsync(db, "hnsw.iterative_scan"));
    Assert.Equal("12345", await CurrentSettingAsync(db, "hnsw.max_scan_tuples"));
    Assert.Equal("4000", await PgSettingAsync(db, "statement_timeout"));

    await PostgresEmbeddingSearchStore.SetStatementTimeoutAsync(
      db, new SearchBudget(5000, () => 2000), default);
    Assert.Equal("3000", await PgSettingAsync(db, "statement_timeout"));
  }

  private static Task<string> CurrentSettingAsync(AnalyticsDbContext db, string name) =>
    db.Database.SqlQueryRaw<string>(
      "SELECT current_setting({0}) AS \"Value\"", name).SingleAsync();

  private static Task<string> PgSettingAsync(AnalyticsDbContext db, string name) =>
    db.Database.SqlQueryRaw<string>(
      "SELECT setting AS \"Value\" FROM pg_settings WHERE name = {0}", name).SingleAsync();

  private static async Task ExecuteAsync(
    NpgsqlConnection connection, NpgsqlTransaction transaction, string sql)
  {
    await using var command = new NpgsqlCommand(sql, connection, transaction);
    await command.ExecuteNonQueryAsync();
  }

  private static async Task DropSecondaryIndexesAsync(SearchTestSchema schema)
  {
    await using var connection = await schema.DataSource.OpenConnectionAsync();
    await using var command = new NpgsqlCommand(
      "DROP INDEX idx_detection_embeddings_space; "
      + "DROP INDEX idx_detection_embeddings_kind_time; "
      + "DROP INDEX idx_detection_embeddings_kind_camera_time;", connection);
    await command.ExecuteNonQueryAsync();
  }

  private static async Task SeedAsync(
    SearchTestSchema schema, int oldRows, int narrowRows)
  {
    var total = oldRows + narrowRows;
    await using var connection = await schema.DataSource.OpenConnectionAsync();
    await using (var spaces = new NpgsqlCommand(
      "INSERT INTO embedding_spaces (kind, model, dim) VALUES (@kind, @model, @dim)", connection))
    {
      spaces.Parameters.AddWithValue("kind", PersonKind);
      spaces.Parameters.AddWithValue("model", Model);
      spaces.Parameters.AddWithValue("dim", Dim);
      await spaces.ExecuteNonQueryAsync();
    }

    await using (var detections = new NpgsqlCommand("""
      INSERT INTO detections (camera_id, track_id, kind, confidence, detected_at, server_id)
      SELECT @camera, i, @kind, 0.9,
             CASE WHEN i % (@total / (@narrow + 1)) = 0 THEN @at - interval '1 minute'
                  ELSE @at - interval '10 days' - (i * interval '1 second') END,
             'vms'
      FROM generate_series(1, @total) i
      """, connection))
    {
      detections.Parameters.AddWithValue("camera", Guid.Parse(CameraA));
      detections.Parameters.AddWithValue("kind", PersonKind);
      detections.Parameters.AddWithValue("at", At);
      detections.Parameters.AddWithValue("narrow", narrowRows);
      detections.Parameters.AddWithValue("total", total);
      await detections.ExecuteNonQueryAsync();
    }

    await using (var embeddings = new NpgsqlCommand("""
      INSERT INTO detection_embeddings
        (detection_id, kind, model, dim, embedding, camera_id, detected_at)
      SELECT d.id, @kind, @model, @dim,
             l2_normalize(ARRAY[
               sin(d.track_id * 12.9898)::real + cos(d.track_id * 3.17)::real,
               sin(d.track_id * 78.233)::real + cos(d.track_id * 7.31)::real,
               sin(d.track_id * 37.719)::real + cos(d.track_id * 11.03)::real,
               sin(d.track_id * 93.989)::real + cos(d.track_id * 19.77)::real
             ]::real[]::vector),
             d.camera_id, d.detected_at
      FROM detections d
      """, connection))
    {
      embeddings.Parameters.AddWithValue("kind", PersonKind);
      embeddings.Parameters.AddWithValue("model", Model);
      embeddings.Parameters.AddWithValue("dim", Dim);
      await embeddings.ExecuteNonQueryAsync();
    }

    await using var analyze = new NpgsqlCommand("ANALYZE detection_embeddings", connection);
    await analyze.ExecuteNonQueryAsync();
  }

  private static async Task BuildHnswAsync(SearchTestSchema schema)
  {
    var indexer = new EmbeddingSearchIndexer(
      schema.DataSource, new EmbeddingSpaceRegistry(),
      NullLogger<EmbeddingSearchIndexer>.Instance);
    await indexer.EnsureIndexesAsync();
  }
}
