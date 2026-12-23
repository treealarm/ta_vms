using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace VmsAnalytics;

/// <summary>Current journal row of one delivery, joined with the finished detection's uid.</summary>
public sealed record DeliveryRecord(
  DetectionDeliveryKey Key,
  string ServerId,
  string? ObjectId,
  string? EventId,
  string CropState,
  string? StorageId,
  string? CropPath,
  string RetainState,
  Guid? EventUuid,
  long? DetectionId,
  Guid? DetectionUid);

/// <summary>Everything written on the final, atomic detection+embedding insert.</summary>
public sealed record DetectionDraft(
  Guid Uid,
  string CameraId,
  string ServerId,
  long TrackId,
  string Kind,
  float Confidence,
  DateTime DetectedAtUtc,
  string? EventId,
  Guid? EventUuid,
  string? ObjectId,
  string? StorageId,
  string? CropPath,
  string? PlateText,
  float[]? NormalizedEmbedding,
  string EmbeddingModel);

/// <summary>
/// Database side of the idempotent detection save: the delivery lock, the stage journal, and the
/// final atomic row+embedding transaction. An interface so the service's retry and crash-window
/// behaviour can be tested without a database.
/// </summary>
public interface IDetectionDeliveryStore
{
  /// <summary>
  /// Takes the delivery lock for <paramref name="key"/> and waits until it is available. Disposing
  /// the lease releases it.
  /// </summary>
  Task<IAsyncDisposable> AcquireAsync(DetectionDeliveryKey key, CancellationToken ct);

  /// <summary>
  /// Inserts the journal row if absent (retain_state pending/skipped) and returns the stored row.
  /// </summary>
  Task<DeliveryRecord> InitializeAsync(
    DetectionDeliveryKey key, bool retain, string serverId, CancellationToken ct);

  Task SetObjectIdAsync(DetectionDeliveryKey key, string objectId, CancellationToken ct);
  Task SetEventIdAsync(DetectionDeliveryKey key, string eventId, CancellationToken ct);

  /// <summary>Records the chosen storage/path and moves the crop stage to started.</summary>
  Task BeginCropAsync(
    DetectionDeliveryKey key, string storageId, string cropPath, CancellationToken ct);

  /// <summary>
  /// Moves the crop stage to done; NULL storage/path means the detection is saved without a crop.
  /// </summary>
  Task CompleteCropAsync(
    DetectionDeliveryKey key, string? storageId, string? cropPath, CancellationToken ct);

  /// <summary>Moves the retain stage pending to started; an already started stage stays started.</summary>
  Task BeginRetainAsync(DetectionDeliveryKey key, CancellationToken ct);

  /// <summary>Moves the retain stage started to done (with event_uuid) or failed.</summary>
  Task CompleteRetainAsync(
    DetectionDeliveryKey key, Guid? eventUuid, bool succeeded, CancellationToken ct);

  /// <summary>
  /// Inserts the detection row (and its embedding) and links the journal row in one transaction.
  /// If the journal already carries a detection, returns its uid without inserting.
  /// </summary>
  Task<Guid> CompleteDetectionAsync(
    DetectionDeliveryKey key, DetectionDraft draft, CancellationToken ct);
}

/// <summary>
/// PostgreSQL delivery journal. The delivery lock is a session-level advisory lock held on a
/// dedicated connection for the whole operation: a duplicate delivery waits, then observes the
/// finished row or resumes a partial one; closing the connection releases the lock if the owner
/// dies.
/// </summary>
public sealed class PostgresDetectionDeliveryStore(
  NpgsqlDataSource dataSource,
  IDbContextFactory<AnalyticsDbContext> dbFactory,
  DetectionEmbeddingWriter embeddingWriter) : IDetectionDeliveryStore
{
  private const long DeliveryLockSeed = 7743512887;

  public async Task<IAsyncDisposable> AcquireAsync(
    DetectionDeliveryKey key, CancellationToken ct)
  {
    var connection = await dataSource.OpenConnectionAsync(ct);
    try
    {
      await using var cmd = new NpgsqlCommand(
        "SELECT pg_advisory_lock(hashtextextended($1, $2))", connection);
      cmd.Parameters.AddWithValue(key.Canonical);
      cmd.Parameters.AddWithValue(DeliveryLockSeed);
      await cmd.ExecuteNonQueryAsync(ct);
      return new Lease(connection, key.Canonical);
    }
    catch
    {
      await connection.DisposeAsync();
      throw;
    }
  }

  public async Task<DeliveryRecord> InitializeAsync(
    DetectionDeliveryKey key, bool retain, string serverId, CancellationToken ct)
  {
    await using var db = await dbFactory.CreateDbContextAsync(ct);
    await db.Database.ExecuteSqlRawAsync(
      """
      INSERT INTO detection_deliveries (camera_id, track_id, kind, detected_at, retain_state, server_id)
      VALUES ({0}::uuid, {1}, {2}, {3}, {4}, {5})
      ON CONFLICT (camera_id, track_id, kind, detected_at) DO NOTHING
      """,
      new object[]
      {
        key.CameraId, key.TrackId, key.Kind, key.DetectedAtUtc,
        retain ? DeliveryStates.Pending : DeliveryStates.Skipped,
        serverId,
      },
      ct);

    var row = await FindRowAsync(db, key, ct)
      ?? throw new InvalidOperationException($"Delivery row for {key.Canonical} was not created");
    return await ToRecordAsync(db, row, ct);
  }

  public async Task SetObjectIdAsync(
    DetectionDeliveryKey key, string objectId, CancellationToken ct)
  {
    await using var db = await dbFactory.CreateDbContextAsync(ct);
    var updated = await KeyQuery(db, key).ExecuteUpdateAsync(
      s => s.SetProperty(d => d.ObjectId, objectId), ct);
    RequireUpdated(updated, key);
  }

  public async Task SetEventIdAsync(
    DetectionDeliveryKey key, string eventId, CancellationToken ct)
  {
    await using var db = await dbFactory.CreateDbContextAsync(ct);
    var updated = await KeyQuery(db, key).ExecuteUpdateAsync(
      s => s.SetProperty(d => d.EventId, eventId), ct);
    RequireUpdated(updated, key);
  }

  public async Task BeginCropAsync(
    DetectionDeliveryKey key, string storageId, string cropPath, CancellationToken ct)
  {
    await using var db = await dbFactory.CreateDbContextAsync(ct);
    await KeyQuery(db, key)
      .Where(d => d.CropState == DeliveryStates.Pending)
      .ExecuteUpdateAsync(
        s => s
          .SetProperty(d => d.CropState, DeliveryStates.Started)
          .SetProperty(d => d.StorageId, storageId)
          .SetProperty(d => d.CropPath, cropPath),
        ct);
  }

  public async Task CompleteCropAsync(
    DetectionDeliveryKey key, string? storageId, string? cropPath, CancellationToken ct)
  {
    await using var db = await dbFactory.CreateDbContextAsync(ct);
    var updated = await KeyQuery(db, key).ExecuteUpdateAsync(
      s => s
        .SetProperty(d => d.CropState, DeliveryStates.Done)
        .SetProperty(d => d.StorageId, storageId)
        .SetProperty(d => d.CropPath, cropPath),
      ct);
    RequireUpdated(updated, key);
  }

  public async Task BeginRetainAsync(DetectionDeliveryKey key, CancellationToken ct)
  {
    await using var db = await dbFactory.CreateDbContextAsync(ct);
    await KeyQuery(db, key)
      .Where(d => d.RetainState == DeliveryStates.Pending)
      .ExecuteUpdateAsync(
        s => s.SetProperty(d => d.RetainState, DeliveryStates.Started), ct);
  }

  public async Task CompleteRetainAsync(
    DetectionDeliveryKey key, Guid? eventUuid, bool succeeded, CancellationToken ct)
  {
    await using var db = await dbFactory.CreateDbContextAsync(ct);
    var state = succeeded ? DeliveryStates.Done : DeliveryStates.Failed;
    var updated = await KeyQuery(db, key)
      .Where(d => d.RetainState == DeliveryStates.Started)
      .ExecuteUpdateAsync(
        s => s
          .SetProperty(d => d.RetainState, state)
          .SetProperty(d => d.EventUuid, succeeded ? eventUuid : null),
        ct);
    RequireUpdated(updated, key);
  }

  public async Task<Guid> CompleteDetectionAsync(
    DetectionDeliveryKey key, DetectionDraft draft, CancellationToken ct)
  {
    await using var db = await dbFactory.CreateDbContextAsync(ct);
    await using var tx = await db.Database.BeginTransactionAsync(ct);

    await db.Database.ExecuteSqlRawAsync(
      """
      SELECT 1 FROM detection_deliveries
      WHERE camera_id = {0}::uuid AND track_id = {1} AND kind = {2} AND detected_at = {3}
      FOR UPDATE
      """,
      new object[] { key.CameraId, key.TrackId, key.Kind, key.DetectedAtUtc }, ct);

    var row = await FindRowAsync(db, key, ct)
      ?? throw new InvalidOperationException($"Delivery row for {key.Canonical} is missing");
    if (row.DetectionId is { } existingId)
    {
      var existingUid = await db.Detections
        .Where(d => d.Id == existingId)
        .Select(d => d.Uid)
        .SingleAsync(ct);
      await tx.CommitAsync(ct);
      return existingUid;
    }

    var detection = new DbDetection
    {
      Uid = draft.Uid,
      CameraId = draft.CameraId,
      ServerId = draft.ServerId,
      TrackId = draft.TrackId,
      Kind = draft.Kind,
      Confidence = draft.Confidence,
      DetectedAt = draft.DetectedAtUtc,
      EventId = draft.EventId,
      EventUuid = draft.EventUuid,
      ObjectId = draft.ObjectId,
      StorageId = draft.StorageId,
      CropPath = draft.CropPath,
      PlateText = draft.PlateText,
    };
    db.Detections.Add(detection);
    await db.SaveChangesAsync(ct);

    var markAfterCommit = false;
    if (draft.NormalizedEmbedding is { } normalized)
    {
      markAfterCommit = await embeddingWriter.AddInTransactionAsync(
        db, detection, normalized, draft.EmbeddingModel, ct);
    }

    row.DetectionId = detection.Id;
    await db.SaveChangesAsync(ct);
    await tx.CommitAsync(ct);

    if (draft.NormalizedEmbedding is { } committed)
    {
      embeddingWriter.ConfirmCommitted(
        markAfterCommit, detection.Kind, draft.EmbeddingModel, committed.Length);
    }
    return detection.Uid;
  }

  private static IQueryable<DbDetectionDelivery> KeyQuery(
    AnalyticsDbContext db, DetectionDeliveryKey key) =>
    db.DetectionDeliveries.Where(d =>
      d.CameraId == key.CameraId
      && d.TrackId == key.TrackId
      && d.Kind == key.Kind
      && d.DetectedAt == key.DetectedAtUtc);

  private static Task<DbDetectionDelivery?> FindRowAsync(
    AnalyticsDbContext db, DetectionDeliveryKey key, CancellationToken ct) =>
    KeyQuery(db, key).FirstOrDefaultAsync(ct);

  private static async Task<DeliveryRecord> ToRecordAsync(
    AnalyticsDbContext db, DbDetectionDelivery row, CancellationToken ct)
  {
    Guid? detectionUid = null;
    if (row.DetectionId is { } detectionId)
    {
      detectionUid = await db.Detections
        .Where(d => d.Id == detectionId)
        .Select(d => (Guid?)d.Uid)
        .SingleOrDefaultAsync(ct);
    }

    var key = new DetectionDeliveryKey(
      row.CameraId, row.TrackId, row.Kind,
      DetectionDeliveryKey.CanonicalUtc(row.DetectedAt));
    return new DeliveryRecord(
      key, row.ServerId, row.ObjectId, row.EventId, row.CropState, row.StorageId, row.CropPath,
      row.RetainState, row.EventUuid, row.DetectionId, detectionUid);
  }

  private static void RequireUpdated(int updated, DetectionDeliveryKey key)
  {
    if (updated == 0)
      throw new InvalidOperationException(
        $"Delivery row for {key.Canonical} is missing or in an unexpected state");
  }

  private sealed class Lease(NpgsqlConnection connection, string canonicalKey) : IAsyncDisposable
  {
    public async ValueTask DisposeAsync()
    {
      if (connection.State == System.Data.ConnectionState.Open)
      {
        try
        {
          await using var cmd = new NpgsqlCommand(
            "SELECT pg_advisory_unlock(hashtextextended($1, $2))", connection);
          cmd.Parameters.AddWithValue(canonicalKey);
          cmd.Parameters.AddWithValue(DeliveryLockSeed);
          await cmd.ExecuteNonQueryAsync(CancellationToken.None);
        }
        catch
        {
          // Closing the connection releases the session-level lock anyway.
        }
      }
      await connection.DisposeAsync();
    }
  }
}
