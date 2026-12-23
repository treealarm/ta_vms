using Microsoft.EntityFrameworkCore;

namespace VmsAnalyticsSingleton;

/// <summary>
/// PostgreSQL implementation of event grouping. Selection and the session write run in one short
/// transaction serialized per object by an advisory xact lock, so two instances on the same
/// database cannot open two groups for one object.
/// </summary>
public sealed class PostgresObjectSessionStore(
  IDbContextFactory<AnalyticsDbContext> dbFactory,
  ObjectSessionPolicy policy) : IObjectSessionStore
{
  // A 64-bit hash seed for the per-object xact lock; collisions only serialise two unrelated
  // objects and never affect correctness.
  private const long SessionLockSeed = 7743512886;

  public async Task<SessionDecision> SelectEventIdAsync(
    string objectId, DateTime detectedAtUtc, CancellationToken ct = default)
  {
    await using var db = await dbFactory.CreateDbContextAsync(ct);
    await using var tx = await db.Database.BeginTransactionAsync(ct);

    await db.Database.ExecuteSqlRawAsync(
      "SELECT pg_advisory_xact_lock(hashtextextended({0}, {1}))",
      new object[] { objectId, SessionLockSeed }, ct);

    var dbNow = await db.Database
      .SqlQueryRaw<DateTime>("SELECT now() AS \"Value\"")
      .SingleAsync(ct);
    var nowUtc = DetectionDeliveryKey.CanonicalUtc(dbNow);

    var entity = await db.ObjectSessions
      .FirstOrDefaultAsync(s => s.ObjectId == objectId, ct);
    var existing = entity is null
      ? null
      : new ObjectSessionRow(
        entity.EventId,
        DetectionDeliveryKey.CanonicalUtc(entity.StartedAt),
        DetectionDeliveryKey.CanonicalUtc(entity.LastSeen));

    var decision = policy.Decide(existing, detectedAtUtc, nowUtc);
    if (decision.Session is { } session)
    {
      if (entity is null)
      {
        db.ObjectSessions.Add(new DbObjectSession
        {
          ObjectId = objectId,
          EventId = session.EventId,
          StartedAt = session.StartedAt,
          LastSeen = session.LastSeen,
        });
      }
      else
      {
        entity.EventId = session.EventId;
        entity.StartedAt = session.StartedAt;
        entity.LastSeen = session.LastSeen;
      }
      await db.SaveChangesAsync(ct);
    }

    await tx.CommitAsync(ct);
    return decision;
  }
}
