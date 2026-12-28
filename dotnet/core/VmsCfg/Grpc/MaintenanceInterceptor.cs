using Grpc.Core;
using Grpc.Core.Interceptors;

namespace VmsCfg;

/// <summary>
/// Pauses writes in VmsCfg while a maintenance pause is active and serialises writes on the
/// backup gate so a starting pause can wait for the ones already inside the service. Reads stay
/// available; the backup control RPCs themselves are exempt.
/// </summary>
public sealed class MaintenanceInterceptor(SiteBackupService backup) : Interceptor
{
  private static readonly HashSet<string> Exempt = new(StringComparer.Ordinal)
  {
    "BeginMaintenance", "EndMaintenance", "GetMaintenance",
    "GetBackupSettings", "GetBackupStatus", "BeginBackupPeriod", "CompleteBackupPeriod",
  };

  private static string MethodName(string method) =>
    method[(method.LastIndexOf('/') + 1)..];

  private static bool IsReadOnly(string name) =>
    name == "ResolveIntegrationRoute" || name.StartsWith("List", StringComparison.Ordinal) ||
    (name.StartsWith("Get", StringComparison.Ordinal) && name != "GetOrAssignMediaMtxServer");

  public override async Task<TResponse> UnaryServerHandler<TRequest, TResponse>(
    TRequest request,
    ServerCallContext context,
    UnaryServerMethod<TRequest, TResponse> continuation)
  {
    var name = MethodName(context.Method);
    if (Exempt.Contains(name) || IsReadOnly(name))
      return await continuation(request, context);
    return await backup.RunWriteAsync(
      () => continuation(request, context), context.CancellationToken);
  }
}
