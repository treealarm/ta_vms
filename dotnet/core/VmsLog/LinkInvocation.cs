using Grpc.Core;

namespace VmsLog;

/// <summary>
/// Metadata and invoker helpers for the boundary between two Dapr contours (SiteLink/NodeLink).
/// On the Site's local Dapr hop the target app id travels in its own header so the Site gateway
/// can resolve it through the registry; across the mTLS boundary the metadata is rebuilt from an
/// allowlist and never carries dapr-app-id, dapr-stream, API tokens or the user's bearer token.
/// </summary>
public static class LinkInvocation
{
  public const string TargetAppIdHeader = "x-vms-target-app-id";
  public const string TargetServiceKindHeader = "x-vms-target-service-kind";
  // Across the contour boundary this carries the dynamic integration instance app id; the Node
  // accepts it only for the integration kind and checks it against its local placement.
  public const string TargetIntegrationAppIdHeader = "x-vms-target-integration-app-id";
  public const string TargetServerIdHeader = "x-vms-target-server-id";
  public const string SessionHeader = "x-vms-link-session";

  // Configuration of the local forwarding path; unset means the legacy direct-Dapr path.
  public const string ForwardAppIdEnv = "VMS_LINK_FORWARD_APP_ID";

  // The only caller headers that may cross the contour boundary. Authentication, routing and Dapr
  // control headers are deliberately absent: the boundary authenticates by mTLS and rebuilds the
  // metadata itself.
  private static readonly HashSet<string> AllowedCallerHeaders = new(StringComparer.OrdinalIgnoreCase)
  {
    "x-vms-request-id",
  };

  /// <summary>
  /// Creates an invoker that addresses <paramref name="forwardAppId"/> in this contour's Dapr
  /// (the SiteLink gateway) and carries <paramref name="targetAppId"/> in the separate target
  /// header. Dapr's own app id and streaming metadata are still added by
  /// <see cref="DaprInvocation"/> around the local hop.
  /// </summary>
  public static CallInvoker CreateForwardedInvoker(string targetAppId, string forwardAppId) =>
    CreateForwardedInvoker(targetAppId, forwardAppId, serviceKind: null, targetServerId: null);

  public static CallInvoker CreateForwardedInvoker(
    string targetAppId, string forwardAppId, string? serviceKind, string? targetServerId)
  {
    if (string.IsNullOrWhiteSpace(targetAppId))
      throw new InvalidOperationException("target app id must not be empty");
    if (string.IsNullOrWhiteSpace(forwardAppId))
      throw new InvalidOperationException("forward app id must not be empty");
    return new LinkTargetCallInvoker(
      DaprInvocation.CreateInvoker(forwardAppId),
      new ServiceTarget(
        targetAppId.Trim(),
        ServiceContour.Node,
        string.IsNullOrWhiteSpace(serviceKind) ? null : serviceKind.Trim(),
        string.IsNullOrWhiteSpace(targetServerId) ? null : targetServerId.Trim()));
  }

  /// <summary>Returns a fresh metadata set for the mTLS hop: only allowlisted caller headers plus
  /// the membership-bound server id and link session id.</summary>
  public static Metadata BuildCrossContourMetadata(Metadata? source, string serverId, string sessionId)
  {
    if (string.IsNullOrWhiteSpace(serverId))
      throw new InvalidOperationException("server id must not be empty");
    if (string.IsNullOrWhiteSpace(sessionId))
      throw new InvalidOperationException("link session id must not be empty");

    var result = new Metadata();
    if (source is not null)
    {
      foreach (var entry in source)
      {
        if (entry.IsBinary || !AllowedCallerHeaders.Contains(entry.Key))
          continue;
        result.Add(entry.Key, entry.Value);
      }
    }
    result.Add(TargetServerIdHeader, serverId);
    result.Add(SessionHeader, sessionId);
    return result;
  }

  /// <summary>Reads a single non-empty metadata entry; null when absent, throws on duplicates or
  /// an empty value so a caller cannot smuggle two competing targets.</summary>
  public static string? GetSingle(Metadata? metadata, string key)
  {
    if (metadata is null)
      return null;
    string? value = null;
    foreach (var entry in metadata)
    {
      if (!string.Equals(entry.Key, key, StringComparison.OrdinalIgnoreCase))
        continue;
      if (value is not null)
        throw new RpcException(new Status(StatusCode.InvalidArgument, $"duplicate metadata '{key}'"));
      value = entry.Value;
    }
    if (value is not null && string.IsNullOrWhiteSpace(value))
      throw new RpcException(new Status(StatusCode.InvalidArgument, $"empty metadata '{key}'"));
    return value;
  }

  public static CallOptions WithTarget(CallOptions options, string targetAppId) =>
    WithTarget(options, new ServiceTarget(targetAppId));

  public static CallOptions WithTarget(CallOptions options, ServiceTarget target)
  {
    var headers = new Metadata();
    if (options.Headers is not null)
    {
      foreach (var entry in options.Headers)
      {
        if (IsTargetHeader(entry.Key))
          continue;
        headers.Add(entry);
      }
    }
    headers.Add(TargetAppIdHeader, target.AppId);
    if (!string.IsNullOrWhiteSpace(target.ServiceKind))
      headers.Add(TargetServiceKindHeader, target.ServiceKind);
    if (!string.IsNullOrWhiteSpace(target.ServerId))
      headers.Add(TargetServerIdHeader, target.ServerId);
    return options.WithHeaders(headers);
  }

  private static bool IsTargetHeader(string key) =>
    string.Equals(key, TargetAppIdHeader, StringComparison.OrdinalIgnoreCase) ||
    string.Equals(key, TargetServiceKindHeader, StringComparison.OrdinalIgnoreCase) ||
    string.Equals(key, TargetIntegrationAppIdHeader, StringComparison.OrdinalIgnoreCase) ||
    string.Equals(key, TargetServerIdHeader, StringComparison.OrdinalIgnoreCase);
}

/// <summary>Adds the local target metadata to every call shape while leaving streaming
/// metadata to the wrapped <see cref="DaprInvocation"/> invoker.</summary>
public sealed class LinkTargetCallInvoker : CallInvoker
{
  private readonly CallInvoker _inner;
  private readonly ServiceTarget _target;

  public LinkTargetCallInvoker(CallInvoker inner, string targetAppId)
    : this(inner, new ServiceTarget(targetAppId)) { }

  public LinkTargetCallInvoker(CallInvoker inner, ServiceTarget target)
  {
    _inner = inner;
    _target = target;
  }

  public override AsyncUnaryCall<TResponse> AsyncUnaryCall<TRequest, TResponse>(
    Method<TRequest, TResponse> method, string? host, CallOptions options, TRequest request) =>
    _inner.AsyncUnaryCall(method, host, LinkInvocation.WithTarget(options, _target), request);

  public override TResponse BlockingUnaryCall<TRequest, TResponse>(
    Method<TRequest, TResponse> method, string? host, CallOptions options, TRequest request) =>
    _inner.BlockingUnaryCall(method, host, LinkInvocation.WithTarget(options, _target), request);

  public override AsyncServerStreamingCall<TResponse> AsyncServerStreamingCall<TRequest, TResponse>(
    Method<TRequest, TResponse> method, string? host, CallOptions options, TRequest request) =>
    _inner.AsyncServerStreamingCall(method, host, LinkInvocation.WithTarget(options, _target), request);

  public override AsyncClientStreamingCall<TRequest, TResponse> AsyncClientStreamingCall<TRequest, TResponse>(
    Method<TRequest, TResponse> method, string? host, CallOptions options) =>
    _inner.AsyncClientStreamingCall(method, host, LinkInvocation.WithTarget(options, _target));

  public override AsyncDuplexStreamingCall<TRequest, TResponse> AsyncDuplexStreamingCall<TRequest, TResponse>(
    Method<TRequest, TResponse> method, string? host, CallOptions options) =>
    _inner.AsyncDuplexStreamingCall(method, host, LinkInvocation.WithTarget(options, _target));
}
