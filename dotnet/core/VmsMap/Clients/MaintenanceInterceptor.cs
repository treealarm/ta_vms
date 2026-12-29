using Grpc.Core;
using Grpc.Core.Interceptors;

namespace VmsMap.Clients;

/// <summary>
/// Runs every mutating map RPC — unary and client-streaming uploads — under the backup write
/// gate, so an active barrier refuses new changes and waits for admitted ones to finish. Reads
/// continue; the gate itself is the only authority, no negative cache is trusted.
/// </summary>
public sealed class MaintenanceInterceptor(MapMaintenanceGate gate) : Interceptor
{
  private static string MethodName(string method) => method[(method.LastIndexOf('/') + 1)..];

  private static bool IsReadOnly(string name) =>
    name.StartsWith("Get", StringComparison.Ordinal) ||
    name.StartsWith("List", StringComparison.Ordinal) ||
    name.StartsWith("Search", StringComparison.Ordinal) ||
    name.StartsWith("Watch", StringComparison.Ordinal);

  private static bool IsGated(string method) => !IsReadOnly(MethodName(method));

  public override async Task<TResponse> UnaryServerHandler<TRequest, TResponse>(
    TRequest request, ServerCallContext context, UnaryServerMethod<TRequest, TResponse> continuation)
  {
    if (!IsGated(context.Method))
      return await continuation(request, context);
    using var hold = gate.Enter();
    return await continuation(request, context);
  }

  public override async Task<TResponse> ClientStreamingServerHandler<TRequest, TResponse>(
    IAsyncStreamReader<TRequest> requestStream, ServerCallContext context,
    ClientStreamingServerMethod<TRequest, TResponse> continuation)
  {
    if (!IsGated(context.Method))
      return await continuation(requestStream, context);
    using var hold = gate.Enter();
    return await continuation(requestStream, context);
  }

  public override async Task ServerStreamingServerHandler<TRequest, TResponse>(
    TRequest request, IServerStreamWriter<TResponse> responseStream, ServerCallContext context,
    ServerStreamingServerMethod<TRequest, TResponse> continuation)
  {
    if (!IsGated(context.Method))
    {
      await continuation(request, responseStream, context);
      return;
    }
    using var hold = gate.Enter();
    await continuation(request, responseStream, context);
  }

  public override async Task DuplexStreamingServerHandler<TRequest, TResponse>(
    IAsyncStreamReader<TRequest> requestStream, IServerStreamWriter<TResponse> responseStream,
    ServerCallContext context, DuplexStreamingServerMethod<TRequest, TResponse> continuation)
  {
    if (!IsGated(context.Method))
    {
      await continuation(requestStream, responseStream, context);
      return;
    }
    using var hold = gate.Enter();
    await continuation(requestStream, responseStream, context);
  }
}
