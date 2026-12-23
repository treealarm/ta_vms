using Pgvector;

namespace VmsAnalyticsSingleton;

internal static class EmbeddingCodec
{
  /// <summary>
  /// The worker's embedding_model as stored. An absent model is the empty string, the same space
  /// as the rows written before the worker named its model.
  /// </summary>
  public static string ModelOrEmpty(string? model) => string.IsNullOrEmpty(model) ? string.Empty : model;

  /// <summary>
  /// Validates and L2-normalizes an embedding from a worker. Returns false for an empty, zero or
  /// non-finite vector.
  /// </summary>
  public static bool TryNormalize(IReadOnlyList<float> source, out float[] normalized)
  {
    normalized = [];
    if (source.Count == 0)
      return false;

    var normSq = 0.0;
    for (var i = 0; i < source.Count; i++)
    {
      var v = source[i];
      if (!float.IsFinite(v))
        return false;
      normSq += v * v;
    }

    if (normSq <= 0.0)
      return false;

    var norm = Math.Sqrt(normSq);
    var values = new float[source.Count];
    for (var i = 0; i < source.Count; i++)
      values[i] = (float)(source[i] / norm);

    normalized = values;
    return true;
  }

  public static Vector ToVector(float[] normalized) => new(normalized);

  /// <summary>
  /// Reads a stored vector back as a normalized float array. A row whose dimension does not match
  /// its declared dim (should be impossible while the CHECK holds) is skipped by returning [].
  /// </summary>
  public static float[] DecodeNormalized(Vector vector, int expectedDim)
  {
    var values = vector.ToArray();
    if (expectedDim <= 0 || values.Length != expectedDim)
      return [];

    var normSq = 0.0;
    for (var i = 0; i < values.Length; i++)
    {
      if (!float.IsFinite(values[i]))
        return [];
      normSq += (double)values[i] * values[i];
    }

    if (normSq <= 0.0)
      return [];

    var norm = (float)Math.Sqrt(normSq);
    for (var i = 0; i < values.Length; i++)
      values[i] /= norm;

    return values;
  }

  public static float Cosine(IReadOnlyList<float> left, IReadOnlyList<float> right)
  {
    if (left.Count == 0 || left.Count != right.Count)
      return 0f;

    var sum = 0f;
    for (var i = 0; i < left.Count; i++)
      sum += left[i] * right[i];
    return sum;
  }

  /// <summary>
  /// Best cosine of <paramref name="candidate"/> against any compatible probe vector.
  /// Face tracks especially need this: one pose can sit at 0.26 to another of the same person,
  /// so a single nearest-in-time sample is a fragile probe.
  /// </summary>
  public static float MaxCosine(IReadOnlyList<float[]> probes, IReadOnlyList<float> candidate)
  {
    var best = 0f;
    var any = false;
    foreach (var probe in probes)
    {
      if (probe.Length == 0 || probe.Length != candidate.Count)
        continue;
      var score = Cosine(probe, candidate);
      if (!any || score > best)
      {
        best = score;
        any = true;
      }
    }
    return any ? best : 0f;
  }
}
