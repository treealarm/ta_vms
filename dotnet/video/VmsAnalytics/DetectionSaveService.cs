using Analytics;

namespace VmsAnalytics;

public enum DetectionSaveStatus
{
  Saved,
  AlreadySaved,
}

public sealed record DetectionSaveResult(
  DetectionSaveStatus Status,
  Guid DetectionUid,
  string? EventId,
  string? ObjectId,
  Guid? EventUuid);

/// <summary>
/// Idempotent save of one detection: object resolution, event_id selection, crop file,
/// RetainEvent, detection row + embedding, all tracked by the stable delivery key. A retry resumes
/// from the stages already recorded in the journal instead of repeating external effects.
/// </summary>
public sealed class DetectionSaveService(
  IDetectionDeliveryStore deliveries,
  IObjectIdentityResolver objectResolver,
  ObjectSessionService sessions,
  IDetectionCropWriter cropWriter,
  IRetainEventSender retainSender,
  AnalyticsNode node,
  ILogger<DetectionSaveService> logger)
{
  public async Task<DetectionSaveResult> SaveAsync(
    DetectionEvent evt,
    EffectiveEmbedding embedding,
    string cameraId,
    string kind,
    DateTime detectedAtUtc,
    bool retain,
    bool storeEmbeddings,
    uint timeoutSeconds,
    CancellationToken ct)
  {
    var key = DetectionDeliveryKey.Create(cameraId, evt.TrackId, kind, detectedAtUtc);
    var detectedAt = key.DetectedAtUtc;

    await using var lease = await deliveries.AcquireAsync(key, ct);

    var record = await deliveries.InitializeAsync(key, retain, node.OwnServerId, ct);
    if (record.DetectionId is not null)
    {
      if (record.DetectionUid is not { } completedUid)
        throw new InvalidOperationException(
          $"Delivery {key.Canonical} points at a missing detection row");
      logger.LogInformation(
        "Duplicate detection delivery: camera={CameraId} track={TrackId} kind={Kind} detected={DetectedAt:O} uid={DetectionUid}",
        key.CameraId, key.TrackId, key.Kind, detectedAt, completedUid);
      return new DetectionSaveResult(
        DetectionSaveStatus.AlreadySaved, completedUid,
        record.EventId, record.ObjectId, record.EventUuid);
    }

    var objectId = record.ObjectId;
    if (objectId is null)
    {
      objectId = await objectResolver.ResolveAsync(
        evt.Kind, embedding.Vector, embedding.Model, embedding.IsFresh,
        cameraId, evt.TrackId, detectedAt,
        evt.HasRecognizedText ? evt.RecognizedText : null, ct);
      await deliveries.SetObjectIdAsync(key, objectId, ct);
    }

    var eventId = record.EventId;
    if (eventId is null)
    {
      eventId = await sessions.SelectEventIdAsync(objectId, detectedAt, ct);
      await deliveries.SetEventIdAsync(key, eventId, ct);
    }

    var (storageId, cropPath) = await EnsureCropAsync(evt, cameraId, key, record, ct);

    var eventUuid = record.EventUuid;
    if (record.RetainState is DeliveryStates.Pending or DeliveryStates.Started)
    {
      await deliveries.BeginRetainAsync(key, ct);
      var outcome = await retainSender.SendAsync(new RetainEventCall(
        EventId: eventId,
        CameraId: cameraId,
        DetectedAtUtc: detectedAt,
        ObjectId: objectId,
        TimeoutSeconds: timeoutSeconds,
        DeliveryKey: key.Canonical,
        Kind: evt.Kind,
        Confidence: evt.Confidence,
        TrackId: evt.TrackId), ct);
      if (outcome.Succeeded && outcome.EventUuid is { } uuid)
      {
        await deliveries.CompleteRetainAsync(key, uuid, succeeded: true, ct);
        eventUuid = uuid;
      }
      else
      {
        await deliveries.CompleteRetainAsync(key, null, succeeded: false, ct);
        eventUuid = null;
      }
    }

    float[]? normalized = null;
    if (storeEmbeddings && EmbeddingCodec.TryNormalize(embedding.Vector, out var vector))
      normalized = vector;

    var draft = new DetectionDraft(
      Uid: Guid.NewGuid(),
      CameraId: cameraId,
      // The delivery owner, immutable since InitializeAsync — not this process's node: a retry on
      // another node after a camera move keeps the owner that froze the crop path.
      ServerId: record.ServerId,
      TrackId: evt.TrackId,
      Kind: kind,
      Confidence: evt.Confidence,
      DetectedAtUtc: detectedAt,
      EventId: eventId,
      EventUuid: eventUuid,
      ObjectId: objectId,
      StorageId: storageId,
      CropPath: cropPath,
      PlateText: evt.HasRecognizedText ? evt.RecognizedText : null,
      NormalizedEmbedding: normalized,
      EmbeddingModel: EmbeddingCodec.ModelOrEmpty(embedding.Model));
    var detectionUid = await deliveries.CompleteDetectionAsync(key, draft, ct);

    return new DetectionSaveResult(
      DetectionSaveStatus.Saved, detectionUid, eventId, objectId, eventUuid);
  }

  private async Task<(string? StorageId, string? CropPath)> EnsureCropAsync(
    DetectionEvent evt, string cameraId, DetectionDeliveryKey key, DeliveryRecord record,
    CancellationToken ct)
  {
    if (record.CropState == DeliveryStates.Done)
      return (record.StorageId, record.CropPath);

    var jpeg = evt.CropJpeg.ToByteArray();
    // The crop file belongs to the disk of the node that initialized the delivery. A retry on
    // another node must not write onto its own storage using that node's storage id/path.
    var isOwner = string.Equals(record.ServerId, node.OwnServerId, StringComparison.OrdinalIgnoreCase);

    if (record.CropState == DeliveryStates.Started)
    {
      if (record.StorageId is null || record.CropPath is null)
      {
        await deliveries.CompleteCropAsync(key, null, null, ct);
        return (null, null);
      }

      if (!isOwner)
      {
        // The path was frozen by the owner: keep it (its file may already exist on the owner's
        // disk), but do not write a file here.
        await deliveries.CompleteCropAsync(key, record.StorageId, record.CropPath, ct);
        return (record.StorageId, record.CropPath);
      }

      var rewritten = await cropWriter.WriteAsync(
        record.StorageId, record.CropPath, jpeg, ct);
      if (rewritten)
      {
        await deliveries.CompleteCropAsync(key, record.StorageId, record.CropPath, ct);
        return (record.StorageId, record.CropPath);
      }
      await deliveries.CompleteCropAsync(key, null, null, ct);
      return (null, null);
    }

    // Pending: choose the storage and deterministic path, record them before touching the disk,
    // then write via a temporary file and atomic rename. A non-owner node cannot choose a path
    // for the owner's disk, so the crop is skipped.
    if (!isOwner || evt.CropJpeg.IsEmpty)
    {
      await deliveries.CompleteCropAsync(key, null, null, ct);
      return (null, null);
    }

    var target = await cropWriter.PlanAsync(cameraId, key, ct);
    if (target is null)
    {
      await deliveries.CompleteCropAsync(key, null, null, ct);
      return (null, null);
    }

    await deliveries.BeginCropAsync(key, target.StorageId, target.RelativePath, ct);
    var written = await cropWriter.WriteAsync(
      target.StorageId, target.RelativePath, jpeg, ct);
    if (written)
    {
      await deliveries.CompleteCropAsync(key, target.StorageId, target.RelativePath, ct);
      return (target.StorageId, target.RelativePath);
    }
    await deliveries.CompleteCropAsync(key, null, null, ct);
    return (null, null);
  }
}
