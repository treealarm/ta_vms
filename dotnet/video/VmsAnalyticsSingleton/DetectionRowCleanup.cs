using Microsoft.EntityFrameworkCore;

namespace VmsAnalyticsSingleton;

// Deletes detection rows together with their embeddings. PostgreSQL has an ON DELETE CASCADE on
// detection_embeddings, but deleting them explicitly keeps the in-memory provider the tests use
// behaviourally identical; a concurrent janitor/purge that already removed one of the rows is a
// success, and the rest is left for the next attempt.
internal static class DetectionRowCleanup
{
  public static async Task DeleteAsync(
    AnalyticsDbContext db,
    IReadOnlyCollection<long> ids,
    ILogger logger,
    string caller,
    CancellationToken ct)
  {
    if (ids.Count == 0)
      return;

    var idList = ids.ToList();
    if (db.Database.IsRelational())
    {
      await using var tx = await db.Database.BeginTransactionAsync(ct);
      await db.DetectionEmbeddings
        .Where(e => idList.Contains(e.DetectionId))
        .ExecuteDeleteAsync(ct);
      await db.DetectionDeliveries
        .Where(d => d.DetectionId != null && idList.Contains(d.DetectionId.Value))
        .ExecuteDeleteAsync(ct);
      await db.Detections
        .Where(d => idList.Contains(d.Id))
        .ExecuteDeleteAsync(ct);
      await tx.CommitAsync(ct);
      db.ChangeTracker.Clear();
      return;
    }

    try
    {
      var embeddings = await db.DetectionEmbeddings
        .Where(e => idList.Contains(e.DetectionId))
        .ToListAsync(ct);
      db.DetectionEmbeddings.RemoveRange(embeddings);

      var deliveries = await db.DetectionDeliveries
        .Where(d => d.DetectionId != null && idList.Contains(d.DetectionId.Value))
        .ToListAsync(ct);
      db.DetectionDeliveries.RemoveRange(deliveries);

      var rows = await db.Detections
        .Where(d => idList.Contains(d.Id))
        .ToListAsync(ct);
      db.Detections.RemoveRange(rows);
      await db.SaveChangesAsync(ct);
    }
    catch (DbUpdateConcurrencyException ex)
    {
      logger.LogWarning(
        ex, "{Caller}: detection rows changed concurrently during deletion; retrying later", caller);
      db.ChangeTracker.Clear();
    }
  }
}
