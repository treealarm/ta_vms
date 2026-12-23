using Microsoft.EntityFrameworkCore;

namespace VmsAnalyticsSingleton;

/// <summary>
/// PostgreSQL implementation of identity storage. All SQL that EF cannot express (pgvector's
/// distance operator, recursive component traversal, the advisory-locked merge) is kept here, in
/// isolated store methods.
/// </summary>
public sealed class PostgresObjectIdentityStore(IDbContextFactory<AnalyticsDbContext> dbFactory)
  : IObjectIdentityStore
{
  // Serialises merges in one database so the component answer a merge returns is consistent.
  private const long MergeLockKey = 7743512882;

  private const string CanonicalSql = """
    WITH RECURSIVE component(id) AS (
      SELECT {0}::text COLLATE "C"
      UNION
      SELECT CASE WHEN c.id = m.left_id THEN m.right_id ELSE m.left_id END
      FROM object_merges m
      JOIN component c ON m.left_id = c.id OR m.right_id = c.id
    )
    SELECT min(id COLLATE "C") AS "Value" FROM component
    """;

  private const string MatchSql = """
    SELECT d.object_id AS "ObjectId", 1 - (e.embedding <=> {0}) AS "Score"
    FROM detection_embeddings e
    JOIN detections d ON d.id = e.detection_id
    WHERE e.kind = {1} AND e.model = {2} AND e.dim = {3}
      AND d.detected_at BETWEEN {4} AND {5}
      AND d.object_id IS NOT NULL
      AND 1 - (e.embedding <=> {0}) >= {6}
    ORDER BY e.embedding <=> {0}, d.id
    LIMIT 1
    """;

  private const string MatchExcludingComponentSql = """
    WITH RECURSIVE component(id) AS (
      SELECT {7}::text COLLATE "C"
      UNION
      SELECT CASE WHEN c.id = m.left_id THEN m.right_id ELSE m.left_id END
      FROM object_merges m
      JOIN component c ON m.left_id = c.id OR m.right_id = c.id
    )
    SELECT d.object_id AS "ObjectId", 1 - (e.embedding <=> {0}) AS "Score"
    FROM detection_embeddings e
    JOIN detections d ON d.id = e.detection_id
    WHERE e.kind = {1} AND e.model = {2} AND e.dim = {3}
      AND d.detected_at BETWEEN {4} AND {5}
      AND d.object_id IS NOT NULL
      AND d.object_id COLLATE "C" NOT IN (SELECT id FROM component)
      AND 1 - (e.embedding <=> {0}) >= {6}
    ORDER BY e.embedding <=> {0}, d.id
    LIMIT 1
    """;

  private const string ListEventIdsSql = """
    WITH RECURSIVE component(id) AS (
      SELECT {0}::text COLLATE "C"
      UNION
      SELECT CASE WHEN c.id = m.left_id THEN m.right_id ELSE m.left_id END
      FROM object_merges m
      JOIN component c ON m.left_id = c.id OR m.right_id = c.id
    )
    SELECT DISTINCT d.event_id AS "Value"
    FROM detections d
    WHERE d.object_id COLLATE "C" IN (SELECT id FROM component)
      AND d.event_id IS NOT NULL
    ORDER BY "Value"
    """;

  private sealed class CandidateRow
  {
    public string ObjectId { get; set; } = string.Empty;
    public double Score { get; set; }
  }

  public async Task<string> ResolveCanonicalAsync(string objectId, CancellationToken ct = default)
  {
    await using var db = await dbFactory.CreateDbContextAsync(ct);
    return await ResolveCanonicalAsync(db, objectId, ct);
  }

  public async Task<IdentityMatch?> FindMatchAsync(IdentityQuery query, CancellationToken ct = default)
  {
    await using var db = await dbFactory.CreateDbContextAsync(ct);
    await using var tx = await db.Database.BeginTransactionAsync(ct);
    var candidate = await FindCandidateAsync(db, query, excludeObjectId: null, ct);
    if (candidate is null)
    {
      await tx.CommitAsync(ct);
      return null;
    }

    var canonical = await ResolveCanonicalAsync(db, candidate.ObjectId, ct);
    await tx.CommitAsync(ct);
    return new IdentityMatch(candidate.ObjectId, canonical);
  }

  public async Task<IdentitySearchResult> FindAndMergeAsync(
    string ownObjectId, IdentityQuery query, CancellationToken ct = default)
  {
    await using var db = await dbFactory.CreateDbContextAsync(ct);
    await using var tx = await db.Database.BeginTransactionAsync(ct);

    var candidate = await FindCandidateAsync(db, query, ownObjectId, ct);
    if (candidate is null)
    {
      var canonical = await ResolveCanonicalAsync(db, ownObjectId, ct);
      await tx.CommitAsync(ct);
      return new IdentitySearchResult(canonical, Matched: false);
    }

    await AcquireMergeLockAsync(db, ct);
    var ownCanonical = await ResolveCanonicalAsync(db, ownObjectId, ct);
    var candidateCanonical = await ResolveCanonicalAsync(db, candidate.ObjectId, ct);
    if (string.Equals(ownCanonical, candidateCanonical, StringComparison.Ordinal))
    {
      await tx.CommitAsync(ct);
      return new IdentitySearchResult(ownCanonical, Matched: true);
    }

    // The original endpoints are stored as they came from their detection rows; canonical ids are
    // only computed for the answer, never written in place of the edge's endpoints.
    await InsertEdgeAsync(db, ownObjectId, candidate.ObjectId, ct);
    var merged = await ResolveCanonicalAsync(db, ownObjectId, ct);
    await tx.CommitAsync(ct);
    return new IdentitySearchResult(merged, Matched: true);
  }

  public async Task<string> MergeAsync(
    string leftObjectId, string rightObjectId, CancellationToken ct = default)
  {
    if (string.Equals(leftObjectId, rightObjectId, StringComparison.Ordinal))
      return await ResolveCanonicalAsync(leftObjectId, ct);

    await using var db = await dbFactory.CreateDbContextAsync(ct);
    await using var tx = await db.Database.BeginTransactionAsync(ct);
    await AcquireMergeLockAsync(db, ct);

    var leftCanonical = await ResolveCanonicalAsync(db, leftObjectId, ct);
    var rightCanonical = await ResolveCanonicalAsync(db, rightObjectId, ct);
    if (string.Equals(leftCanonical, rightCanonical, StringComparison.Ordinal))
    {
      await tx.CommitAsync(ct);
      return leftCanonical;
    }

    await InsertEdgeAsync(db, leftObjectId, rightObjectId, ct);
    var merged = await ResolveCanonicalAsync(db, leftObjectId, ct);
    await tx.CommitAsync(ct);
    return merged;
  }

  public async Task UnmergeAsync(
    string leftObjectId, string rightObjectId, CancellationToken ct = default)
  {
    if (string.Equals(leftObjectId, rightObjectId, StringComparison.Ordinal))
      return;
    var (left, right) = Ordered(leftObjectId, rightObjectId);

    await using var db = await dbFactory.CreateDbContextAsync(ct);
    await using var tx = await db.Database.BeginTransactionAsync(ct);
    await AcquireMergeLockAsync(db, ct);
    await db.Database.ExecuteSqlRawAsync(
      "DELETE FROM object_merges WHERE left_id = {0} AND right_id = {1}",
      new object[] { left, right }, ct);
    await tx.CommitAsync(ct);
  }

  public async Task<IReadOnlyList<string>> ListEventIdsAsync(
    string objectId, CancellationToken ct = default)
  {
    await using var db = await dbFactory.CreateDbContextAsync(ct);
    return await db.Database
      .SqlQueryRaw<string>(ListEventIdsSql, new object[] { objectId })
      .ToListAsync(ct);
  }

  private static async Task<string> ResolveCanonicalAsync(
    AnalyticsDbContext db, string objectId, CancellationToken ct)
  {
    var canonical = await db.Database
      .SqlQueryRaw<string>(CanonicalSql, objectId)
      .SingleAsync(ct);
    return canonical;
  }

  private static async Task<CandidateRow?> FindCandidateAsync(
    AnalyticsDbContext db, IdentityQuery query, string? excludeObjectId, CancellationToken ct)
  {
    var sql = excludeObjectId is null ? MatchSql : MatchExcludingComponentSql;
    var parameters = excludeObjectId is null
      ? new object[]
      {
        query.Embedding, query.Kind, query.Model, query.Dim,
        query.FromUtc, query.ToUtc, query.MinScore,
      }
      : new object[]
      {
        query.Embedding, query.Kind, query.Model, query.Dim,
        query.FromUtc, query.ToUtc, query.MinScore, excludeObjectId,
      };
    var rows = await db.Database
      .SqlQueryRaw<CandidateRow>(sql, parameters)
      .ToListAsync(ct);
    return rows.Count == 0 ? null : rows[0];
  }

  private static async Task AcquireMergeLockAsync(AnalyticsDbContext db, CancellationToken ct)
  {
    await db.Database.ExecuteSqlRawAsync($"SELECT pg_advisory_xact_lock({MergeLockKey})", ct);
  }

  private static async Task InsertEdgeAsync(
    AnalyticsDbContext db, string leftObjectId, string rightObjectId, CancellationToken ct)
  {
    var (left, right) = Ordered(leftObjectId, rightObjectId);
    await db.Database.ExecuteSqlRawAsync(
      "INSERT INTO object_merges (left_id, right_id) VALUES ({0}, {1}) "
      + "ON CONFLICT (left_id, right_id) DO NOTHING",
      new object[] { left, right }, ct);
  }

  private static (string Left, string Right) Ordered(string left, string right) =>
    string.CompareOrdinal(left, right) <= 0 ? (left, right) : (right, left);
}
