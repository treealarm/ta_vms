using System.Collections.Concurrent;
using Analytics;

namespace VmsAnalytics;

/// <summary>
/// Keeps the last fresh embedding per (camera, watch generation, track, kind, embedding slot) so
/// detections that no longer carry a vector (the worker sends it only on the frame it was freshly
/// computed) can still be persisted with it.
/// </summary>
/// <remarks>
/// <para>
/// The embedding slot is part of the key because FACE and LICENSE_PLATE detections share their
/// parent track_id (or 0): two faces on one person must not overwrite each other's vectors. The
/// watch generation keeps a vector from an old watch incarnation from matching a new track that
/// happens to reuse the same id.
/// </para>
/// <para>
/// Normalization is the one rule everywhere: a non-empty vector that fails
/// <see cref="EmbeddingCodec.TryNormalize"/> is treated as absent (neither stored nor returned as
/// the effective vector). Cleanup is opportunistic — idle entries older than
/// <see cref="Retention"/> are evicted every <see cref="EvictEveryOffers"/> observations, and the
/// size is capped at <see cref="MaxEntries"/> — so it needs no timer or extra configuration.
/// </para>
/// </remarks>
public sealed class TrackEmbeddingCache
{
  private const int MaxEntries = 1024;
  private const int EvictEveryOffers = 256;
  private static readonly TimeSpan Retention = TimeSpan.FromMinutes(10);

  private readonly ConcurrentDictionary<Key, Entry> _entries = new();
  private int _offers;

  private readonly record struct Key(
    string CameraId, ulong WatchGeneration, long TrackId, DetectionKind Kind, long EmbeddingSlot);

  private sealed record Entry(DateTime ObservedAt, float[] Vector, string Model);

  /// <summary>
  /// Resolves the effective embedding for one event and updates the cache when the event carries a
  /// fresh vector. Call for every above-threshold event, including non-candidate frames.
  /// </summary>
  public EffectiveEmbedding Observe(DetectionEvent evt, string cameraId)
  {
    var observedAt = evt.DetectedAt.ToDateTime();
    var key = new Key(
      cameraId, evt.WatchGeneration, evt.TrackId, evt.Kind, evt.EmbeddingSlot);

    EffectiveEmbedding effective;
    if (EmbeddingCodec.TryNormalize(evt.Embedding, out var normalized))
    {
      var model = EmbeddingCodec.ModelOrEmpty(evt.EmbeddingModel);
      effective = new EffectiveEmbedding(normalized, model, evt.EmbeddingIsFresh);
      if (evt.EmbeddingIsFresh)
        _entries[key] = new Entry(observedAt, normalized, model);
    }
    else if (_entries.TryGetValue(key, out var cached))
    {
      effective = new EffectiveEmbedding(cached.Vector, cached.Model, IsFresh: false);
    }
    else
    {
      effective = EffectiveEmbedding.Empty;
    }

    MaybeEvict(observedAt);
    return effective;
  }

  private void MaybeEvict(DateTime now)
  {
    if (_entries.Count <= MaxEntries && Interlocked.Increment(ref _offers) % EvictEveryOffers != 0)
      return;
    Evict(now);
  }

  private void Evict(DateTime now)
  {
    var cutoff = now - Retention;
    foreach (var (key, entry) in _entries)
    {
      if (entry.ObservedAt < cutoff)
        _entries.TryRemove(key, out _);
    }

    if (_entries.Count <= MaxEntries)
      return;

    var excess = _entries.Count - MaxEntries;
    var oldest = _entries
      .OrderBy(pair => pair.Value.ObservedAt)
      .Take(excess)
      .Select(pair => pair.Key)
      .ToList();
    foreach (var key in oldest)
      _entries.TryRemove(key, out _);
  }
}
