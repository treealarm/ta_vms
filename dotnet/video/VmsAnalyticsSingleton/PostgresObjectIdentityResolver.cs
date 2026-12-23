using Analytics;

namespace VmsAnalyticsSingleton;

/// <summary>
/// PostgreSQL-backed re-identification. Candidates are stored embeddings of the same kind, model
/// and dimension within the configured time window; merges are persisted edges in
/// <c>object_merges</c> and canonical ids are the component minima. The only in-memory state is the
/// (camera, track) -> object_id table read by <see cref="Peek"/> and updated on each resolve.
/// </summary>
public sealed class PostgresObjectIdentityResolver : IObjectIdentityResolver
{
  private const int MaxEntries = 2000;
  private static readonly TimeSpan StoreTimeout = TimeSpan.FromSeconds(5);

  private readonly IObjectIdentityStore _store;
  private readonly ILogger<PostgresObjectIdentityResolver> _logger;
  private readonly Func<DateTime> _utcNow;
  private readonly double _minScore;
  private readonly TimeSpan _window;

  private readonly object _lock = new();
  private readonly Dictionary<(string CameraId, long TrackId), TrackLink> _tracks = new();

  private sealed record TrackLink(string ObjectId, bool Provisional, DateTime LastSeen);

  public PostgresObjectIdentityResolver(
    IObjectIdentityStore store, ILogger<PostgresObjectIdentityResolver> logger)
    : this(store, logger, () => DateTime.UtcNow)
  {
  }

  internal PostgresObjectIdentityResolver(
    IObjectIdentityStore store, ILogger<PostgresObjectIdentityResolver> logger,
    Func<DateTime> utcNow)
  {
    _store = store;
    _logger = logger;
    _utcNow = utcNow;
    _minScore = RequireDouble("ANALYTICS_REID_MATCH_MIN_SCORE");
    _window = TimeSpan.FromSeconds(RequireUint("ANALYTICS_REID_GALLERY_WINDOW_SECONDS"));
  }

  public async Task<string> ResolveAsync(
    DetectionKind kind, IReadOnlyList<float> embedding, string? embeddingModel,
    bool embeddingIsFresh, string cameraId, long trackId, DateTime detectedAtUtc,
    string? recognizedText, CancellationToken ct = default)
  {
    var now = _utcNow();
    var model = EmbeddingCodec.ModelOrEmpty(embeddingModel);
    var key = (cameraId, trackId);

    float[] normalized = [];
    var hasPersonVector = kind == DetectionKind.Person
      && embedding.Count > 0
      && EmbeddingCodec.TryNormalize(embedding, out normalized);

    TrackLink? current;
    lock (_lock)
    {
      Evict(now);
      _tracks.TryGetValue(key, out current);
    }

    // Only PERSON carries a body embedding today; use it to link across cameras/gaps. Every other
    // kind (and a PERSON frame without a usable vector) gets one identity per track.
    if (!hasPersonVector)
    {
      if (current is not null)
      {
        Remember(key, current.ObjectId, current.Provisional, now);
        return current.ObjectId;
      }

      var fresh = NewObjectId();
      Remember(key, fresh, provisional: false, now);
      return fresh;
    }

    var query = BuildQuery(kind, model, normalized, detectedAtUtc);

    if (current is null)
      return await ResolveNewTrackAsync(key, query, now, ct);

    if (current.Provisional)
      return await ResolveProvisionalTrackAsync(key, current, query, embeddingIsFresh, now, ct);

    return await ResolveKnownTrackAsync(key, current, query, embeddingIsFresh, now, ct);
  }

  public string? Peek(string cameraId, long trackId)
  {
    var now = _utcNow();
    lock (_lock)
    {
      var key = (cameraId, trackId);
      if (!_tracks.TryGetValue(key, out var link))
        return null;
      if (now - link.LastSeen > _window)
      {
        _tracks.Remove(key);
        return null;
      }
      return link.ObjectId;
    }
  }

  public Task<string> MergeAsync(
    string leftObjectId, string rightObjectId, CancellationToken ct = default) =>
    _store.MergeAsync(leftObjectId, rightObjectId, ct);

  private async Task<string> ResolveNewTrackAsync(
    (string CameraId, long TrackId) key, IdentityQuery query, DateTime now, CancellationToken ct)
  {
    try
    {
      var match = await WithStoreTimeoutAsync(t => _store.FindMatchAsync(query, t), ct);
      if (match is not null)
      {
        Remember(key, match.CanonicalObjectId, provisional: false, now);
        return match.CanonicalObjectId;
      }

      var newId = NewObjectId();
      Remember(key, newId, provisional: false, now);
      return newId;
    }
    catch (OperationCanceledException) when (ct.IsCancellationRequested)
    {
      throw;
    }
    catch (Exception ex)
    {
      _logger.LogWarning(ex,
        "Re-id: matching new track {CameraId}/{TrackId} failed; using a provisional object id",
        key.CameraId, key.TrackId);
      var provisional = NewObjectId();
      Remember(key, provisional, provisional: true, now);
      return provisional;
    }
  }

  private async Task<string> ResolveKnownTrackAsync(
    (string CameraId, long TrackId) key, TrackLink current, IdentityQuery query,
    bool embeddingIsFresh, DateTime now, CancellationToken ct)
  {
    if (!embeddingIsFresh)
    {
      try
      {
        var canonical = await WithStoreTimeoutAsync(
          t => _store.ResolveCanonicalAsync(current.ObjectId, t), ct);
        Remember(key, canonical, provisional: false, now);
        return canonical;
      }
      catch (OperationCanceledException) when (ct.IsCancellationRequested)
      {
        throw;
      }
      catch (Exception ex)
      {
        _logger.LogWarning(ex,
          "Re-id: canonical resolution for track {CameraId}/{TrackId} failed; keeping the last known id",
          key.CameraId, key.TrackId);
        Remember(key, current.ObjectId, provisional: false, now);
        return current.ObjectId;
      }
    }

    try
    {
      var result = await WithStoreTimeoutAsync(
        t => _store.FindAndMergeAsync(current.ObjectId, query, t), ct);
      Remember(key, result.CanonicalObjectId, provisional: false, now);
      return result.CanonicalObjectId;
    }
    catch (OperationCanceledException) when (ct.IsCancellationRequested)
    {
      throw;
    }
    catch (Exception ex)
    {
      _logger.LogWarning(ex,
        "Re-id: matching track {CameraId}/{TrackId} failed; keeping the last known id",
        key.CameraId, key.TrackId);
      Remember(key, current.ObjectId, provisional: false, now);
      return current.ObjectId;
    }
  }

  private async Task<string> ResolveProvisionalTrackAsync(
    (string CameraId, long TrackId) key, TrackLink current, IdentityQuery query,
    bool embeddingIsFresh, DateTime now, CancellationToken ct)
  {
    if (!embeddingIsFresh)
    {
      try
      {
        var canonical = await WithStoreTimeoutAsync(
          t => _store.ResolveCanonicalAsync(current.ObjectId, t), ct);
        var stillProvisional = string.Equals(canonical, current.ObjectId, StringComparison.Ordinal);
        Remember(key, canonical, stillProvisional, now);
        return canonical;
      }
      catch (OperationCanceledException) when (ct.IsCancellationRequested)
      {
        throw;
      }
      catch (Exception ex)
      {
        _logger.LogWarning(ex,
          "Re-id: canonical resolution for provisional track {CameraId}/{TrackId} failed; keeping it",
          key.CameraId, key.TrackId);
        Remember(key, current.ObjectId, provisional: true, now);
        return current.ObjectId;
      }
    }

    try
    {
      var result = await WithStoreTimeoutAsync(
        t => _store.FindAndMergeAsync(current.ObjectId, query, t), ct);
      var stillProvisional = !result.Matched
        && string.Equals(result.CanonicalObjectId, current.ObjectId, StringComparison.Ordinal);
      Remember(key, result.CanonicalObjectId, stillProvisional, now);
      return result.CanonicalObjectId;
    }
    catch (OperationCanceledException) when (ct.IsCancellationRequested)
    {
      throw;
    }
    catch (Exception ex)
    {
      _logger.LogWarning(ex,
        "Re-id: repair of provisional track {CameraId}/{TrackId} failed; keeping it",
        key.CameraId, key.TrackId);
      Remember(key, current.ObjectId, provisional: true, now);
      return current.ObjectId;
    }
  }

  private IdentityQuery BuildQuery(
    DetectionKind kind, string model, float[] normalized, DateTime detectedAtUtc)
  {
    var anchor = detectedAtUtc.Kind == DateTimeKind.Utc
      ? detectedAtUtc
      : DateTime.SpecifyKind(detectedAtUtc, DateTimeKind.Utc);
    return new IdentityQuery(
      DetectionKinds.ToDbString(kind),
      model,
      normalized.Length,
      EmbeddingCodec.ToVector(normalized),
      anchor - _window,
      anchor + _window,
      (float)_minScore);
  }

  private async Task<T> WithStoreTimeoutAsync<T>(
    Func<CancellationToken, Task<T>> operation, CancellationToken ct)
  {
    using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
    timeoutCts.CancelAfter(StoreTimeout);
    try
    {
      return await operation(timeoutCts.Token);
    }
    catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
    {
      throw new TimeoutException("Object identity store timed out", ex);
    }
  }

  private void Remember(
    (string CameraId, long TrackId) key, string objectId, bool provisional, DateTime now)
  {
    lock (_lock)
    {
      Evict(now);
      _tracks[key] = new TrackLink(objectId, provisional, now);
    }
  }

  // Caller holds _lock.
  private void Evict(DateTime now)
  {
    var cutoff = now - _window;
    var stale = _tracks
      .Where(kv => kv.Value.LastSeen < cutoff)
      .Select(kv => kv.Key)
      .ToList();
    foreach (var key in stale)
      _tracks.Remove(key);

    if (_tracks.Count <= MaxEntries)
      return;

    foreach (var key in _tracks
               .OrderBy(kv => kv.Value.LastSeen)
               .Take(_tracks.Count - MaxEntries)
               .Select(kv => kv.Key)
               .ToList())
      _tracks.Remove(key);
  }

  private static string NewObjectId() => $"obj-{Guid.NewGuid():N}";

  private static uint RequireUint(string name)
  {
    var raw = Environment.GetEnvironmentVariable(name)
      ?? throw new InvalidOperationException($"Required environment variable '{name}' is not set");
    return uint.TryParse(raw, out var v)
      ? v
      : throw new InvalidOperationException($"Required environment variable '{name}' must be a non-negative integer");
  }

  private static double RequireDouble(string name)
  {
    var raw = Environment.GetEnvironmentVariable(name)
      ?? throw new InvalidOperationException($"Required environment variable '{name}' is not set");
    return double.TryParse(raw, System.Globalization.CultureInfo.InvariantCulture, out var v)
      ? v
      : throw new InvalidOperationException($"Required environment variable '{name}' must be a number");
  }
}
