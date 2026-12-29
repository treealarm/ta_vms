using Grpc.Core;
using Grpc.Core.Interceptors;

namespace VmsCfg;

/// <summary>
/// Runs every mutating VmsCfg RPC — unary and streaming, including uploads — under the backup
/// barrier write gate. Reads stay available; the backup control RPCs themselves are exempt.
/// </summary>
public sealed class MaintenanceInterceptor(SiteBackupService backup) : Interceptor
{
  private static readonly HashSet<string> Exempt = new(StringComparer.Ordinal)
  {
    "BeginMaintenance", "EndMaintenance", "GetMaintenance",
    "GetBackupSettings", "GetBackupStatus", "BeginBackupPeriod", "CompleteBackupPeriod",
    "UpdateBackupSettings", "ReportBackupExecutor",
  };

  private static string MethodName(string method) =>
    method[(method.LastIndexOf('/') + 1)..];

  private static bool IsReadOnly(string name) =>
    name == "ResolveIntegrationRoute" || name.StartsWith("List", StringComparison.Ordinal) ||
    (name.StartsWith("Get", StringComparison.Ordinal) && name != "GetOrAssignMediaMtxServer");

  private bool IsGated(string method)
  {
    var name = MethodName(method);
    return !Exempt.Contains(name) && !IsReadOnly(name);
  }

  public override async Task<TResponse> UnaryServerHandler<TRequest, TResponse>(
    TRequest request, ServerCallContext context, UnaryServerMethod<TRequest, TResponse> continuation)
  {
    if (!IsGated(context.Method))
      return await continuation(request, context);
    return await backup.RunWriteAsync(
      () => continuation(request, context), context.CancellationToken);
  }

  public override async Task<TResponse> ClientStreamingServerHandler<TRequest, TResponse>(
    IAsyncStreamReader<TRequest> requestStream, ServerCallContext context,
    ClientStreamingServerMethod<TRequest, TResponse> continuation)
  {
    if (!IsGated(context.Method))
      return await continuation(requestStream, context);
    return await backup.RunWriteAsync(
      () => continuation(requestStream, context), context.CancellationToken);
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
    await backup.RunWriteAsync(async () =>
    {
      await continuation(request, responseStream, context);
      return true;
    }, context.CancellationToken);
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
    await backup.RunWriteAsync(async () =>
    {
      await continuation(requestStream, responseStream, context);
      return true;
    }, context.CancellationToken);
  }
}
