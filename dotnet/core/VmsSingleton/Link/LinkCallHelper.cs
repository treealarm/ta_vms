using Grpc.Core;

namespace VmsSingleton.Link;

/// <summary>
/// Time budget of one link call: the caller's cancellation plus the remaining deadline measured on
/// the supplied <see cref="TimeProvider"/>. It is created before the target is resolved so target
/// resolution, waiting, reading and every stream write share the same bound.
/// </summary>
public sealed class LinkCallBudget : IDisposable
{
  private readonly CancellationTokenSource _cts;
  private ITimer? _timer;
  private readonly TimeProvider _time;
  private volatile bool _deadlineExpired;

  public CancellationToken CallerToken { get; }
  public CancellationToken Token => _cts.Token;
  public DateTime DeadlineUtc { get; }

  public bool Expired =>
    _deadlineExpired ||
    (DeadlineUtc != DateTime.MaxValue &&
     _time.GetUtcNow().UtcDateTime >= DateTime.SpecifyKind(DeadlineUtc, DateTimeKind.Utc));

  private LinkCallBudget(
    TimeProvider time, DateTime deadlineUtc, CancellationToken callerToken, CancellationTokenSource cts)
  {
    _time = time;
    DeadlineUtc = deadlineUtc;
    CallerToken = callerToken;
    _cts = cts;
  }

  public static LinkCallBudget Create(DateTime deadlineUtc, TimeProvider time, CancellationToken callerToken)
  {
    var normalizedDeadline = deadlineUtc == DateTime.MaxValue
      ? deadlineUtc
      : DateTime.SpecifyKind(deadlineUtc, DateTimeKind.Utc);
    var cts = CancellationTokenSource.CreateLinkedTokenSource(callerToken);
    var budget = new LinkCallBudget(time, normalizedDeadline, callerToken, cts);
    if (normalizedDeadline != DateTime.MaxValue)
    {
      var remaining = normalizedDeadline - time.GetUtcNow().UtcDateTime;
      if (remaining <= TimeSpan.Zero)
      {
        budget.MarkDeadlineExpired();
      }
      else
      {
        budget._timer = time.CreateTimer(
          static state => ((LinkCallBudget)state!).MarkDeadlineExpired(),
          budget, remaining, Timeout.InfiniteTimeSpan);
      }
    }
    return budget;
  }

  private void MarkDeadlineExpired()
  {
    _deadlineExpired = true;
    try { _cts.Cancel(); }
    catch (ObjectDisposedException) { }
  }

  public void Dispose()
  {
    _timer?.Dispose();
    _cts.Dispose();
  }
}

public enum LinkCallOutcome
{
  Success,
  ApplicationStatus,
  TransportFailure,
  Cancelled,
}

public static class LinkCallHelper
{
  // Only protocol-neutral trailers may cross the boundary; arbitrary downstream metadata must not.
  private static readonly HashSet<string> AllowedTrailers = new(StringComparer.OrdinalIgnoreCase)
  {
    "x-vms-retryable",
    "x-vms-warning",
  };

  // Statuses a reached peer can return as normal application answers; they prove the transport
  // (and the reverse entry) is reachable even though the operation itself failed.
  private static readonly HashSet<StatusCode> ApplicationStatuses =
  [
    StatusCode.InvalidArgument,
    StatusCode.NotFound,
    StatusCode.AlreadyExists,
    StatusCode.PermissionDenied,
    StatusCode.FailedPrecondition,
    StatusCode.OutOfRange,
    StatusCode.Unimplemented,
    StatusCode.ResourceExhausted,
    StatusCode.Aborted,
    StatusCode.Internal,
  ];

  public static DateTime ComputeDeadline(DateTime? requestedDeadline, LinkOptions options) =>
    ComputeDeadline(requestedDeadline, options, TimeProvider.System);

  public static DateTime ComputeDeadline(DateTime? requestedDeadline, LinkOptions options, TimeProvider time)
  {
    var cap = time.GetUtcNow().UtcDateTime + options.CallTimeout;
    if (requestedDeadline is null || requestedDeadline == DateTime.MaxValue)
      return cap;
    var normalized = DateTime.SpecifyKind(requestedDeadline.Value, DateTimeKind.Utc);
    return normalized > cap ? cap : normalized;
  }

  public static DateTime ComputeDeadline(ServerCallContext context, LinkOptions options) =>
    ComputeDeadline(context, options, TimeProvider.System);

  public static DateTime ComputeDeadline(ServerCallContext context, LinkOptions options, TimeProvider time) =>
    ComputeDeadline(context.Deadline == DateTime.MaxValue ? null : context.Deadline, options, time);

  public static Metadata FilterTrailers(Metadata? source)
  {
    var result = new Metadata();
    if (source is null)
      return result;
    foreach (var entry in source)
    {
      if (entry.IsBinary || !AllowedTrailers.Contains(entry.Key))
        continue;
      result.Add(entry.Key, entry.Value);
    }
    return result;
  }

  public static void CopyAllowedTrailers(Metadata? source, Metadata? target)
  {
    if (source is null || target is null)
      return;
    foreach (var entry in source)
    {
      if (entry.IsBinary || !AllowedTrailers.Contains(entry.Key))
        continue;
      target.Add(entry.Key, entry.Value);
    }
  }

  public static void RethrowSanitized(RpcException ex) =>
    throw new RpcException(new Status(ex.StatusCode, ex.Status.Detail), FilterTrailers(ex.Trailers));

  /// <summary>Classifies an exception without hiding why the call stopped: caller cancellation,
  /// session close (replacement, revoke, expiry, binding change), deadline expiry, application
  /// status or transport failure are different outcomes.</summary>
  public static RpcException MapFailure(
    Exception ex, CancellationToken callerToken, LinkCallLease lease, LinkCallBudget? budget = null)
  {
    var session = lease.Session;
    RpcException Sanitized(RpcException rpc) =>
      new(new Status(rpc.StatusCode, rpc.Status.Detail), FilterTrailers(rpc.Trailers));

    if (budget is not null && budget.Expired)
    {
      var trailers = ex is RpcException rpcDeadline ? FilterTrailers(rpcDeadline.Trailers) : new Metadata();
      return new RpcException(new Status(StatusCode.DeadlineExceeded, "link call deadline exceeded"), trailers);
    }
    if (callerToken.IsCancellationRequested)
    {
      var trailers = ex is RpcException rpcCancelled ? FilterTrailers(rpcCancelled.Trailers) : new Metadata();
      return new RpcException(new Status(StatusCode.Cancelled, "call cancelled"), trailers);
    }
    if (session.IsClosed)
      return session.ClosedException();
    if (ex is RpcException rpc)
    {
      if (rpc.StatusCode is StatusCode.Cancelled or StatusCode.DeadlineExceeded &&
          lease.Token.IsCancellationRequested)
        return new RpcException(
          new Status(StatusCode.Cancelled, "link session closed"), FilterTrailers(rpc.Trailers));
      return Sanitized(rpc);
    }
    if (ex is OperationCanceledException)
    {
      if (lease.Token.IsCancellationRequested)
        return session.IsClosed
          ? session.ClosedException()
          : new RpcException(new Status(StatusCode.DeadlineExceeded, "link call deadline exceeded"));
      return new RpcException(new Status(StatusCode.Cancelled, "call cancelled"));
    }
    return new RpcException(new Status(StatusCode.Unavailable, ex.Message));
  }

  public static RpcException MapFailure(
    Exception ex, CancellationToken callerToken, CancellationToken leaseToken)
  {
    if (ex is RpcException rpc)
      return new RpcException(new Status(rpc.StatusCode, rpc.Status.Detail), FilterTrailers(rpc.Trailers));
    if (ex is OperationCanceledException && !callerToken.IsCancellationRequested && leaseToken.IsCancellationRequested)
      return new RpcException(new Status(StatusCode.Cancelled, "link session closed"));
    if (ex is OperationCanceledException)
      return new RpcException(new Status(StatusCode.Cancelled, "call cancelled"));
    return new RpcException(new Status(StatusCode.Unavailable, ex.Message));
  }

  public static bool IsApplicationStatus(StatusCode status) => ApplicationStatuses.Contains(status);

  public static LinkCallOutcome ClassifyOutcome(
    Exception ex, CancellationToken callerToken, LinkSession session, LinkCallBudget budget, bool probe = false)
  {
    if (!session.IsOpen)
      return LinkCallOutcome.Cancelled;
    if (ex is RpcException rpc)
    {
      if (rpc.StatusCode == StatusCode.Unavailable)
        return LinkCallOutcome.TransportFailure;
      if (rpc.StatusCode == StatusCode.Cancelled)
        return LinkCallOutcome.Cancelled;
      if (budget.Expired &&
          rpc.StatusCode is StatusCode.Cancelled or StatusCode.DeadlineExceeded)
        return probe ? LinkCallOutcome.TransportFailure : LinkCallOutcome.Cancelled;
      if (!probe && rpc.StatusCode == StatusCode.DeadlineExceeded)
        return LinkCallOutcome.Cancelled;
      if (probe)
      {
        // The probe never reaches FS: NodeLinkControlService answers OK or an admission status.
        // Internal/Unknown/DataLoss here come from the transport layer, not from the probe handler.
        return rpc.StatusCode is StatusCode.InvalidArgument or StatusCode.NotFound or
          StatusCode.AlreadyExists or StatusCode.PermissionDenied or StatusCode.FailedPrecondition or
          StatusCode.OutOfRange or StatusCode.Unimplemented or StatusCode.ResourceExhausted or
          StatusCode.Aborted or StatusCode.Unauthenticated
          ? LinkCallOutcome.ApplicationStatus
          : LinkCallOutcome.TransportFailure;
      }
      return IsApplicationStatus(rpc.StatusCode)
        ? LinkCallOutcome.ApplicationStatus
        : LinkCallOutcome.TransportFailure;
    }
    if (ex is OperationCanceledException)
    {
      if (budget.Expired)
        return LinkCallOutcome.TransportFailure;
      return callerToken.IsCancellationRequested
        ? LinkCallOutcome.Cancelled
        : LinkCallOutcome.TransportFailure;
    }
    return LinkCallOutcome.TransportFailure;
  }
}
