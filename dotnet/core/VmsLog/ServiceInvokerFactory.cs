using System.Collections.Concurrent;
using Grpc.Core;

namespace VmsLog;

/// <summary>Creates the gRPC invoker a service uses to address another service. Callers keep
/// generated clients and protobuf messages; only the invoker is owned outside each routing
/// registry.</summary>
public interface IServiceInvokerFactory
{
  /// <summary>The local direct-Dapr invoker for an app id in this contour.</summary>
  CallInvoker Get(string appId);

  /// <summary>The invoker for an explicitly chosen contour, service kind and target. The default
  /// implementation keeps legacy test doubles working by falling back to the app id; production
  /// factories override it so the contour and kind are part of the cache key and a Node target is
  /// never served by a same-named local service.</summary>
  CallInvoker Get(ServiceTarget target) => Get(target.AppId);

  /// <summary>True when a Node target is currently addressed through the link gateway rather than
  /// the ordinary local Dapr path. Callers use this only to choose a Node-side resolution step
  /// (for example resolving an archive clip path on the Node instead of locally).</summary>
  bool IsForwarded(ServiceTarget target) => false;
}

/// <summary>
/// One cached invoker per explicit target. The cache key includes the contour, service kind,
/// pinned member server id and app id; local app ids and linked Node app ids therefore never
/// collide even when both are named <c>vmslogger</c>. When the Site's link forwarding is configured
/// every Node target goes through this contour's SiteLink gateway with the target in separate
/// metadata fields; when forwarding is not configured (legacy standalone or a Node contour) a Node
/// target keeps the ordinary local Dapr path. A Node target never silently falls back to a local
/// service when forwarding is configured and the route is missing: the gateway rejects it.
/// </summary>
public sealed class DaprServiceInvokerFactory : IServiceInvokerFactory
{
  private readonly ConcurrentDictionary<string, CallInvoker> _invokers = new(StringComparer.Ordinal);
  private readonly string? _forwardAppId;

  public DaprServiceInvokerFactory(string? forwardAppId = null)
  {
    _forwardAppId = string.IsNullOrWhiteSpace(forwardAppId) ? null : forwardAppId.Trim();
  }

  /// <summary>Reads the forwarding configuration. An unset forward app id keeps the ordinary
  /// direct-Dapr path for every contour; when set, it must name the SiteLink gateway app id.</summary>
  public static DaprServiceInvokerFactory FromEnvironment()
  {
    var forward = Environment.GetEnvironmentVariable(LinkInvocation.ForwardAppIdEnv);
    return new DaprServiceInvokerFactory(forward);
  }

  public CallInvoker Get(string appId)
  {
    if (string.IsNullOrWhiteSpace(appId))
      throw new InvalidOperationException("app id must not be empty");
    return _invokers.GetOrAdd("local\n" + appId.Trim(), _ => DaprInvocation.CreateInvoker(appId.Trim()));
  }

  public CallInvoker Get(ServiceTarget target)
  {
    if (string.IsNullOrWhiteSpace(target.AppId))
      throw new InvalidOperationException("app id must not be empty");
    var appId = target.AppId.Trim();
    if (target.Contour == ServiceContour.Local)
      return Get(appId);

    if (_forwardAppId is null)
      return Get(appId);

    if (string.IsNullOrWhiteSpace(target.ServiceKind))
      throw new InvalidOperationException(
        $"a linked Node target '{appId}' requires an explicit service kind");
    var kind = target.ServiceKind.Trim();
    var serverId = string.IsNullOrWhiteSpace(target.ServerId) ? string.Empty : target.ServerId.Trim();
    var key = $"node\n{kind}\n{serverId}\n{appId}";
    return _invokers.GetOrAdd(key, _ =>
      LinkInvocation.CreateForwardedInvoker(
        appId, _forwardAppId, kind, string.IsNullOrEmpty(serverId) ? null : serverId));
  }

  public bool IsForwarded(ServiceTarget target) =>
    target.Contour == ServiceContour.Node && _forwardAppId is not null;
}
