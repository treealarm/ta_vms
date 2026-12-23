namespace VmsAnalyticsSingleton;

/// <summary>
/// Database side of the event grouping rule. An interface so the service's cache, fallback and
/// cancellation behaviour can be tested without a database.
/// </summary>
public interface IObjectSessionStore
{
  /// <summary>
  /// Atomically applies <see cref="ObjectSessionPolicy"/> to the session of
  /// <paramref name="objectId"/> and persists the resulting row (if any).
  /// </summary>
  Task<SessionDecision> SelectEventIdAsync(
    string objectId, DateTime detectedAtUtc, CancellationToken ct = default);
}
