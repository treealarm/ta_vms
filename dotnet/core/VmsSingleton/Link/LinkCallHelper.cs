using Grpc.Core;

namespace VmsSingleton.Link;

public static class LinkCallHelper
{
  // Only protocol-neutral trailers may cross the boundary; arbitrary downstream metadata must not.
  private static readonly HashSet<string> AllowedTrailers = new(StringComparer.OrdinalIgnoreCase)
  {
    "x-vms-retryable",
    "x-vms-warning",
  };

  public static DateTime ComputeDeadline(DateTime? requestedDeadline, LinkOptions options)
  {
    var cap = DateTime.UtcNow + options.CallTimeout;
    if (requestedDeadline is null || requestedDeadline == DateTime.MaxValue || requestedDeadline > cap)
      return cap;
    return requestedDeadline.Value;
  }

  public static DateTime ComputeDeadline(ServerCallContext context, LinkOptions options) =>
    ComputeDeadline(context.Deadline == DateTime.MaxValue ? null : context.Deadline, options);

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

  public static RpcException MapFailure(Exception ex, CancellationToken callerToken, CancellationToken leaseToken)
  {
    if (ex is RpcException rpc)
      return new RpcException(new Status(rpc.StatusCode, rpc.Status.Detail), FilterTrailers(rpc.Trailers));
    if (ex is OperationCanceledException && !callerToken.IsCancellationRequested && leaseToken.IsCancellationRequested)
      return new RpcException(new Status(StatusCode.Cancelled, "link session closed"));
    if (ex is OperationCanceledException)
      return new RpcException(new Status(StatusCode.Cancelled, "call cancelled"));
    return new RpcException(new Status(StatusCode.Unavailable, ex.Message));
  }
}
