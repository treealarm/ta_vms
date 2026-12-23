using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using NpgsqlTypes;

namespace VmsAnalyticsSingleton.Tests;

[Collection("analytics-postgres")]
public sealed class SearchIndexerPostgresTests
{
  private const string PersonKind = "person";
  private const string FaceKind = "face";
  private const string QuotedModel = "reid'v2";
  private const int Dim = 4;
  private const int AboveHnswDim = 2001;

  [PostgresFact]
  public async Task IndexerCreatesValidPartialIndexForQuotedModelAndPicksUpNewSpaces()
  {
    await using var fixture = await AnalyticsPostgres.OpenAsync();
    if (fixture is null) return;
    await using var schema = await SearchTestSchema.CreateAsync(fixture);
    await InsertSpaceAsync(schema.DataSource, PersonKind, QuotedModel, Dim);

    var indexer = Indexer(schema);
    await indexer.EnsureIndexesAsync();

    var firstName = EmbeddingSearchIndexer.IndexName(PersonKind, QuotedModel, Dim);
    var first = await GetIndexAsync(fixture, schema.Name, firstName);
    Assert.NotNull(first);
    Assert.True(first.Value.Valid);
    Assert.Contains("USING hnsw", first.Value.Definition, StringComparison.OrdinalIgnoreCase);
    Assert.Contains("WHERE", first.Value.Definition, StringComparison.OrdinalIgnoreCase);
    Assert.Contains("reid''v2", first.Value.Definition, StringComparison.Ordinal);

    await indexer.EnsureIndexesAsync();
    var repeated = await GetIndexAsync(fixture, schema.Name, firstName);
    Assert.Equal(first.Value.Oid, repeated!.Value.Oid);

    await InsertSpaceAsync(schema.DataSource, FaceKind, QuotedModel, Dim);
    await indexer.EnsureIndexesAsync();

    var secondName = EmbeddingSearchIndexer.IndexName(FaceKind, QuotedModel, Dim);
    var second = await GetIndexAsync(fixture, schema.Name, secondName);
    Assert.NotNull(second);
    Assert.True(second.Value.Valid);
  }

  [PostgresFact]
  public async Task IndexerRecreatesAnInvalidIndex()
  {
    await using var fixture = await AnalyticsPostgres.OpenAsync();
    if (fixture is null) return;
    await using var schema = await SearchTestSchema.CreateAsync(fixture);
    await InsertSpaceAsync(schema.DataSource, PersonKind, QuotedModel, Dim);

    var indexer = Indexer(schema);
    await indexer.EnsureIndexesAsync();
    var name = EmbeddingSearchIndexer.IndexName(PersonKind, QuotedModel, Dim);
    var original = await GetIndexAsync(fixture, schema.Name, name);
    Assert.NotNull(original);

    await using (var connection = await schema.DataSource.OpenConnectionAsync())
    await using (var invalidate = new NpgsqlCommand("""
      UPDATE pg_index SET indisvalid = false
      WHERE indexrelid = (
        SELECT c.oid
        FROM pg_class c
        JOIN pg_namespace n ON n.oid = c.relnamespace
        WHERE n.nspname = current_schema() AND c.relname = @name
      )
      """, connection))
    {
      invalidate.Parameters.AddWithValue("name", name);
      await invalidate.ExecuteNonQueryAsync();
    }

    await indexer.EnsureIndexesAsync();
    var repaired = await GetIndexAsync(fixture, schema.Name, name);
    Assert.NotNull(repaired);
    Assert.True(repaired.Value.Valid);
    Assert.NotEqual(original.Value.Oid, repaired.Value.Oid);
  }

  [PostgresFact]
  public async Task BusyAdvisoryLockSkipsThePassWithoutBlocking()
  {
    await using var fixture = await AnalyticsPostgres.OpenAsync();
    if (fixture is null) return;
    await using var schema = await SearchTestSchema.CreateAsync(fixture);
    await InsertSpaceAsync(schema.DataSource, PersonKind, QuotedModel, Dim);

    await using var holder = await schema.DataSource.OpenConnectionAsync();
    await using (var lockCommand = new NpgsqlCommand(
      $"SELECT pg_advisory_lock({EmbeddingSearchIndexer.AdvisoryLockKey})", holder))
    {
      await lockCommand.ExecuteNonQueryAsync();
    }

    var indexer = Indexer(schema);
    using (var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10)))
      await indexer.EnsureIndexesAsync(cts.Token).WaitAsync(TimeSpan.FromSeconds(10));

    var name = EmbeddingSearchIndexer.IndexName(PersonKind, QuotedModel, Dim);
    Assert.Null(await GetIndexAsync(fixture, schema.Name, name));

    await using (var unlock = new NpgsqlCommand(
      $"SELECT pg_advisory_unlock({EmbeddingSearchIndexer.AdvisoryLockKey})", holder))
    {
      await unlock.ExecuteNonQueryAsync();
    }

    await indexer.EnsureIndexesAsync();
    Assert.NotNull(await GetIndexAsync(fixture, schema.Name, name));
  }

  [PostgresFact]
  public async Task SpaceAboveHnswDimensionLimitIsSkipped()
  {
    await using var fixture = await AnalyticsPostgres.OpenAsync();
    if (fixture is null) return;
    await using var schema = await SearchTestSchema.CreateAsync(fixture);
    await InsertSpaceAsync(schema.DataSource, PersonKind, QuotedModel, AboveHnswDim);

    await Indexer(schema).EnsureIndexesAsync();

    var name = EmbeddingSearchIndexer.IndexName(PersonKind, QuotedModel, AboveHnswDim);
    Assert.Null(await GetIndexAsync(fixture, schema.Name, name));
  }

  private static EmbeddingSearchIndexer Indexer(SearchTestSchema schema) =>
    new(schema.DataSource, new EmbeddingSpaceRegistry(),
      NullLogger<EmbeddingSearchIndexer>.Instance);

  private static async Task InsertSpaceAsync(
    NpgsqlDataSource dataSource, string kind, string model, int dim)
  {
    await using var connection = await dataSource.OpenConnectionAsync();
    await using var command = new NpgsqlCommand(
      "INSERT INTO embedding_spaces (kind, model, dim) VALUES (@kind, @model, @dim)", connection);
    command.Parameters.AddWithValue("kind", kind);
    command.Parameters.AddWithValue("model", model);
    command.Parameters.Add(new NpgsqlParameter("dim", NpgsqlDbType.Integer) { Value = dim });
    await command.ExecuteNonQueryAsync();
  }

  private static async Task<IndexInfo?> GetIndexAsync(
    AnalyticsPostgres.Fixture fixture, string schemaName, string indexName)
  {
    await using var connection = await fixture.DataSource.OpenConnectionAsync();
    await using var command = new NpgsqlCommand("""
      SELECT i.indisvalid, c.oid::bigint, pg_get_indexdef(c.oid)
      FROM pg_class c
      JOIN pg_namespace n ON n.oid = c.relnamespace
      JOIN pg_index i ON i.indexrelid = c.oid
      WHERE n.nspname = @schema AND c.relname = @name
      """, connection);
    command.Parameters.AddWithValue("schema", schemaName);
    command.Parameters.AddWithValue("name", indexName);
    await using var reader = await command.ExecuteReaderAsync();
    if (!await reader.ReadAsync())
      return null;
    return new IndexInfo(reader.GetBoolean(0), reader.GetInt64(1), reader.GetString(2));
  }

  private readonly record struct IndexInfo(bool Valid, long Oid, string Definition);
}
