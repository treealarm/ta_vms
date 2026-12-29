using VmsLog;
using Dapr.Client;
using Grpc.Core;

namespace VmsLog;

/// <summary>
/// Creates the gRPC invoker used to call another service through this process's Dapr sidecar.
/// Dapr requires the extra <c>dapr-stream: true</c> metadata on every streaming RPC it proxies; the
/// SDK's <see cref="DaprClient.CreateInvocationInvoker(string)"/> only adds <c>dapr-app-id</c> and
/// the API token. Wrapping the invoker here guarantees the header on every streaming call without
/// touching each client site or duplicating metadata a caller already supplied.
/// </summary>
public static class DaprInvocation
{
  public const string AppIdHeader = "dapr-app-id";
  public const string StreamHeader = "dapr-stream";

  public static CallInvoker CreateInvoker(string appId) =>
    new DaprStreamCallInvoker(DaprInvocation.CreateInvoker(appId));

  /// <summary>Returns the options with exactly one <c>dapr-stream: true</c> entry. The rest of the
  /// caller's metadata is kept unchanged; <c>dapr-app-id</c> is not added here because the SDK's
  /// invocation interceptor inserts it once on the wire.</summary>
  public static CallOptions WithStreamHeader(CallOptions options)
  {
    var headers = new Metadata();
    if (options.Headers is not null)
    {
      foreach (var entry in options.Headers)
      {
        if (string.Equals(entry.Key, StreamHeader, StringComparison.OrdinalIgnoreCase))
          continue;
        headers.Add(entry);
      }
    }
    headers.Add(StreamHeader, "true");
    return options.WithHeaders(headers);
  }
}

/// <summary>A <see cref="CallInvoker"/> that adds the streaming metadata to client-, server- and
/// bidirectional-streaming calls and passes unary calls through unchanged.</summary>
public sealed class DaprStreamCallInvoker(CallInvoker inner) : CallInvoker
{
  public override AsyncUnaryCall<TResponse> AsyncUnaryCall<TRequest, TResponse>(
    Method<TRequest, TResponse> method, string? host, CallOptions options, TRequest request) =>
    inner.AsyncUnaryCall(method, host, options, request);

  public override TResponse BlockingUnaryCall<TRequest, TResponse>(
    Method<TRequest, TResponse> method, string? host, CallOptions options, TRequest request) =>
    inner.BlockingUnaryCall(method, host, options, request);

  public override AsyncServerStreamingCall<TResponse> AsyncServerStreamingCall<TRequest, TResponse>(
    Method<TRequest, TResponse> method, string? host, CallOptions options, TRequest request) =>
    inner.AsyncServerStreamingCall(method, host, DaprInvocation.WithStreamHeader(options), request);

  public override AsyncClientStreamingCall<TRequest, TResponse> AsyncClientStreamingCall<TRequest, TResponse>(
    Method<TRequest, TResponse> method, string? host, CallOptions options) =>
    inner.AsyncClientStreamingCall(method, host, DaprInvocation.WithStreamHeader(options));

  public override AsyncDuplexStreamingCall<TRequest, TResponse> AsyncDuplexStreamingCall<TRequest, TResponse>(
    Method<TRequest, TResponse> method, string? host, CallOptions options) =>
    inner.AsyncDuplexStreamingCall(method, host, DaprInvocation.WithStreamHeader(options));
}
