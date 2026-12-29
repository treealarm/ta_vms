using System.Collections.Concurrent;
using Grpc.Core;

namespace VmsSingleton.Link;

/// <summary>One call's cancellation lease; disposed in the caller's finally block.</summary>
public sealed class LinkCallLease : IDisposable
{
  private readonly LinkSession _session;
  private readonly CancellationTokenSource _source;
  private bool _disposed;

  internal LinkCallLease(LinkSession session, CancellationTokenSource source)
  {
    _session = session;
    _source = source;
  }

  public CancellationToken Token => _source.Token;

  public void Dispose()
  {
    if (_disposed)
      return;
    _disposed = true;
    _session.ReleaseCall(_source);
    _source.Dispose();
  }
}

/// <summary>
/// One admitted link session. Cancelling it (replacement connection, detach or heartbeat loss)
/// cancels every in-flight call and disposes the session's outbound channels. Session state is in
/// memory only: there is no transport database; the membership owner is the source of truth.
/// </summary>
public sealed class LinkSession : IDisposable
{
  private readonly object _gate = new();
  private readonly CancellationTokenSource _sessionCts = new();
  private readonly HashSet<CancellationTokenSource> _calls = new();
  private readonly List<IDisposable> _resources = [];
  private bool _cancelled;

  public string SessionId { get; }
  public ulong SessionNumber { get; }
  public string ServerId { get; }
  public string MembershipId { get; }
  public string LinkId { get; }

  public LinkSession(string sessionId, ulong sessionNumber, string serverId, string membershipId, string linkId)
  {
    if (string.IsNullOrWhiteSpace(sessionId))
      throw new ArgumentException("session id must not be empty", nameof(sessionId));
    SessionId = sessionId;
    SessionNumber = sessionNumber;
    ServerId = serverId;
    MembershipId = membershipId;
    LinkId = linkId;
  }

  public CancellationToken Token
  {
    get
    {
      lock (_gate)
      {
        if (_cancelled)
          return new CancellationToken(canceled: true);
      }
      return _sessionCts.Token;
    }
  }

  public LinkCallLease RegisterCall(CancellationToken callerToken)
  {
    lock (_gate)
    {
      if (_cancelled)
        throw new RpcException(new Status(StatusCode.Cancelled, "link session is closed"));
      var linked = CancellationTokenSource.CreateLinkedTokenSource(callerToken, _sessionCts.Token);
      _calls.Add(linked);
      return new LinkCallLease(this, linked);
    }
  }

  internal void ReleaseCall(CancellationTokenSource source)
  {
    lock (_gate)
      _calls.Remove(source);
  }

  public void TrackResource(IDisposable resource)
  {
    lock (_gate)
    {
      if (!_cancelled)
      {
        _resources.Add(resource);
        return;
      }
    }
    resource.Dispose();
  }

  public void Cancel()
  {
    List<CancellationTokenSource> calls;
    List<IDisposable> resources;
    lock (_gate)
    {
      if (_cancelled)
        return;
      _cancelled = true;
      calls = _calls.ToList();
      resources = _resources.ToList();
      _resources.Clear();
    }
    try { _sessionCts.Cancel(); }
    catch (ObjectDisposedException) { }
    foreach (var call in calls)
    {
      try { call.Cancel(); }
      catch (ObjectDisposedException) { }
    }
    foreach (var resource in resources)
    {
      try { resource.Dispose(); }
      catch (Exception) { /* disposing a channel after cancellation must not mask the reason */ }
    }
  }

  public void Dispose() => Cancel();
}

public sealed record LinkDirectionStatus(
  string ServerId,
  bool ControlSessionActive,
  string? SessionId,
  ulong SessionNumber,
  bool? ReverseReachable,
  string? ReverseError,
  DateTime? LastReverseAttemptUtc);

/// <summary>Site side membership of live control sessions and reverse-direction reachability,
/// kept separate so a one-way break does not look like a lost owner.</summary>
public sealed class SiteLinkState
{
  private sealed record ReverseEntry(bool Reachable, string? Error, DateTime AtUtc);

  private readonly ConcurrentDictionary<string, LinkSession> _sessions = new(StringComparer.OrdinalIgnoreCase);
  private readonly ConcurrentDictionary<string, ReverseEntry> _reverse = new(StringComparer.OrdinalIgnoreCase);

  public LinkSession? Replace(LinkSession session)
  {
    LinkSession? previous = null;
    _sessions.AddOrUpdate(
      session.ServerId,
      session,
      (_, existing) =>
      {
        previous = existing;
        return session;
      });
    previous?.Cancel();
    return previous;
  }

  public LinkSession? Get(string serverId) =>
    _sessions.TryGetValue(serverId, out var session) ? session : null;

  public void Remove(string serverId, string sessionId)
  {
    if (_sessions.TryGetValue(serverId, out var existing) &&
        string.Equals(existing.SessionId, sessionId, StringComparison.Ordinal) &&
        _sessions.TryRemove(new KeyValuePair<string, LinkSession>(serverId, existing)))
      existing.Cancel();
  }

  public void RecordReverse(string serverId, bool reachable, string? error = null)
  {
    _reverse[serverId] = new ReverseEntry(reachable, error, DateTime.UtcNow);
  }

  public LinkDirectionStatus GetStatus(string serverId)
  {
    var session = Get(serverId);
    _reverse.TryGetValue(serverId, out var reverse);
    return new LinkDirectionStatus(
      serverId,
      session is not null,
      session?.SessionId,
      session?.SessionNumber ?? 0,
      reverse?.Reachable,
      reverse?.Error,
      reverse?.AtUtc);
  }

  public IReadOnlyList<LinkDirectionStatus> Snapshot() =>
    _sessions.Keys.Concat(_reverse.Keys)
      .Distinct(StringComparer.OrdinalIgnoreCase)
      .OrderBy(id => id, StringComparer.Ordinal)
      .Select(GetStatus)
      .ToList();
}

/// <summary>Node side current Session accepted by its parent; a replacement cancels the old one.</summary>
public sealed class NodeLinkState
{
  private readonly object _gate = new();
  private LinkSession? _current;

  public LinkSession? Current
  {
    get { lock (_gate) return _current; }
  }

  public void Set(LinkSession session)
  {
    LinkSession? previous;
    lock (_gate)
    {
      previous = _current;
      _current = session;
    }
    previous?.Cancel();
  }

  public void Clear(string sessionId)
  {
    LinkSession? removed = null;
    lock (_gate)
    {
      if (_current is not null && string.Equals(_current.SessionId, sessionId, StringComparison.Ordinal))
      {
        removed = _current;
        _current = null;
      }
    }
    removed?.Cancel();
  }

  public LinkSession RequireCurrent(string sessionId)
  {
    LinkSession? current;
    lock (_gate) current = _current;
    if (current is null)
      throw new RpcException(new Status(StatusCode.Unavailable, "node link control session is offline"));
    if (!string.Equals(current.SessionId, sessionId, StringComparison.Ordinal))
      throw new RpcException(new Status(StatusCode.Aborted, "stale link session"));
    return current;
  }
}
