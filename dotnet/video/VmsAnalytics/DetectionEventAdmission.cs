using Analytics;

namespace VmsAnalytics;

/// <summary>
/// What admitting one detection event decided: whether it becomes a persisted detection and the
/// effective embedding to save it with.
/// </summary>
public sealed record DetectionAdmissionResult(bool Persisted, EffectiveEmbedding Embedding);

/// <summary>
/// Applies the worker protocol to one above-threshold DetectionEvent. It resolves the effective
/// embedding (updating the per-slot cache and the live probe) for every event, then decides whether
/// the event is persisted: the worker marks candidate frames at the debounce interval, and
/// <see cref="DetectionDebouncer"/> remains a guard across worker restarts and watch rebuilds.
/// Non-candidate frames do not advance the debounce window.
/// </summary>
public sealed class DetectionEventAdmission(
  DetectionDebouncer debouncer,
  TrackEmbeddingCache embeddings,
  RecentLiveEmbeddingCache recentEmbeddings)
{
  public DetectionAdmissionResult Admit(
    DetectionEvent evt, string cameraId, string kind, DateTime detectedAt)
  {
    var embedding = embeddings.Observe(evt, cameraId);

    // Deliberately before the persistence decision: every box shown live must be immediately
    // usable as a vector probe, including a frame for which no DB row is minted. Offering the
    // effective vector with the frame's own time keeps the probe alive across non-fresh frames.
    recentEmbeddings.Offer(
      cameraId, evt.TrackId, kind, detectedAt, embedding.Vector, embedding.Model);

    var persisted = evt.EventCandidate &&
      debouncer.ShouldProcess(cameraId, evt.TrackId, evt.Kind, detectedAt, evt.EmbeddingSlot);
    return new DetectionAdmissionResult(persisted, embedding);
  }
}
