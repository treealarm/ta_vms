using System.Collections.Concurrent;
using Grpc.Core;

namespace VmsLog;

/// <summary>Creates the gRPC invoker a service uses to address another app id through its local
/// Dapr sidecar. Callers keep generated clients and protobuf messages; only the invoker is owned
/// outside each routing registry.</summary>
public interface IServiceInvokerFactory
{
  CallInvoker Get(string appId);
}

/// <summary>
/// One cached invoker per target app id. When the Site's link forwarding is configured, target
/// app ids that belong to linked nodes are addressed through this contour's SiteLink gateway with
/// the target app id in a separate metadata field; every other app id keeps the ordinary Dapr
/// invocation path. With neither variable set the factory is the legacy direct-Dapr factory.
/// </summary>
public sealed class DaprServiceInvokerFactory : IServiceInvokerFactory
{
  private readonly ConcurrentDictionary<string, CallInvoker> _invokers = new(StringComparer.Ordinal);
  private readonly string? _forwardAppId;
  private readonly IReadOnlySet<string> _linkedAppIds;

  public DaprServiceInvokerFactory(string? forwardAppId = null, IEnumerable<string>? linkedAppIds = null)
  {
    _forwardAppId = string.IsNullOrWhiteSpace(forwardAppId) ? null : forwardAppId.Trim();
    _linkedAppIds = new HashSet<string>(
      (linkedAppIds ?? []).Where(id => !string.IsNullOrWhiteSpace(id)).Select(id => id.Trim()),
      StringComparer.OrdinalIgnoreCase);
    if (_forwardAppId is null && _linkedAppIds.Count > 0)
      throw new InvalidOperationException(
        $"'{LinkInvocation.ForwardAppIdEnv}' is required when '{LinkInvocation.RemoteAppIdsEnv}' is set");
  }

  /// <summary>Reads the forwarding configuration. An unset forward app id with no remote app ids
  /// keeps the legacy direct-Dapr behavior; a half-configured forwarding path fails at startup.</summary>
  public static DaprServiceInvokerFactory FromEnvironment()
  {
    var forward = Environment.GetEnvironmentVariable(LinkInvocation.ForwardAppIdEnv);
    var remote = Environment.GetEnvironmentVariable(LinkInvocation.RemoteAppIdsEnv);
    var hasForward = !string.IsNullOrWhiteSpace(forward);
    var hasRemote = !string.IsNullOrWhiteSpace(remote);
    if (!hasForward && !hasRemote)
      return new DaprServiceInvokerFactory();
    if (!hasForward)
      throw new InvalidOperationException(
        $"'{LinkInvocation.RemoteAppIdsEnv}' is set but '{LinkInvocation.ForwardAppIdEnv}' is not set");
    if (!hasRemote)
      throw new InvalidOperationException(
        $"'{LinkInvocation.ForwardAppIdEnv}' is set but '{LinkInvocation.RemoteAppIdsEnv}' is not set");
    var linked = remote!
      .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
      .ToArray();
    if (linked.Length == 0)
      throw new InvalidOperationException(
        $"'{LinkInvocation.RemoteAppIdsEnv}' must list at least one target app id");
    return new DaprServiceInvokerFactory(forward, linked);
  }

  public CallInvoker Get(string appId)
  {
    if (string.IsNullOrWhiteSpace(appId))
      throw new InvalidOperationException("app id must not be empty");
    return _invokers.GetOrAdd(appId, Create);
  }

  private CallInvoker Create(string appId) =>
    _forwardAppId is not null && _linkedAppIds.Contains(appId)
      ? LinkInvocation.CreateForwardedInvoker(appId, _forwardAppId)
      : DaprInvocation.CreateInvoker(appId);
}
