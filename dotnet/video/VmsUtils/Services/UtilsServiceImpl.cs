using Grpc.Core;
using Vms.Utils;
using VmsLog;

namespace VmsUtils;

public class UtilsServiceImpl(
  MediaMtxServerCache serverCache,
  MediaMtxPathSnapshotCache snapshotCache,
  ILogger<UtilsServiceImpl> logger)
  : UtilsService.UtilsServiceBase
{
  /// <summary>Carries the vms_read Basic credentials MediaMTX's Control API requires.</summary>
  public const string MediaMtxHttpClientName = "mediamtx-api";

  public const string ReasonNoApi = "no_api";
  public const string ReasonExternalServer = "external_server";
  public const string ReasonSharedApiNotIsolated = "shared_server_api_not_isolated";

  public override async Task<GetMediaMtxPathsInfoResponse> GetMediaMtxPathsInfo(
    GetMediaMtxPathsInfoRequest request,
    ServerCallContext context)
  {
    var ct = context.CancellationToken;
    var response = new GetMediaMtxPathsInfoResponse();

    // Resolve every camera's assigned server first, then take one snapshot per distinct usable
    // API endpoint: the caller's paths usually all live on the same MediaMTX.
    var servers = new Dictionary<string, MediaMtxServerRef?>(StringComparer.Ordinal);
    foreach (var pathRef in request.Paths)
    {
      if (servers.ContainsKey(pathRef.CameraId))
        continue;

      try
      {
        var server = await serverCache.GetAsync(pathRef.CameraId, ct);
        servers[pathRef.CameraId] = server is null || string.IsNullOrWhiteSpace(server.Host)
          ? null
          : ToRef(server);
      }
      catch (Exception ex)
      {
        logger.LogWarning(ex, "Resolving the MediaMTX server for camera '{CameraId}' failed", pathRef.CameraId);
        servers[pathRef.CameraId] = null;
      }
    }

    var snapshots =
      new Dictionary<MediaMtxApiTarget, IReadOnlyDictionary<string, MediaMtxPathState>?>();
    foreach (var target in servers.Values.OfType<MediaMtxServerRef>()
               .Select(s => s.Api).OfType<MediaMtxApiTarget>().Distinct())
    {
      snapshots[target] = await snapshotCache.GetAsync(
        target.ApiUrl, target.ReadUser, target.ReadPass, ct);
    }

    foreach (var pathRef in request.Paths)
    {
      var info = new MediaMtxPathInfo
      {
        CameraId   = pathRef.CameraId,
        StreamName = pathRef.StreamName,
      };

      // No server assigned, or resolving it failed: nothing can be said about viewers.
      if (servers[pathRef.CameraId] is not { } server)
      {
        response.Paths.Add(info);
        continue;
      }

      // No usable viewer-count API: no API port, an external server whose admin credentials this
      // Site must not hold, or a server shared between Sites whose /v3/paths/list cannot isolate
      // stores. Reported as a successful answer of a different kind so the caller publishes the
      // allowed WebRTC stream continuously and logs the permanent-push reason.
      if (server.Api is null)
      {
        info.Success = true;
        info.ApiConfigured = false;
        info.ViewerCountUnavailableReason = server.UnavailableReason;
        response.Paths.Add(info);
        continue;
      }

      if (snapshots[server.Api] is not { } paths)
      {
        // API unreachable is "no answer", not "no viewers".
        response.Paths.Add(info);
        continue;
      }

      string physicalPath;
      try
      {
        physicalPath = MediaMtxPaths.PhysicalPath(server.SitePrefix, pathRef.CameraId, pathRef.StreamName);
      }
      catch (ArgumentException)
      {
        response.Paths.Add(info);
        continue;
      }

      info.Success = true;
      info.ApiConfigured = true;
      // A path exists only while something publishes to it or someone waits on it, so one missing
      // from the snapshot means both are true of nobody.
      if (paths.TryGetValue(physicalPath, out var state))
      {
        info.ReadersCount = state.ReadersCount;
        info.HasSource = state.HasSource;
      }

      response.Paths.Add(info);
    }

    return response;
  }

  private static MediaMtxServerRef ToRef(Vms.Cfg.MediaMtxServer server)
  {
    // Only a dedicated, installation-managed server has a usable Control API for this Site. An
    // external server has no admin credentials here, and a shared server's path listing cannot be
    // scoped to this Site (see plan 47g §4). In both cases no request reaches /v3/paths/list.
    if (server.External)
      return new MediaMtxServerRef(server.SitePrefix, ReasonExternalServer, null);
    if (server.SharedAcrossSites)
      return new MediaMtxServerRef(server.SitePrefix, ReasonSharedApiNotIsolated, null);
    if (server.ApiPort <= 0)
      return new MediaMtxServerRef(server.SitePrefix, ReasonNoApi, null);
    return new MediaMtxServerRef(
      server.SitePrefix,
      string.Empty,
      new MediaMtxApiTarget(
        $"http://{server.Host}:{server.ApiPort}",
        server.ReadUser.Trim(),
        server.ReadPass));
  }

  /// <summary>An assigned server and, when usable, the API endpoint for viewer counts.</summary>
  private sealed record MediaMtxServerRef(
    string? SitePrefix, string UnavailableReason, MediaMtxApiTarget? Api);

  private sealed record MediaMtxApiTarget(string ApiUrl, string ReadUser, string ReadPass);
}
