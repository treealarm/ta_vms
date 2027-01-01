using System.Reflection;
using Grpc.Core;

namespace VmsSingleton.Link;

/// <summary>Adapts a generated client to the direct link module inside Site's VmsSingleton: the
/// call is forwarded over the member's mTLS session instead of this process's own Dapr sidecar.
/// Only the allowlisted generic methods are accepted by the module.</summary>
public sealed class LinkDirectCallInvoker(
  ISiteLinkMethodClient link, string targetAppId, string? targetServerId) : CallInvoker
{
  private static readonly PropertyInfo FullNameProperty = typeof(Method<,>)
    .GetProperty("FullName", BindingFlags.Public | BindingFlags.Instance)
    ?? throw new InvalidOperationException("Method<,>.FullName is missing");

  public override AsyncUnaryCall<TResponse> AsyncUnaryCall<TRequest, TResponse>(
    Method<TRequest, TResponse> method, string? host, CallOptions options, TRequest request)
  {
    var path = (string)FullNameProperty.GetValue(method)!;
    var deadline = options.Deadline == DateTime.MaxValue ? (DateTime?)null : options.Deadline;
    var task = link.ForwardMethodAsync<TRequest, TResponse>(
      path, targetAppId, targetServerId, request, deadline,
      options.Headers, responseTrailers: null, options.CancellationToken);
    return new AsyncUnaryCall<TResponse>(
      task,
      Task.FromResult(new Metadata()),
      () => StatusOf(task),
      () => new Metadata(),
      () => { });
  }

  private static Status StatusOf<T>(Task<T> task)
  {
    if (!task.IsFaulted)
      return Status.DefaultSuccess;
    var error = task.Exception?.InnerException;
    return error is RpcException rpc
      ? rpc.Status
      : new Status(StatusCode.Unknown, error?.Message ?? "link call failed");
  }

  public override TResponse BlockingUnaryCall<TRequest, TResponse>(
    Method<TRequest, TResponse> method, string? host, CallOptions options, TRequest request) =>
    AsyncUnaryCall(method, host, options, request).ResponseAsync.GetAwaiter().GetResult();

  public override AsyncServerStreamingCall<TResponse> AsyncServerStreamingCall<TRequest, TResponse>(
    Method<TRequest, TResponse> method, string? host, CallOptions options, TRequest request) =>
    throw new NotSupportedException("direct link call invoker serves unary allowlisted methods");

  public override AsyncClientStreamingCall<TRequest, TResponse> AsyncClientStreamingCall<TRequest, TResponse>(
    Method<TRequest, TResponse> method, string? host, CallOptions options) =>
    throw new NotSupportedException("direct link call invoker serves unary allowlisted methods");

  public override AsyncDuplexStreamingCall<TRequest, TResponse> AsyncDuplexStreamingCall<TRequest, TResponse>(
    Method<TRequest, TResponse> method, string? host, CallOptions options) =>
    throw new NotSupportedException("direct link call invoker serves unary allowlisted methods");
}
