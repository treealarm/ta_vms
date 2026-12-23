using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;
using Pgvector;

namespace VmsAnalyticsSingleton;

public sealed record EmbeddingSearchQuery(
  string Kind,
  string Model,
  IReadOnlyList<float[]> ProbeVectors,
  DateTime FromUtc,
  DateTime ToUtc,
  IReadOnlyList<string> CameraIds,
  int Limit);

public sealed record ScoredEmbeddingCandidate(DbDetection Detection, float Score);

public sealed record EmbeddingSearchResult(
  IReadOnlyList<ScoredEmbeddingCandidate> Candidates,
  int OtherModelCandidates);

/// <summary>
/// PostgreSQL implementation of archive similarity search. pgvector's distance operators, the
/// per-space HNSW path, the search budget (GUCs plus statement_timeout in one transaction) are kept
/// here, isolated from the gRPC service.
/// </summary>
public sealed class PostgresEmbeddingSearchStore(
  IDbContextFactory<AnalyticsDbContext> dbFactory,
  SearchBudgetOptions options)
{
  private const int MaxHnswDim = 2000;
  private const int MaxPool = 2000;

  public async Task<EmbeddingSearchResult> SearchAsync(
    EmbeddingSearchQuery query, CancellationToken ct)
  {
    var fromUtc = AsUtc(query.FromUtc);
    var toUtc = AsUtc(query.ToUtc);
    query = query with { FromUtc = fromUtc, ToUtc = toUtc };

    var hasCameraFilter = query.CameraIds.Count > 0;
    var validCameraIds = query.CameraIds
      .Where(id => Guid.TryParse(id, out _))
      .Distinct(StringComparer.Ordinal)
      .ToList();
    // A camera filter that names no parseable uuid cannot match any row; it must not turn into
    // "every camera" because the SQL predicate is omitted for an empty list.
    if (hasCameraFilter && validCameraIds.Count == 0)
      return new EmbeddingSearchResult([], 0);

    var pool = Math.Clamp(query.Limit * options.Overfetch, query.Limit, MaxPool);
    var budget = new SearchBudget(options.TimeoutMs);
    await using var db = await dbFactory.CreateDbContextAsync(ct);
    // The server-side statement_timeout carries the budget, which may be up to 60 s; the Npgsql
    // client timeout must not cancel the command earlier than that.
    db.Database.SetCommandTimeout(TimeSpan.FromMilliseconds(options.TimeoutMs + 5_000));
    await using var tx = await db.Database.BeginTransactionAsync(ct);
    try
    {
      await ApplySettingsAsync(db, budget, ct);

      var candidates = await QueryCandidatesAsync(db, query, pool, validCameraIds, budget, ct);
      var detections = new Dictionary<long, DbDetection>();
      if (candidates.Count > 0)
      {
        var ids = candidates.Select(c => c.DetectionId).ToArray();
        await SetStatementTimeoutAsync(db, budget, ct);
        var rows = await db.Detections.Where(d => ids.Contains(d.Id)).ToListAsync(ct);
        foreach (var row in rows)
          detections[row.Id] = row;
      }

      await SetStatementTimeoutAsync(db, budget, ct);
      var otherModelQuery = db.DetectionEmbeddings.Where(e =>
        e.Kind == query.Kind
        && e.Model != query.Model
        && e.DetectedAt >= fromUtc
        && e.DetectedAt <= toUtc);
      if (validCameraIds.Count > 0)
        otherModelQuery = otherModelQuery.Where(e => validCameraIds.Contains(e.CameraId));
      var otherModel = await otherModelQuery.CountAsync(ct);

      await tx.CommitAsync(ct);

      var hits = new List<ScoredEmbeddingCandidate>(candidates.Count);
      foreach (var (detectionId, score) in candidates)
      {
        if (detections.TryGetValue(detectionId, out var row))
          hits.Add(new ScoredEmbeddingCandidate(row, score));
      }
      return new EmbeddingSearchResult(hits, otherModel);
    }
    catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.QueryCanceled)
    {
      throw TranslateQueryCanceled(ex, ct);
    }
  }

  /// <summary>
  /// PostgreSQL reports SQLSTATE 57014 both for statement_timeout and for a caller cancellation
  /// ("canceling statement due to user request"). Only a 57014 without the caller's token being
  /// cancelled is a budget failure; a requested cancellation stays cancellation.
  /// </summary>
  internal static Exception TranslateQueryCanceled(PostgresException ex, CancellationToken ct) =>
    ct.IsCancellationRequested
      ? new OperationCanceledException(ct)
      : new SearchBudgetExceededException(ex);

  internal async Task ApplySettingsAsync(
    AnalyticsDbContext db, SearchBudget budget, CancellationToken ct)
  {
    var timeout = budget.NextStatementTimeoutMs();
    await db.Database.ExecuteSqlRawAsync(
      "SELECT set_config('hnsw.ef_search', {0}, true), "
      + "set_config('hnsw.iterative_scan', {1}, true), "
      + "set_config('hnsw.max_scan_tuples', {2}, true), "
      + "set_config('statement_timeout', {3}, true)",
      new object[]
      {
        options.EfSearch.ToString(CultureInfo.InvariantCulture),
        SearchBudgetOptions.IterativeScan,
        options.MaxScanTuples.ToString(CultureInfo.InvariantCulture),
        $"{timeout}ms",
      },
      ct);
  }

  internal static async Task SetStatementTimeoutAsync(
    AnalyticsDbContext db, SearchBudget budget, CancellationToken ct)
  {
    var remaining = budget.NextStatementTimeoutMs();
    await db.Database.ExecuteSqlRawAsync(
      "SELECT set_config('statement_timeout', {0}, true)",
      new object[] { $"{remaining}ms" }, ct);
  }

  private static async Task<List<(long DetectionId, float Score)>> QueryCandidatesAsync(
    AnalyticsDbContext db,
    EmbeddingSearchQuery query,
    int pool,
    IReadOnlyList<string> validCameraIds,
    SearchBudget budget,
    CancellationToken ct)
  {
    if (UsableProbes(query.ProbeVectors).Count == 0)
      return [];

    await SetStatementTimeoutAsync(db, budget, ct);
    var connection = (NpgsqlConnection)db.Database.GetDbConnection();
    var transaction = (NpgsqlTransaction?)db.Database.CurrentTransaction?.GetDbTransaction();
    await using var command = BuildCandidatesCommand(
      connection, transaction, query, pool, validCameraIds);
    var rows = new List<(long DetectionId, float Score)>();
    await using var reader = await command.ExecuteReaderAsync(ct);
    while (await reader.ReadAsync(ct))
      rows.Add((reader.GetInt64(0), (float)reader.GetDouble(1)));
    return rows;
  }

  internal static NpgsqlCommand BuildCandidatesCommand(
    NpgsqlConnection connection,
    NpgsqlTransaction? transaction,
    EmbeddingSearchQuery query,
    int pool)
  {
    var validCameraIds = query.CameraIds
      .Where(id => Guid.TryParse(id, out _))
      .Distinct(StringComparer.Ordinal)
      .ToList();
    return BuildCandidatesCommand(connection, transaction, query, pool, validCameraIds);
  }

  private static NpgsqlCommand BuildCandidatesCommand(
    NpgsqlConnection connection,
    NpgsqlTransaction? transaction,
    EmbeddingSearchQuery query,
    int pool,
    IReadOnlyList<string> validCameraIds)
  {
    var probes = UsableProbes(query.ProbeVectors);
    if (probes.Count == 0)
      throw new InvalidOperationException("query has no usable probe vectors");

    var cameraClause = validCameraIds.Count > 0
      ? "\n       AND e.camera_id = ANY(@cameras)"
      : string.Empty;
    var kindLiteral = SqlText.Literal(query.Kind);
    var modelLiteral = SqlText.Literal(query.Model);
    var probeExpressions = probes.Select((probe, index) =>
    {
      var dim = probe.Length.ToString(CultureInfo.InvariantCulture);
      var vector = $"CAST(e.embedding AS vector({dim}))";
      var parameter = $"@probe{index.ToString(CultureInfo.InvariantCulture)}";
      return $"""
        (SELECT e.detection_id,
                1 - ({vector} <=> CAST({parameter} AS vector({dim}))) AS score
         FROM detection_embeddings e
         WHERE e.kind = {kindLiteral} AND e.model = {modelLiteral} AND e.dim = {dim}
           AND e.detected_at >= @from AND e.detected_at <= @to{cameraClause}
         ORDER BY {vector} <=> CAST({parameter} AS vector({dim}))
         LIMIT @pool)
        """;
    });
    var sql = $"""
      WITH candidates AS (
        {string.Join("\n  UNION ALL\n  ", probeExpressions)}
      )
      SELECT e.detection_id, max(e.score) AS score
      FROM candidates e
      GROUP BY e.detection_id
      """;

    var command = new NpgsqlCommand(sql, connection, transaction)
    {
      CommandTimeout = 0,
    };
    command.Parameters.AddWithValue("from", query.FromUtc);
    command.Parameters.AddWithValue("to", query.ToUtc);
    command.Parameters.AddWithValue("pool", pool);
    for (var i = 0; i < probes.Count; i++)
      command.Parameters.Add(new NpgsqlParameter($"probe{i}", new Vector(probes[i])));
    if (validCameraIds.Count > 0)
    {
      var cameraGuids = validCameraIds.Select(Guid.Parse).ToArray();
      command.Parameters.AddWithValue("cameras", cameraGuids);
    }
    return command;
  }

  /// <summary>
  /// HNSW indexes cover dimensions 1..2000. Vectors of another length cannot match the partial
  /// index expression and are left out of the SQL branches, the same way the old in-memory scoring
  /// ignored dimension-mismatched rows.
  /// </summary>
  private static List<float[]> UsableProbes(IReadOnlyList<float[]> probes) =>
    probes.Where(v => v.Length is >= 1 and <= MaxHnswDim).ToList();

  private static DateTime AsUtc(DateTime value) => value.Kind switch
  {
    DateTimeKind.Utc => value,
    DateTimeKind.Local => value.ToUniversalTime(),
    _ => DateTime.SpecifyKind(value, DateTimeKind.Utc),
  };
}
