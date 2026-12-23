namespace VmsAnalyticsSingleton;

// Chooses the event_id (group label) for a detection given its object_id. Decisions come from
// PostgreSQL while it is reachable, so all instances of one deployment agree; the in-memory cache
// mirrors the last known sessions and is used only as a fallback when the store fails or times
// out. The grouping rule itself lives in ObjectSessionPolicy.
public sealed class ObjectSessionService
{
  private static readonly TimeSpan StoreTimeout = TimeSpan.FromSeconds(5);
  private const int EvictThreshold = 4096;

  private readonly IObjectSessionStore _store;
  private readonly ObjectSessionPolicy _policy;
  private readonly ILogger<ObjectSessionService> _logger;
  private readonly Func<DateTime> _utcNow;

  private readonly object _lock = new();
  private readonly Dictionary<string, ObjectSessionRow> _sessions = new(StringComparer.Ordinal);

  public ObjectSessionService(
    IObjectSessionStore store, ObjectSessionPolicy policy, ILogger<ObjectSessionService> logger)
    : this(store, policy, logger, () => DateTime.UtcNow)
  {
  }

  internal ObjectSessionService(
    IObjectSessionStore store, ObjectSessionPolicy policy, ILogger<ObjectSessionService> logger,
    Func<DateTime> utcNow)
  {
    _store = store;
    _policy = policy;
    _logger = logger;
    _utcNow = utcNow;
  }

  public async Task<string> SelectEventIdAsync(
    string objectId, DateTime detectedAtUtc, CancellationToken ct = default)
  {
    var detectedAt = DetectionDeliveryKey.CanonicalUtc(detectedAtUtc);
    try
    {
      var decision = await WithStoreTimeoutAsync(
        t => _store.SelectEventIdAsync(objectId, detectedAt, t), ct);
      Remember(objectId, decision);
      return decision.EventId;
    }
    catch (OperationCanceledException) when (ct.IsCancellationRequested)
    {
      throw;
    }
    catch (Exception ex)
    {
      _logger.LogWarning(ex,
        "Object session store failed; using local fallback grouping for object '{ObjectId}'",
        objectId);
      return DecideLocally(objectId, detectedAt);
    }
  }

  private string DecideLocally(string objectId, DateTime detectedAt)
  {
    lock (_lock)
    {
      EvictLocked();
      _sessions.TryGetValue(objectId, out var existing);
      var decision = _policy.Decide(existing, detectedAt, _utcNow());
      ApplyLocked(objectId, decision);
      return decision.EventId;
    }
  }

  private void Remember(string objectId, SessionDecision decision)
  {
    lock (_lock)
    {
      EvictLocked();
      ApplyLocked(objectId, decision);
    }
  }

  // Caller holds _lock. A one-off decision leaves the stored row untouched, and the cache mirrors
  // the store.
  private void ApplyLocked(string objectId, SessionDecision decision)
  {
    if (decision.Session is { } session)
      _sessions[objectId] = session;
  }

  // Caller holds _lock.
  private void EvictLocked()
  {
    if (_sessions.Count <= EvictThreshold)
      return;
    var cutoff = DetectionDeliveryKey.CanonicalUtc(_utcNow()) - _policy.Gap;
    foreach (var key in _sessions
               .Where(kv => kv.Value.LastSeen < cutoff)
               .Select(kv => kv.Key)
               .ToList())
    {
      _sessions.Remove(key);
    }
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
      throw new TimeoutException("Object session store timed out", ex);
    }
  }
}
