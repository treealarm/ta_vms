using Analytics;
using Microsoft.Extensions.Hosting;

namespace VmsAnalytics;

// Holds one long-lived StreamDetections call per analytics worker (reconnect/backoff per worker).
// For each DetectionEvent: threshold + per-(camera, track) debounce, then persist + crop file on
// the camera's storage volume + RetainEvent — all linked by one shared analytics-{guid} event id
// (watch_id == camera_id, 1:1 — see project plan).
public sealed class DetectionStreamConsumer(
  AnalyticsWorkerRegistry workers,
  AnalyticsWatchCache cache,
  DetectionEventAdmission admission,
  AnalyticsActivityLog activityLog,
  LiveDetectionBroadcaster liveBroadcaster,
  WatchReconciler reconciler,
  MetadataArchiveWriter metadataWriter,
  IObjectIdentityResolver objectResolver,
  VmsLog.EntityStatePublisher entityStatePublisher,
  AnalyticsEventPublisher mapEvents,
  CameraProcessingGate processingGate,
  WatchGenerationTracker generations,
  DetectionSaveService saves,
  ILogger<DetectionStreamConsumer> logger,
  DeviceHistoryTombstoneStore? tombstones = null) : BackgroundService
{
  protected override async Task ExecuteAsync(CancellationToken stoppingToken)
  {
    await Task.WhenAll(workers.Workers.Select(w => ConsumeWorkerAsync(w.Key, w.Value, stoppingToken)));
  }

  private async Task ConsumeWorkerAsync(string workerAppId, IAnalyticsWorkerClient client, CancellationToken stoppingToken)
  {
    while (!stoppingToken.IsCancellationRequested)
    {
      try
      {
        await foreach (var evt in client.StreamDetectionsAsync(stoppingToken))
          await HandleAsync(evt, stoppingToken);
      }
      catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
      {
        break;
      }
      catch (Exception ex)
      {
        logger.LogWarning(ex, "Detection stream to worker '{Worker}' dropped, retrying in 5s", workerAppId);
        // A dropped stream is the liveness signal for that worker: if it restarted, its
        // in-memory watches are gone — reset the reconciler's view of it and keep
        // re-reconciling until the worker is reachable again and StartWatch succeeds.
        reconciler.ResetAssumedState(workerAppId);
        await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
        try
        {
          await reconciler.ReconcileAsync(cache.Watches, stoppingToken);
        }
        catch (Exception reconcileEx)
        {
          logger.LogWarning(reconcileEx, "Post-reconnect reconcile failed (worker '{Worker}' still down?), will retry", workerAppId);
        }
      }
    }
  }

  private async Task HandleAsync(DetectionEvent evt, CancellationToken ct)
  {
    // Taken before anything else so the delivery figure logged below is the wire and not our own
    // bookkeeping.
    var receivedAt = DateTime.UtcNow;

    // watch_id == camera_id (1:1 model, see project plan).
    var cameraId = evt.WatchId;

    // Entry goes through the per-camera gate first. A closed gate means the camera left the watch
    // set; an operation already inside is counted so a purge can wait for it to finish.
    using var processing = processingGate.TryEnter(cameraId);
    if (processing is null)
      return;

    // A camera whose history is being purged has a durable tombstone: a delayed tail from its
    // stopped watch or an old snapshot must not append new detections or crops.
    if (tombstones is not null && await tombstones.IsTombstonedAsync(cameraId, ct))
      return;

    if (!cache.Watches.TryGetValue(cameraId, out var watch) || !watch.Enabled)
      return; // race with a StopWatch that already happened

    // A late event from a stopped watch or from the previous incarnation of a restored camera
    // carries an older generation and is not a detection of the current watch.
    if (!generations.IsCurrent(cameraId, evt.WatchGeneration))
      return;

    if (evt.Confidence < watch.MinConfidence)
      return;

    var detectedAt = evt.DetectedAt.ToDateTime();
    var kind = DetectionKinds.ToDbString(evt.Kind);

    // Two decisions, not one. The worker marks event_candidate frames at the debounce interval;
    // admission combines that with our DetectionDebouncer guard (a worker restart or watch
    // rebuild starts with a fresh first candidate while this process still remembers the previous
    // save) and resolves the effective embedding for live probes and persistence. Whether a
    // persisted detection also becomes an alarm is arming's.
    //
    // They used to be the same condition, so an unarmed camera recorded nothing about what it
    // saw. That is wrong for a camera on continuous recording: the objects are worth having
    // whether or not anyone armed it, and they are what makes the archive searchable later.
    //
    // Worth noting for later: a detection stored without an episode marks footage nobody has
    // asked to keep. If retention is ever taught to drop clips that contain nothing
    // interesting, this is the row it would ask -- and that is an argument for storing them
    // now rather than an argument against.
    var admitted = admission.Admit(evt, cameraId, kind, detectedAt);
    var persisted = admitted.Persisted;
    var retain = persisted && watch.Armed;

    // Debug ring buffer sees every above-threshold event, including debounced ones — that's the
    // point of the panel: to show what the detector actually saw, not just what got stored.
    var activityEntry = new AnalyticsActivityEntry(
      detectedAt, cameraId, evt.TrackId, kind, evt.Confidence,
      evt.Bbox?.X ?? 0, evt.Bbox?.Y ?? 0, evt.Bbox?.Width ?? 0, evt.Bbox?.Height ?? 0,
      evt.HasRecognizedText ? evt.RecognizedText : null,
      evt.CropJpeg.ToByteArray(),
      persisted);
    activityLog.Record(activityEntry);

    // Feed the live overlay with every above-threshold detection (armed or not, debounced or not)
    // so bboxes track smoothly — gating this on `persisted` would make boxes flicker. A geometry-only
    // projection (no crop bytes) is published so the overlay channels stay small. object_id is a
    // read-only peek: it appears on the box once re-id has resolved this track (via a persisted
    // detection), letting the operator see whether a reappearance is the same physical object.
    liveBroadcaster.Publish(new LiveDetection(
      cameraId, evt.TrackId, kind, evt.Confidence,
      evt.Bbox?.X ?? 0, evt.Bbox?.Y ?? 0, evt.Bbox?.Width ?? 0, evt.Bbox?.Height ?? 0,
      detectedAt, evt.HasRecognizedText ? evt.RecognizedText : null, persisted,
      objectResolver.Peek(cameraId, evt.TrackId), Source: "cv"));

    // Recorded for the archive overlay before the debounce gate, for the same reason the live
    // overlay is fed before it: debounce exists to stop one object from minting an event every
    // frame, not to thin out geometry. Gating here would leave the archive with one box every ten
    // seconds, which is not an overlay.
    metadataWriter.Offer(new MetadataSample(
      cameraId, watch.StreamName ?? string.Empty, "cv", detectedAt,
      evt.TrackId, kind, evt.Confidence,
      evt.Bbox?.X ?? 0, evt.Bbox?.Y ?? 0, evt.Bbox?.Width ?? 0, evt.Bbox?.Height ?? 0,
      Label: null,
      PlateText: evt.HasRecognizedText ? evt.RecognizedText : null));

    if (!persisted)
      return;

    // The whole save — object resolution, event_id selection, crop, RetainEvent, detection row
    // with its embedding — is idempotent by the stable delivery key. VmsFs turns event_id into a
    // concrete episode (event_uuid) before the row is written.
    var result = await saves.SaveAsync(
      evt, admitted.Embedding, cameraId, kind, detectedAt, retain, watch.StoreEmbeddings,
      watch.TimeoutSeconds, ct);

    // Two intervals, because they have different cures and were being mistaken for each other.
    // `detect` is detected_at -> emitted_at: the frame reaching the worker and the models finishing
    // with it, which only faster inference or a smaller model stack shortens. `deliver` is
    // emitted_at -> now: the detection queue, gRPC and this process's own scheduling, which is the
    // only part a transport change could touch. Measured, the second turned out to be the small
    // one, and the argument for moving the live overlay off SSE went away with it.
    var detectMs = (evt.EmittedAt.ToDateTime() - detectedAt).TotalMilliseconds;
    var deliverMs = (receivedAt - evt.EmittedAt.ToDateTime()).TotalMilliseconds;

    logger.LogInformation(
      "Detection: camera={CameraId} track={TrackId} kind={Kind} confidence={Confidence:F2} plate={PlateText} event={EventId} object={ObjectId} detect={DetectMs:F0}ms deliver={DeliverMs:F0}ms",
      cameraId, evt.TrackId, evt.Kind, evt.Confidence,
      evt.HasRecognizedText ? evt.RecognizedText : "-", result.EventId, result.ObjectId, detectMs, deliverMs);

    // The row is the record, not this call: `map_event_at` stays null until the map has been told,
    // and the publisher's sweep picks up whatever a crash leaves behind. Here we only shorten the
    // wait to one bus round trip. A duplicate delivery offers the same uid, so no second event is
    // produced; VmsMap deduplicates by detection_uid anyway.
    mapEvents.Offer(result.DetectionUid);

    entityStatePublisher.Publish("detection", $"{cameraId}/{evt.TrackId}", new
    {
      kind = evt.Kind.ToString(),
      confidence = evt.Confidence,
      detected_at = detectedAt,
      camera_id = cameraId,
      event_id = result.EventId,
      event_uuid = result.EventUuid,
      object_id = result.ObjectId,
      bbox = new { x = evt.Bbox?.X ?? 0, y = evt.Bbox?.Y ?? 0, width = evt.Bbox?.Width ?? 0, height = evt.Bbox?.Height ?? 0 },
    });
  }

}
