using Microsoft.EntityFrameworkCore;

namespace VmsAnalyticsSingleton;

/// <summary>
/// Writes a detection's embedding with the denormalized camera/time columns and registers its
/// space. The embedding and the space row commit in one transaction. It also exposes the
/// in-transaction half so the unified detection save can insert the row and its embedding in one
/// transaction.
/// </summary>
public sealed class DetectionEmbeddingWriter(
  IDbContextFactory<AnalyticsDbContext> dbFactory,
  EmbeddingSpaceRegistry spaces)
{
  public async Task WriteAsync(
    DbDetection detection, float[] normalized, string model, CancellationToken ct)
  {
    await using var db = await dbFactory.CreateDbContextAsync(ct);
    await using var tx = await db.Database.BeginTransactionAsync(ct);
    var markAfterCommit = await AddInTransactionAsync(
      db, detection, normalized, model, ct);
    await db.SaveChangesAsync(ct);
    await tx.CommitAsync(ct);
    ConfirmCommitted(markAfterCommit, detection.Kind, model, normalized.Length);
  }

  /// <summary>
  /// Registers the space and adds the embedding entity to the caller's context and transaction.
  /// The caller saves and commits, then calls <see cref="ConfirmCommitted"/> with the returned
  /// flag.
  /// </summary>
  public async Task<bool> AddInTransactionAsync(
    AnalyticsDbContext db, DbDetection detection, float[] normalized, string model,
    CancellationToken ct)
  {
    var markAfterCommit = await spaces.InsertIfMissingAsync(
      db, detection.Kind, model, normalized.Length, ct);
    db.DetectionEmbeddings.Add(new DbDetectionEmbedding
    {
      DetectionId = detection.Id,
      Kind = detection.Kind,
      CameraId = detection.CameraId,
      DetectedAt = detection.DetectedAt,
      Dim = normalized.Length,
      Embedding = EmbeddingCodec.ToVector(normalized),
      Model = model,
    });
    return markAfterCommit;
  }

  public void ConfirmCommitted(bool markAfterCommit, string kind, string model, int dim)
  {
    if (markAfterCommit)
      spaces.MarkRegistered(kind, model, dim);
  }
}
