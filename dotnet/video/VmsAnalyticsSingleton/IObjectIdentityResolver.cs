using Analytics;

namespace VmsAnalyticsSingleton;

// Resolves a stable object_id (the physical object across cameras and time) for a detection.
// Persistence-backed in v1: identity lives in PostgreSQL, so two processes agree and a restart
// preserves it. Peek is the only DB-free operation and is for the live overlay label only.
public interface IObjectIdentityResolver
{
  // embedding is the L2-normalized appearance vector from video_a (carried on every frame of a
  // track; empty when no embedder model), and embeddingModel the model that produced it -- vectors of
  // different models are never compared. embeddingIsFresh is true only on the frame it was actually
  // recomputed, so the resolver searches for a match per real observation, not per frame.
  // recognizedText is the plate/OCR text when present. detectedAtUtc anchors the time window.
  Task<string> ResolveAsync(
    DetectionKind kind, IReadOnlyList<float> embedding, string? embeddingModel, bool embeddingIsFresh,
    string cameraId, long trackId, DateTime detectedAtUtc, string? recognizedText,
    CancellationToken ct = default);

  // Read-only and DB-free: the object_id already resolved for this (camera, track), or null if
  // none (or the local entry expired). Used by the live overlay to label boxes.
  string? Peek(string cameraId, long trackId);

  // Explicit merge of two object ids, stored as an undirected edge; returns the canonical id.
  Task<string> MergeAsync(string leftObjectId, string rightObjectId, CancellationToken ct = default);
}
