using Grpc.Core;

namespace VmsSingleton.Link;

public enum LinkCloseReason
{
  None,
  Closed,
  Replaced,
  Revoked,
  BindingChanged,
  Expired,
  HeartbeatStale,
  ClockRollback,
  MembershipInvalid,
  Incompatible,
}

public enum LinkControlState
{
  Offline,
  Active,
  Incompatible,
  Inactive,
  Error,
}

/// <summary>One call's cancellation lease; disposed in the caller's finally block.</summary>
public sealed class LinkCallLease : IDisposable
{
  private readonly CancellationTokenSource _source;
  private bool _disposed;

  internal LinkCallLease(LinkSession session, CancellationTokenSource source)
  {
    Session = session;
    _source = source;
  }

  public LinkSession Session { get; }

  public CancellationToken Token => _source.Token;

  public void Dispose()
  {
    if (_disposed)
      return;
    _disposed = true;
    Session.ReleaseCall(_source);
    _source.Dispose();
  }
}

/// <summary>
/// One admitted link session. Cancelling it (replacement connection, revoke, binding change,
/// lifetime expiry or heartbeat loss) cancels every in-flight call and disposes the session's
/// outbound channels. Session state is in memory only: there is no transport database; the
/// membership owner is the source of truth.
/// </summary>
public sealed class LinkSession : IDisposable
{
  private readonly object _gate = new();
  private readonly CancellationTokenSource _sessionCts = new();
  private readonly HashSet<CancellationTokenSource> _calls = new();
  private readonly List<IDisposable> _resources = [];
  private bool _cancelled;
  private LinkCloseReason _closeReason = LinkCloseReason.None;
  private int _activeCalls;

  public string SessionId { get; }
  public ulong SessionNumber { get; }
  public string ServerId { get; }
  public string MembershipId { get; }
  public string LinkId { get; }
  public string Binding { get; }
  public LinkAdmission? Admission { get; }
  public int MaxConcurrentCalls { get; }
  public IReadOnlyList<string> Capabilities { get; }

  public LinkSession(
    string sessionId,
    ulong sessionNumber,
    string serverId,
    string membershipId,
    string linkId,
    string binding = "",
    LinkAdmission? admission = null,
    int maxConcurrentCalls = LinkRoutes.MaxConcurrentCallsPerSession,
    IReadOnlyList<string>? capabilities = null)
  {
    if (string.IsNullOrWhiteSpace(sessionId))
      throw new ArgumentException("session id must not be empty", nameof(sessionId));
    if (maxConcurrentCalls <= 0)
      throw new ArgumentOutOfRangeException(nameof(maxConcurrentCalls));
    SessionId = sessionId;
    SessionNumber = sessionNumber;
    ServerId = serverId;
    MembershipId = membershipId;
    LinkId = linkId;
    Binding = binding;
    Admission = admission;
    MaxConcurrentCalls = maxConcurrentCalls;
    Capabilities = capabilities?.ToArray() ?? [];
  }

  public bool IsOpen
  {
    get { lock (_gate) return !_cancelled; }
  }

  public bool IsClosed => !IsOpen;

  public LinkCloseReason CloseReason
  {
    get { lock (_gate) return _closeReason; }
  }

  public int ActiveCallCount => Volatile.Read(ref _activeCalls);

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

  /// <summary>Closes the session when its time-bounded admission has expired or lost UTC control.</summary>
  public void EnsureAdmission(TimeProvider time)
  {
    if (Admission is null)
      return;
    var state = Admission.Check();
    if (state == LinkAdmissionState.Valid)
      return;
    Close(state == LinkAdmissionState.ClockRollback
      ? LinkCloseReason.ClockRollback
      : LinkCloseReason.Expired);
    throw ClosedException();
  }

  public LinkCallLease RegisterCall(CancellationToken callerToken)
  {
    lock (_gate)
    {
      if (_cancelled)
        throw ClosedExceptionCore();
      if (_activeCalls >= MaxConcurrentCalls)
        throw new RpcException(new Status(StatusCode.ResourceExhausted, "link call limit reached"));
      _activeCalls++;
      var linked = CancellationTokenSource.CreateLinkedTokenSource(callerToken, _sessionCts.Token);
      _calls.Add(linked);
      return new LinkCallLease(this, linked);
    }
  }

  internal void ReleaseCall(CancellationTokenSource source)
  {
    lock (_gate)
    {
      if (_calls.Remove(source))
        _activeCalls = Math.Max(0, _activeCalls - 1);
    }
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

  public void Close(LinkCloseReason reason)
  {
    List<CancellationTokenSource> calls;
    List<IDisposable> resources;
    lock (_gate)
    {
      if (_cancelled)
        return;
      _cancelled = true;
      _closeReason = reason == LinkCloseReason.None ? LinkCloseReason.Closed : reason;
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

  public void Cancel() => Close(LinkCloseReason.Closed);

  public void Dispose() => Close(LinkCloseReason.Closed);

  public RpcException ClosedException()
  {
    lock (_gate)
      return ClosedExceptionCore();
  }

  private RpcException ClosedExceptionCore() =>
    ToRpcException(_closeReason == LinkCloseReason.None ? LinkCloseReason.Closed : _closeReason);

  public static RpcException ToRpcException(LinkCloseReason reason) =>
    reason switch
    {
      LinkCloseReason.Revoked =>
        new RpcException(new Status(StatusCode.PermissionDenied, "link session admission revoked")),
      LinkCloseReason.BindingChanged =>
        new RpcException(new Status(StatusCode.Aborted, "link session binding changed")),
      LinkCloseReason.Expired =>
        new RpcException(new Status(StatusCode.Unauthenticated, "link session admission expired")),
      LinkCloseReason.ClockRollback =>
        new RpcException(new Status(StatusCode.Unauthenticated, "link session time control lost")),
      LinkCloseReason.HeartbeatStale =>
        new RpcException(new Status(StatusCode.Aborted, "link session heartbeat stale")),
      LinkCloseReason.MembershipInvalid =>
        new RpcException(new Status(StatusCode.PermissionDenied, "link membership could not be verified")),
      LinkCloseReason.Incompatible =>
        new RpcException(new Status(StatusCode.FailedPrecondition, "link protocol or capabilities are incompatible")),
      _ =>
        new RpcException(new Status(StatusCode.Aborted, "session replaced or closed")),
    };
}

public sealed record LinkDirectionStatus(
  string ServerId,
  bool ControlSessionActive,
  string? SessionId,
  ulong SessionNumber,
  bool? ReverseReachable,
  string? ReverseError,
  DateTime? LastReverseAttemptUtc,
  LinkControlState ControlState = LinkControlState.Offline,
  string? ControlError = null,
  string? MembershipId = null,
  string? LinkId = null,
  DateTime? AdmissionExpiresUtc = null,
  TimeSpan? ClockSkew = null,
  bool ClockSkewExceeded = false,
  string? ReverseSessionId = null,
  string? ReverseStatus = null,
  IReadOnlyList<string>? Capabilities = null,
  ulong? AppliedGeneration = null,
  ulong? AuthorityGeneration = null,
  bool GenerationLagging = false);

public sealed record SiteSessionAdmission(bool Accepted, LinkSession? Previous, string? RejectionReason);

/// <summary>Site side membership of live control sessions and reverse-direction reachability,
/// kept separate so a one-way break does not look like a lost owner. Session numbers are compared
/// only inside one membership epoch and the highest number survives session removal.</summary>
public sealed class SiteLinkState
{
  private sealed class ReverseEntry(bool reachable, string? error, string? status, string sessionId)
  {
    public bool Reachable { get; } = reachable;
    public string? Error { get; } = error;
    public string? Status { get; } = status;
    public string SessionId { get; } = sessionId;
    public DateTime AtUtc { get; } = DateTime.UtcNow;
  }

  private sealed class ServerEntry
  {
    public LinkSession? Current;
    public string? EpochMembershipId;
    public ulong MaxSessionNumber;
    public HashSet<string> RetiredMemberships { get; } = new(StringComparer.Ordinal);
    public string? IncompatibleReason;
    public string? ControlError;
    public ReverseEntry? Reverse;
    public TimeSpan? ClockSkew;
    public bool ClockSkewExceeded;
    public ulong? AppliedGeneration;
    public ulong? AuthorityGeneration;
    public bool GenerationLagging;
  }

  private readonly object _gate = new();
  private readonly Dictionary<string, ServerEntry> _servers = new(StringComparer.OrdinalIgnoreCase);

  private ServerEntry GetOrAdd(string serverId)
  {
    if (!_servers.TryGetValue(serverId, out var entry))
    {
      entry = new ServerEntry();
      _servers[serverId] = entry;
    }
    return entry;
  }

  public SiteSessionAdmission TryPublish(LinkSession session)
  {
    LinkSession? previous = null;
    lock (_gate)
    {
      var entry = GetOrAdd(session.ServerId);
      var sameEpoch = string.Equals(entry.EpochMembershipId, session.MembershipId, StringComparison.Ordinal);
      if (sameEpoch)
      {
        if (session.SessionNumber <= entry.MaxSessionNumber)
          return new SiteSessionAdmission(
            false, null,
            $"session {session.SessionNumber} is not newer than {entry.MaxSessionNumber}");
      }
      else if (entry.RetiredMemberships.Contains(session.MembershipId))
      {
        return new SiteSessionAdmission(false, null, "membership epoch is retired");
      }

      previous = entry.Current;
      if (!sameEpoch && entry.EpochMembershipId is not null)
        entry.RetiredMemberships.Add(entry.EpochMembershipId);
      entry.Current = session;
      entry.EpochMembershipId = session.MembershipId;
      entry.MaxSessionNumber = session.SessionNumber;
      entry.IncompatibleReason = null;
      entry.ControlError = null;
      entry.Reverse = null;
      entry.ClockSkew = null;
      entry.ClockSkewExceeded = false;
      entry.AppliedGeneration = null;
      entry.AuthorityGeneration = null;
      entry.GenerationLagging = false;
    }
    previous?.Close(LinkCloseReason.Replaced);
    return new SiteSessionAdmission(true, previous, null);
  }

  public LinkSession? Get(string serverId)
  {
    lock (_gate)
      return _servers.TryGetValue(serverId, out var entry) ? entry.Current : null;
  }

  public bool IsCurrentSession(string serverId, string sessionId)
  {
    lock (_gate)
      return _servers.TryGetValue(serverId, out var entry) &&
             entry.Current is { } current &&
             string.Equals(current.SessionId, sessionId, StringComparison.Ordinal);
  }

  public void Remove(string serverId, string sessionId, LinkCloseReason reason = LinkCloseReason.Closed)
  {
    LinkSession? removed = null;
    lock (_gate)
    {
      if (_servers.TryGetValue(serverId, out var entry) &&
          entry.Current is not null &&
          string.Equals(entry.Current.SessionId, sessionId, StringComparison.Ordinal))
      {
        removed = entry.Current;
        entry.Current = null;
        if (entry.EpochMembershipId is null)
          entry.EpochMembershipId = removed.MembershipId;
      }
    }
    if (removed is not null && !removed.IsClosed)
      removed.Close(reason);
  }

  public void RecordReverse(
    string serverId, LinkSession session, bool reachable, string? error = null, string? status = null)
  {
    lock (_gate)
    {
      if (!_servers.TryGetValue(serverId, out var entry) ||
          entry.Current is null ||
          !string.Equals(entry.Current.SessionId, session.SessionId, StringComparison.Ordinal))
        return;
      entry.Reverse = new ReverseEntry(reachable, error, status, session.SessionId);
    }
  }

  public void RecordClockSkew(string serverId, LinkSession session, TimeSpan skew)
  {
    lock (_gate)
    {
      if (!_servers.TryGetValue(serverId, out var entry) ||
          entry.Current is null ||
          !string.Equals(entry.Current.SessionId, session.SessionId, StringComparison.Ordinal))
        return;
      entry.ClockSkew = skew;
      entry.ClockSkewExceeded = skew.Duration() > LinkRoutes.MaxClockSkew;
    }
  }

  public void RecordGeneration(
    string serverId, LinkSession session, ulong appliedGeneration, ulong authorityGeneration)
  {
    lock (_gate)
    {
      if (!_servers.TryGetValue(serverId, out var entry) ||
          entry.Current is null ||
          !string.Equals(entry.Current.SessionId, session.SessionId, StringComparison.Ordinal))
        return;
      entry.AppliedGeneration = appliedGeneration;
      entry.AuthorityGeneration = authorityGeneration;
      entry.GenerationLagging = appliedGeneration < authorityGeneration;
    }
  }

  public void RecordAppliedGeneration(string serverId, LinkSession session, ulong appliedGeneration)
  {
    lock (_gate)
    {
      if (!_servers.TryGetValue(serverId, out var entry) ||
          entry.Current is null ||
          !string.Equals(entry.Current.SessionId, session.SessionId, StringComparison.Ordinal))
        return;
      entry.AppliedGeneration = appliedGeneration;
      entry.GenerationLagging = appliedGeneration < (entry.AuthorityGeneration ?? 0);
    }
  }

  public void RecordIncompatible(string serverId, string reason)
  {
    lock (_gate)
    {
      var entry = GetOrAdd(serverId);
      if (entry.Current is { IsOpen: true })
        return;
      entry.IncompatibleReason = reason;
      entry.ControlError = reason;
    }
  }

  public void RecordHandshakeError(string serverId, string reason)
  {
    lock (_gate)
    {
      var entry = GetOrAdd(serverId);
      entry.ControlError = reason;
    }
  }

  public LinkDirectionStatus GetStatus(string serverId)
  {
    lock (_gate)
    {
      _servers.TryGetValue(serverId, out var entry);
      var session = entry?.Current;
      var active = session is { IsOpen: true };
      var reverse = entry?.Reverse;
      var state = active
        ? LinkControlState.Active
        : entry?.IncompatibleReason is not null
          ? LinkControlState.Incompatible
          : LinkControlState.Offline;
      return new LinkDirectionStatus(
        serverId,
        active,
        active ? session!.SessionId : null,
        active ? session!.SessionNumber : 0,
        reverse?.Reachable,
        reverse?.Error,
        reverse?.AtUtc,
        state,
        active ? null : entry?.ControlError ?? entry?.IncompatibleReason,
        active ? session!.MembershipId : null,
        active ? session!.LinkId : null,
        active ? session!.Admission?.ExpiresUtc.UtcDateTime : null,
        active ? entry?.ClockSkew : null,
        active && (entry?.ClockSkewExceeded ?? false),
        reverse?.SessionId,
        reverse?.Status,
        active ? session!.Capabilities : null,
        active ? entry?.AppliedGeneration : null,
        active ? entry?.AuthorityGeneration : null,
        active && (entry?.GenerationLagging ?? false));
    }
  }

  public IReadOnlyList<LinkDirectionStatus> Snapshot()
  {
    List<string> keys;
    lock (_gate) keys = _servers.Keys.OrderBy(id => id, StringComparer.Ordinal).ToList();
    return keys.Select(GetStatus).ToList();
  }
}

public sealed record NodeLinkStatus(
  string? ServerId,
  string? MembershipId,
  string? LinkId,
  bool SessionActive,
  string? SessionId,
  ulong SessionNumber,
  LinkControlState ControlState,
  string? ControlError,
  DateTime? AdmissionExpiresUtc,
  TimeSpan? ClockSkew,
  bool ClockSkewExceeded,
  IReadOnlyList<string>? Capabilities,
  ulong? AppliedGeneration = null,
  ulong? AuthorityGeneration = null,
  bool GenerationLagging = false);

/// <summary>Node side current Session accepted by its parent; a replacement cancels the old one
/// and a stale welcome (lower or equal number in the same membership epoch) is rejected without
/// touching the current session. The highest accepted number survives Clear.</summary>
public sealed class NodeLinkState
{
  private readonly object _gate = new();
  private LinkSession? _current;
  private string? _epochMembershipId;
  private ulong _maxSessionNumber;
  private readonly HashSet<string> _retiredMemberships = new(StringComparer.Ordinal);
  private LinkControlState _controlState = LinkControlState.Offline;
  private string? _controlError;
  private string? _serverId;
  private string? _membershipId;
  private string? _linkId;
  private TimeSpan? _clockSkew;
  private bool _clockSkewExceeded;
  private ulong? _appliedGeneration;
  private ulong? _authorityGeneration;
  private bool _generationLagging;

  public LinkSession? Current
  {
    get { lock (_gate) return _current; }
  }

  public void RecordMembership(string serverId, string membershipId, string linkId)
  {
    lock (_gate)
    {
      _serverId = serverId;
      _membershipId = membershipId;
      _linkId = linkId;
    }
  }

  public bool TrySet(LinkSession session, out string? rejectionReason)
  {
    LinkSession? previous;
    lock (_gate)
    {
      if (session.SessionNumber == 0)
      {
        rejectionReason = "session number must not be zero";
        return false;
      }
      var sameEpoch = string.Equals(_epochMembershipId, session.MembershipId, StringComparison.Ordinal);
      if (sameEpoch)
      {
        if (session.SessionNumber <= _maxSessionNumber)
        {
          rejectionReason = $"session {session.SessionNumber} is not newer than {_maxSessionNumber}";
          return false;
        }
      }
      else if (_retiredMemberships.Contains(session.MembershipId))
      {
        rejectionReason = "membership epoch is retired";
        return false;
      }

      previous = _current;
      if (!sameEpoch && _epochMembershipId is not null)
        _retiredMemberships.Add(_epochMembershipId);
      _current = session;
      _epochMembershipId = session.MembershipId;
      _maxSessionNumber = session.SessionNumber;
      _controlState = LinkControlState.Active;
      _controlError = null;
      _clockSkew = null;
      _clockSkewExceeded = false;
      _appliedGeneration = null;
      _authorityGeneration = null;
      _generationLagging = false;
    }
    previous?.Close(LinkCloseReason.Replaced);
    rejectionReason = null;
    return true;
  }

  public void Set(LinkSession session)
  {
    if (!TrySet(session, out var reason))
      throw new InvalidOperationException($"stale link session welcome: {reason}");
  }

  public void Clear(string sessionId, LinkCloseReason reason = LinkCloseReason.Closed)
  {
    LinkSession? removed = null;
    lock (_gate)
    {
      if (_current is not null && string.Equals(_current.SessionId, sessionId, StringComparison.Ordinal))
      {
        removed = _current;
        _current = null;
        if (_controlState == LinkControlState.Active)
          _controlState = LinkControlState.Offline;
      }
    }
    if (removed is not null && !removed.IsClosed)
      removed.Close(reason);
  }

  public void RecordInactive(string message)
  {
    lock (_gate)
    {
      _controlState = LinkControlState.Inactive;
      _controlError = message;
    }
  }

  public void RecordIncompatible(string message)
  {
    lock (_gate)
    {
      _controlState = LinkControlState.Incompatible;
      _controlError = message;
    }
  }

  public void RecordError(string message)
  {
    lock (_gate)
    {
      _controlState = LinkControlState.Error;
      _controlError = message;
    }
  }

  public void RecordClockSkew(LinkSession session, TimeSpan skew)
  {
    lock (_gate)
    {
      if (_current is null || !string.Equals(_current.SessionId, session.SessionId, StringComparison.Ordinal))
        return;
      _clockSkew = skew;
      _clockSkewExceeded = skew.Duration() > LinkRoutes.MaxClockSkew;
    }
  }

  public void RecordGeneration(
    LinkSession session, ulong? appliedGeneration, ulong? authorityGeneration)
  {
    lock (_gate)
    {
      if (_current is null || !string.Equals(_current.SessionId, session.SessionId, StringComparison.Ordinal))
        return;
      if (appliedGeneration.HasValue)
        _appliedGeneration = appliedGeneration;
      if (authorityGeneration.HasValue)
        _authorityGeneration = authorityGeneration;
      _generationLagging = _appliedGeneration.HasValue && _authorityGeneration.HasValue &&
                           _appliedGeneration.Value < _authorityGeneration.Value;
    }
  }

  public LinkSession RequireCurrent(string sessionId)
  {
    LinkSession? current;
    lock (_gate) current = _current;
    if (current is null)
      throw new RpcException(new Status(StatusCode.Unavailable, "node link control session is offline"));
    if (!string.Equals(current.SessionId, sessionId, StringComparison.Ordinal))
      throw new RpcException(new Status(StatusCode.Aborted, "stale link session"));
    if (!current.IsOpen)
      throw current.ClosedException();
    return current;
  }

  public NodeLinkStatus GetStatus()
  {
    lock (_gate)
    {
      var active = _current is { IsOpen: true };
      return new NodeLinkStatus(
        _serverId,
        active ? _current!.MembershipId : _membershipId,
        active ? _current!.LinkId : _linkId,
        active,
        active ? _current!.SessionId : null,
        active ? _current!.SessionNumber : 0,
        active ? LinkControlState.Active : _controlState,
        active ? null : _controlError,
        active ? _current!.Admission?.ExpiresUtc.UtcDateTime : null,
        active ? _clockSkew : null,
        active && _clockSkewExceeded,
        active ? _current!.Capabilities : null,
        active ? _appliedGeneration : null,
        active ? _authorityGeneration : null,
        active && _generationLagging);
    }
  }
}
