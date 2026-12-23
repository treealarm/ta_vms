using System.Data;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Hosting;
using Npgsql;

namespace VmsAnalyticsSingleton;

/// <summary>
/// Builds one partial HNSW index per embedding space in the background. CREATE INDEX CONCURRENTLY
/// cannot run inside a transaction and must not block writes, so the indexes are not created by
/// the migration; this service discovers spaces from embedding_spaces and repairs interrupted
/// builds.
/// </summary>
public sealed class EmbeddingSearchIndexer : BackgroundService
{
  internal const long AdvisoryLockKey = 7743512883;
  private const int MaxHnswDim = 2000;

  private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(30);

  private readonly NpgsqlDataSource _dataSource;
  private readonly ILogger<EmbeddingSearchIndexer> _logger;
  private readonly SemaphoreSlim _wake = new(0, 1);

  public EmbeddingSearchIndexer(
    NpgsqlDataSource dataSource,
    EmbeddingSpaceRegistry spaces,
    ILogger<EmbeddingSearchIndexer> logger)
  {
    _dataSource = dataSource;
    _logger = logger;
    spaces.SpaceRegistered += Signal;
  }

  protected override async Task ExecuteAsync(CancellationToken stoppingToken)
  {
    while (!stoppingToken.IsCancellationRequested)
    {
      try
      {
        await EnsureIndexesAsync(stoppingToken);
      }
      catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
      {
        break;
      }
      catch (Exception ex)
      {
        _logger.LogError(ex, "Embedding search index pass failed");
      }

      try
      {
        await _wake.WaitAsync(PollInterval, stoppingToken);
      }
      catch (OperationCanceledException)
      {
        break;
      }
    }
  }

  /// <summary>Checks every registered space once; safe to call repeatedly and from tests.</summary>
  public async Task EnsureIndexesAsync(CancellationToken ct = default)
  {
    await using var connection = await _dataSource.OpenConnectionAsync(ct);
    var acquired = (bool)(await new NpgsqlCommand(
      $"SELECT pg_try_advisory_lock({AdvisoryLockKey})", connection)
      .ExecuteScalarAsync(ct))!;
    if (!acquired)
    {
      _logger.LogDebug("Embedding search index build is already running elsewhere; skipping pass");
      return;
    }

    try
    {
      var spaces = await LoadSpacesAsync(connection, ct);
      foreach (var space in spaces)
      {
        ct.ThrowIfCancellationRequested();
        try
        {
          await EnsureSpaceAsync(connection, space, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
          throw;
        }
        catch (Exception ex)
        {
          _logger.LogError(ex,
            "Failed to build HNSW index for embedding space {Kind}/{Model}/{Dim}",
            space.Kind, space.Model, space.Dim);
          if (connection.State != ConnectionState.Open)
            break;
        }
      }
    }
    finally
    {
      if (connection.State == ConnectionState.Open)
      {
        try
        {
          await new NpgsqlCommand(
            $"SELECT pg_advisory_unlock({AdvisoryLockKey})", connection)
            .ExecuteScalarAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
          _logger.LogDebug(ex, "Could not release the embedding search index advisory lock");
        }
      }
    }
  }

  private void Signal()
  {
    try
    {
      if (_wake.CurrentCount == 0)
        _wake.Release();
    }
    catch (SemaphoreFullException)
    {
      // Already signalled; the next pass will see the new space.
    }
  }

  private static async Task<List<EmbeddingSpace>> LoadSpacesAsync(
    NpgsqlConnection connection, CancellationToken ct)
  {
    var spaces = new List<EmbeddingSpace>();
    await using var command = new NpgsqlCommand(
      "SELECT kind, model, dim FROM embedding_spaces ORDER BY kind, model, dim", connection);
    await using var reader = await command.ExecuteReaderAsync(ct);
    while (await reader.ReadAsync(ct))
      spaces.Add(new EmbeddingSpace(reader.GetString(0), reader.GetString(1), reader.GetInt32(2)));
    return spaces;
  }

  private async Task EnsureSpaceAsync(
    NpgsqlConnection connection, EmbeddingSpace space, CancellationToken ct)
  {
    if (space.Dim is < 1 or > MaxHnswDim)
    {
      _logger.LogWarning(
        "Skipping HNSW index for embedding space {Kind}/{Model}/{Dim}: dimension is outside 1..{Max}",
        space.Kind, space.Model, space.Dim, MaxHnswDim);
      return;
    }

    var indexName = IndexName(space.Kind, space.Model, space.Dim);
    var valid = await GetIndexValidityAsync(connection, indexName, ct);
    if (valid == true)
      return;
    if (valid == false)
    {
      _logger.LogInformation(
        "Dropping invalid HNSW index {Index} for embedding space {Kind}/{Model}/{Dim}",
        indexName, space.Kind, space.Model, space.Dim);
      await ExecuteAsync(
        connection, $"DROP INDEX CONCURRENTLY IF EXISTS \"{indexName}\"", ct);
    }

    _logger.LogInformation(
      "Building HNSW index {Index} for embedding space {Kind}/{Model}/{Dim}",
      indexName, space.Kind, space.Model, space.Dim);
    var started = Stopwatch.StartNew();
    var dim = space.Dim.ToString(CultureInfo.InvariantCulture);
    var sql =
      $"CREATE INDEX CONCURRENTLY \"{indexName}\" "
      + $"ON detection_embeddings USING hnsw ((embedding::vector({dim})) vector_cosine_ops) "
      + $"WHERE kind = {SqlText.Literal(space.Kind)} "
      + $"AND model = {SqlText.Literal(space.Model)} AND dim = {dim}";
    await ExecuteAsync(connection, sql, ct);
    _logger.LogInformation(
      "Built HNSW index {Index} for embedding space {Kind}/{Model}/{Dim} in {ElapsedMs} ms",
      indexName, space.Kind, space.Model, space.Dim, started.ElapsedMilliseconds);
  }

  private static async Task<bool?> GetIndexValidityAsync(
    NpgsqlConnection connection, string indexName, CancellationToken ct)
  {
    await using var command = new NpgsqlCommand("""
      SELECT i.indisvalid
      FROM pg_class c
      JOIN pg_namespace n ON n.oid = c.relnamespace
      JOIN pg_index i ON i.indexrelid = c.oid
      WHERE n.nspname = current_schema() AND c.relname = @name
      """, connection);
    command.Parameters.AddWithValue("name", indexName);
    var result = await command.ExecuteScalarAsync(ct);
    return result is null ? null : (bool)result;
  }

  private static async Task ExecuteAsync(
    NpgsqlConnection connection, string sql, CancellationToken ct)
  {
    await using var command = new NpgsqlCommand(sql, connection);
    // CREATE INDEX CONCURRENTLY on a large archive takes minutes; Npgsql's default 30 s client
    // timeout must not cancel it (and leave an invalid index behind).
    command.CommandTimeout = 0;
    await command.ExecuteNonQueryAsync(ct);
  }

  internal static string IndexName(string kind, string model, int dim)
  {
    var key = $"{kind}\u0000{model}\u0000{dim.ToString(CultureInfo.InvariantCulture)}";
    var hash = MD5.HashData(Encoding.UTF8.GetBytes(key));
    return "idx_detection_embeddings_hnsw_" + Convert.ToHexString(hash).ToLowerInvariant();
  }

  private sealed record EmbeddingSpace(string Kind, string Model, int Dim);
}
