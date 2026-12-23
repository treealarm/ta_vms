namespace VmsAnalytics;

/// <summary>
/// The embedding a detection is persisted with: either the normalized vector carried by the
/// event itself or the last fresh vector cached for its track, kind and embedding_slot.
/// <see cref="IsFresh"/> says whether the worker computed the vector for this event, not whether it
/// came from the cache.
/// </summary>
public sealed record EffectiveEmbedding(IReadOnlyList<float> Vector, string Model, bool IsFresh)
{
  public static EffectiveEmbedding Empty { get; } = new([], string.Empty, false);
}
