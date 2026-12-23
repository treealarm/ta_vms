using Microsoft.EntityFrameworkCore;

namespace VmsAnalyticsSingleton;

/// <summary>
/// Writes a detection's embedding with the denormalized camera/time columns and registers its
/// space. The embedding and the space row commit in one transaction.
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
    await db.SaveChangesAsync(ct);
    await tx.CommitAsync(ct);
    if (markAfterCommit)
      spaces.MarkRegistered(detection.Kind, model, normalized.Length);
  }
}
