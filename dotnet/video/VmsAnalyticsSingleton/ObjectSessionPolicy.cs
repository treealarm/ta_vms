namespace VmsAnalyticsSingleton;

/// <summary>One stored object session: the group label and its window.</summary>
public sealed record ObjectSessionRow(string EventId, DateTime StartedAt, DateTime LastSeen);

/// <summary>
/// Outcome of the grouping rule. <see cref="Session"/> is null for a one-off event: the event got
/// its own event_id and the stored session must not be read for changes or modified.
/// </summary>
public sealed record SessionDecision(string EventId, ObjectSessionRow? Session);

/// <summary>
/// Pure grouping rule shared by the PostgreSQL path and the local fallback. Reappearance of the
/// same object within the gap — and while the session has not exceeded the maximum duration —
/// reuses its event_id; a gap, a duration cap, an anomalous timestamp or a late event older than
/// the session start gets a fresh event_id instead. VmsFs owns episode lifecycle per event_id.
/// </summary>
public sealed class ObjectSessionPolicy
{
  // Hard cap on how much continuous detection maps to a single event_id.
  public static readonly TimeSpan MaxEventDuration = TimeSpan.FromMinutes(3);

  // Allowed clock skew between the worker and the database, and allowed reordering/latency.
  public static readonly TimeSpan ReorderingSlack = TimeSpan.FromMinutes(5);

  public TimeSpan Gap { get; }

  public TimeSpan StaleWindow => Gap + MaxEventDuration + ReorderingSlack;

  public ObjectSessionPolicy(TimeSpan gap)
  {
    if (gap <= TimeSpan.Zero)
      throw new ArgumentOutOfRangeException(nameof(gap), "Gap must be positive");
    Gap = gap;
  }

  public static ObjectSessionPolicy FromEnvironment() =>
    new(TimeSpan.FromSeconds(RequireUint("ANALYTICS_EVENT_GROUP_GAP_SECONDS")));

  public SessionDecision Decide(
    ObjectSessionRow? existing, DateTime detectedAtUtc, DateTime nowUtc)
  {
    var detectedAt = DetectionDeliveryKey.CanonicalUtc(detectedAtUtc);
    var now = DetectionDeliveryKey.CanonicalUtc(nowUtc);

    // Too old or too far in the future cuts the event out of time grouping altogether (plan 15
    // horizon): it gets its own one-off id and must not open or move a session.
    if (detectedAt < now - StaleWindow || detectedAt > now + ReorderingSlack)
      return OneOff();

    if (existing is not null)
    {
      // Older than the session start by more than the gap: a late event that cannot belong to
      // this session and must not roll it back.
      if (detectedAt < existing.StartedAt - Gap)
        return OneOff();

      // Out-of-order events inside the usable window land inside the already open session: the
      // reuse conditions hold (negative differences are below both limits), and last_seen never
      // moves backwards.
      if (detectedAt - existing.LastSeen < Gap
          && detectedAt - existing.StartedAt < MaxEventDuration)
      {
        var lastSeen = detectedAt > existing.LastSeen ? detectedAt : existing.LastSeen;
        return new SessionDecision(
          existing.EventId,
          new ObjectSessionRow(existing.EventId, existing.StartedAt, lastSeen));
      }
    }

    var eventId = NewEventId();
    return new SessionDecision(eventId, new ObjectSessionRow(eventId, detectedAt, detectedAt));
  }

  private static SessionDecision OneOff() => new(NewEventId(), Session: null);

  private static string NewEventId() => $"evt-{Guid.NewGuid()}";

  private static uint RequireUint(string name)
  {
    var raw = Environment.GetEnvironmentVariable(name)
      ?? throw new InvalidOperationException($"Required environment variable '{name}' is not set");
    return uint.TryParse(raw, out var v)
      ? v
      : throw new InvalidOperationException($"Required environment variable '{name}' must be a non-negative integer");
  }
}
