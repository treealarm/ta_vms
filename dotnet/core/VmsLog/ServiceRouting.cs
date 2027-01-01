namespace VmsLog;

/// <summary>Which contour owns the target of a service call. A Site process calls its own local
/// services directly and a linked Node's services through the SiteLink gateway; the choice is made
/// by the caller before any invoker is cached.</summary>
public enum ServiceContour
{
  Local,
  Node,
}

/// <summary>The service kinds the link membership and the invoker factory distinguish. A kind is
/// part of the cache key and of the target headers, so two services that share an app id in
/// different contours never share an invoker and a missing Node route never falls back to a local
/// service of the same name.</summary>
public static class ServiceKinds
{
  public const string Fs = "fs";
  public const string Media = "media";
  public const string Onvif = "onvif";
  public const string Analytics = "analytics";
  public const string Logger = "logger";
  public const string Integration = "integration";
  public const string Live = "live";
}

/// <summary>An explicitly addressed service endpoint. <see cref="ServerId"/> pins the member when
/// a Node app id is not enough to select one; <see cref="ServiceKind"/> selects the membership
/// service route and is required for a Node target on a link-enabled contour.</summary>
public sealed record ServiceTarget(
  string AppId,
  ServiceContour Contour = ServiceContour.Local,
  string? ServiceKind = null,
  string? ServerId = null)
{
  public static ServiceTarget Local(string appId) => new(appId, ServiceContour.Local);

  public static ServiceTarget Node(string serviceKind, string appId, string? serverId = null) =>
    new(appId, ServiceContour.Node, serviceKind, serverId);
}
