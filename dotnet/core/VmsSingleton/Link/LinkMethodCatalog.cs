using System.Reflection;
using Grpc.Core;
using Vms.Control;
using Vms.Fs;
using Vms.Integration;
using VmsLog;

namespace VmsSingleton.Link;

/// <summary>One explicitly allowed typed method that crosses the link without a bespoke handler.
/// The generated gRPC method descriptor is kept so both ends call the same typed client/server
/// shape; the service kind selects the member route and the local pair service.</summary>
public sealed record LinkMethodSpec(
  string Path,
  string ServiceKind,
  Type ServiceMarker,
  object Method,
  Type RequestType,
  Type ResponseType,
  MethodType MethodType);

/// <summary>
/// The complete allowlist of the generic typed routes. Each service marker contributes its
/// generated gRPC descriptors; only the methods not already served by a bespoke handler are
/// listed here (FS and the archive media frame have their own scope/path rules). Nothing outside
/// this table or the bespoke routes can reach a handler. The reflection reads the descriptors
/// generated in this assembly and never opens a generic byte tunnel.
/// </summary>
public static class LinkMethodCatalog
{
  private const BindingFlags MethodFieldFlags =
    BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public;

  private static readonly (Type Marker, string ServiceKind,
    IReadOnlySet<string> Excluded, IReadOnlySet<string>? Included)[] Services =
  [
    (typeof(Vms.Fs.FsService), ServiceKinds.Fs,
      new HashSet<string>(StringComparer.Ordinal),
      new HashSet<string>(StringComparer.Ordinal)
      {
        // Generic FS reads for the Site UI/archive. Bespoke routes (GetFsActivity, ReadArchiveTs,
        // StatArchiveTs, GetRecordingsAround, exports, GetRecordingByUid, ListDirectories,
        // RetainEvent) keep their own owner/path/transfer rules and are excluded here.
        "GetRecordings", "GetRecordingRanges", "GetRecordingCoverage", "GetRecordingTimeline",
        "GetClipsFrom", "GetCameraRetentionStatus", "ListRetentionEvents", "ListSourceOutages",
        "ListSourceStates", "GetClipsForEvent", "GetClipIndexes", "GetMetadataSamples",
        "GetMetadataCoverage", "CheckRecordingReadiness", "GetCameraStorage",
      }),
    (typeof(Vms.Onvif.OnvifService), ServiceKinds.Onvif,
      new HashSet<string>(StringComparer.Ordinal) { "PushMetadataDocuments" }, null),
    (typeof(Vms.Onvif.PtzService), ServiceKinds.Onvif,
      new HashSet<string>(StringComparer.Ordinal), null),
    (typeof(Vms.Onvif.DeviceIoService), ServiceKinds.Onvif,
      new HashSet<string>(StringComparer.Ordinal), null),
    (typeof(Vms.Analytics.VmsAnalyticsService), ServiceKinds.Analytics,
      new HashSet<string>(StringComparer.Ordinal)
      {
        // Node-local ingest from VmsOnvif/VmsAnalytics; the Site never pushes detections to a node.
        "PushOnvifDetections",
        "PushOnvifEvents",
      }, null),
    (typeof(Vms.Logger.LogService), ServiceKinds.Logger,
      new HashSet<string>(StringComparer.Ordinal), null),
    (typeof(Vms.Control.CameraControlService), ServiceKinds.Media,
      new HashSet<string>(StringComparer.Ordinal)
      {
        // Served by the bespoke SiteLinkMediaGateway because the Node resolves the clip path itself.
        "GetArchiveFrameJpeg",
      }, null),
    (typeof(Vms.Integration.DeviceIntegration), ServiceKinds.Integration,
      new HashSet<string>(StringComparer.Ordinal), null),
    (typeof(Vms.Live.LiveSessionService), ServiceKinds.Live,
      new HashSet<string>(StringComparer.Ordinal), null),
  ];

  public static IReadOnlyList<LinkMethodSpec> All { get; } = BuildAll();

  private static readonly IReadOnlyDictionary<string, LinkMethodSpec> ByPath =
    All.ToDictionary(spec => spec.Path, StringComparer.Ordinal);

  private static readonly IReadOnlyDictionary<string, IReadOnlyList<LinkMethodSpec>> ByService =
    All.GroupBy(spec => ServiceNameOf(spec.Method))
      .ToDictionary(group => group.Key, group => (IReadOnlyList<LinkMethodSpec>)group.ToList(), StringComparer.Ordinal);

  public static bool TryGet(string? path, out LinkMethodSpec spec)
  {
    if (path is not null && ByPath.TryGetValue(path, out var found))
    {
      spec = found;
      return true;
    }
    spec = null!;
    return false;
  }

  public static LinkMethodSpec RequireSpec(string path) =>
    TryGet(path, out var spec)
      ? spec
      : throw new InvalidOperationException($"link method '{path}' is not in the catalog");

  public static bool TryGetRoute(string? path, out LinkRoute route)
  {
    if (TryGet(path, out var spec))
    {
      route = new LinkRoute(spec.Path, spec.ServiceKind);
      return true;
    }
    route = null!;
    return false;
  }

  public static IReadOnlyList<(string ServiceName, IReadOnlyList<LinkMethodSpec> Specs)> ServiceGroups =>
    ByService.Select(pair => (pair.Key, pair.Value)).ToList();

  private static IReadOnlyList<LinkMethodSpec> BuildAll()
  {
    var result = new List<LinkMethodSpec>();
    foreach (var (marker, serviceKind, excluded, included) in Services)
    {
      foreach (var field in marker.GetFields(MethodFieldFlags))
      {
        if (!field.Name.StartsWith("__Method_", StringComparison.Ordinal) || field.IsStatic == false)
          continue;
        var methodName = field.Name["__Method_".Length..];
        if (excluded.Contains(methodName))
          continue;
        if (included is not null && !included.Contains(methodName))
          continue;
        if (included is not null && !included.Contains(methodName))
          continue;
        var method = field.GetValue(null)
          ?? throw new InvalidOperationException($"generated method '{field.Name}' is null");
        var methodType = (MethodType)method.GetType()
          .GetProperty("Type", BindingFlags.Public | BindingFlags.Instance)!.GetValue(method)!;
        var serviceName = (string)method.GetType()
          .GetProperty("ServiceName", BindingFlags.Public | BindingFlags.Instance)!.GetValue(method)!;
        if (methodType is not (MethodType.Unary or MethodType.ServerStreaming))
          throw new InvalidOperationException(
            $"link method '{serviceName}/{methodName}' has unsupported kind {methodType}");
        var typeArgs = method.GetType().GetGenericArguments();
        result.Add(new LinkMethodSpec(
          $"/{serviceName}/{methodName}",
          serviceKind,
          marker,
          method,
          typeArgs[0],
          typeArgs[1],
          methodType));
      }
    }
    return result;
  }

  private static string ServiceNameOf(object method) =>
    (string)method.GetType().GetProperty("ServiceName", BindingFlags.Public | BindingFlags.Instance)!
      .GetValue(method)!;
}
