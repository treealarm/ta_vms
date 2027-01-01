using Dapr.Client;
using Grpc.Core;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using web_srv.Authentication;
using Vms.Control;
using Vms.Fs;
using web_srv.Types.Dto;
using web_srv.Types.Recording;
using RecordingMode = Vms.Cfg.RecordingMode;
using web_srv.Authorization;

namespace web_srv;

[ApiController]
[Route("api/[controller]")]
public class LiveController(
  ICameraManager _manager,
  ServerPairRegistry _registry,
  IRightsService _access,
  OnvifRouter _onvifRouter,
  VmsCfg.DeploymentProfile? profile = null
  ) : ControllerBase
{
  private readonly VmsCfg.DeploymentProfile _profile =
    profile ?? VmsCfg.DeploymentProfile.FromEnvironment();

  private static readonly TimeSpan MediaCallTimeout    = TimeSpan.FromSeconds(5);
  private static readonly TimeSpan MediaCallBestEffort = TimeSpan.FromSeconds(1);
  // Retention status is decoration on the camera card, and it is read on the per-card poll that
  // runs every five seconds. It goes to VmsFs, which is busiest exactly when it matters — a camera
  // that is recording — and it used to be the one call here with no deadline at all: the poll then
  // sat open for as long as VmsFs took, holding one browser connection each, until the six a
  // browser allows per origin were gone and the page stopped issuing requests altogether. Set
  // below the poll interval on purpose, so a slow answer is dropped rather than left to overlap
  // the next poll.
  private static readonly TimeSpan RetentionCallTimeout = TimeSpan.FromSeconds(3);

  private CameraControlService.CameraControlServiceClient GetMediaClient(string? serverId) =>
    _registry.GetMediaClient(serverId);

  private static CallOptions MediaCallOptions(CancellationToken ct) =>
    new(deadline: DateTime.UtcNow.Add(MediaCallTimeout), cancellationToken: ct);

  private static CallOptions BestEffortCallOptions(CancellationToken ct) =>
    new(deadline: DateTime.UtcNow.Add(MediaCallBestEffort), cancellationToken: ct);

  private static CallOptions RetentionCallOptions(CancellationToken ct) =>
    new(deadline: DateTime.UtcNow.Add(RetentionCallTimeout), cancellationToken: ct);

  private static string MediaServerError(RpcException ex) => ex.StatusCode switch
  {
    Grpc.Core.StatusCode.DeadlineExceeded => "Media server did not respond within timeout (is it running?)",
    Grpc.Core.StatusCode.Unavailable      => "Media server is unavailable",
    _                                     => string.IsNullOrWhiteSpace(ex.Status.Detail)
                                              ? $"Media server error: {ex.StatusCode}"
                                              : $"Media server error: {ex.Status.Detail}"
  };

  private static IReadOnlyList<CameraState> ToControlStates(
    CameraSetupDto request, ulong requiredGeneration)
  {
    var streams = request.Streams;
    if (streams == null || streams.Count == 0)
    {
      // Legacy single-stream path
      return [new CameraState
      {
        CameraId = request.CameraId,
        WebRtc   = request.WebRtc,
        AssignmentRevision = request.AssignmentRevision,
        RequiredGeneration = requiredGeneration,
      }];
    }

    var states = new List<CameraState>(streams.Count);
    foreach (var stream in streams)
    {
      var profile = stream.OverrideProfile ?? stream.RecordingProfile;
      var recordingMode = RecordingModeProto.ToProto(RecordingRules.Effective(
        request.ScheduleActive,
        stream.Recordable,
        stream.OverrideProfile is null ? null : RecordingRules.Parse(stream.OverrideProfile.Mode),
        stream.RecordingProfile is null ? null : RecordingRules.Parse(stream.RecordingProfile.Mode)));

      var state = new CameraState
      {
        CameraId      = request.CameraId,
        StreamName    = stream.StreamName,
        WebRtc        = stream.WebRtc,
        RecordingMode = recordingMode,
        AssignmentRevision = request.AssignmentRevision,
        RequiredGeneration = requiredGeneration,
      };

      if (recordingMode == RecordingMode.RecordingPrealarm && profile != null)
        state.SegmentSeconds = profile.SegmentSeconds > 0 ? profile.SegmentSeconds : 5u;

      states.Add(state);
    }
    return states;
  }

  [HttpPost("cameras")]
  [Authorize(Policy = AuthPolicies.AdminOnly)]
  public async Task<IActionResult> AddCamera([FromBody] CameraSetupDto request, CancellationToken ct)
  {
    if (string.IsNullOrWhiteSpace(request.ServerId))
    {
      return BadRequest("serverId must not be empty");
    }

    var normalized = CameraManager.Normalize(request);

    // Config is the source of truth — save first.
    try
    {
      await _manager.Add(normalized, ct);
    }
    catch (RpcException ex)
    {
      return Ok(new ApiResponse(false, $"Config service error: {MediaServerError(ex)}"));
    }

    // Camera config is delivered to video_srv via pub/sub (config_subscriber).
    // No need for a direct SetCameraState call here — config_subscriber handles it.

    return Ok(new ApiResponse(true, "ok"));
  }

  [HttpPut("cameras/{cameraId}/parent")]
  [Authorize(Policy = AuthPolicies.AdminOnly)]
  public async Task<IActionResult> ChangeCameraParent(
    string cameraId,
    [FromBody] CameraSetupDto request,
    CancellationToken ct)
  {
    if (cameraId != request.CameraId)
    {
      return BadRequest("cameraId in route and body must match");
    }

    if (string.IsNullOrWhiteSpace(request.ServerId))
    {
      return BadRequest("serverId must not be empty");
    }

    var current = await _manager.Get(cameraId);
    if (current is null)
    {
      return NotFound();
    }

    var normalized = CameraManager.Normalize(request);

    if (!_profile.NewSiteProfile)
    {
      // Shared-configuration contour (dev without TAVMS_ROLE, legacy standalone): until 47i the
      // server change is an ordinary camera update and the old media server is asked to remove
      // the camera best-effort, exactly as before the fenced Site move existed.
      try
      {
        await _manager.Add(normalized, ct);
      }
      catch (RpcException ex)
      {
        return Ok(new ApiResponse(false, $"Config service error: {MediaServerError(ex)}"));
      }

      var oldServerId = current.ServerId;
      if (!string.IsNullOrWhiteSpace(oldServerId) && oldServerId != normalized.ServerId)
      {
        try
        {
          await GetMediaClient(oldServerId).RemoveCameraAsync(
            new SourceRequest { SourceId = cameraId }, BestEffortCallOptions(ct));
        }
        catch (RpcException) { /* best-effort */ }
      }

      return Ok(new ApiResponse(true, "ok"));
    }

    try
    {
      if (string.Equals(current.ServerId, normalized.ServerId, StringComparison.Ordinal))
      {
        await _manager.SetSetup(normalized, ct);
        return Ok(new ApiResponse(true, "ok"));
      }

      // Non-server fields are saved first on the current node; the node switch itself is a Site
      // move operation that stops the old node, waits for durable confirmations and only then
      // allows the new owner. The old media server is not commanded directly: the old node's
      // configuration slice fences the camera and its executors report the stop.
      await _manager.SetSetup(normalized with { ServerId = current.ServerId }, ct);
      var move = await _manager.BeginCameraMove(cameraId, normalized.ServerId!, ct);
      return Ok(new ApiResponse(true, $"{move.MoveId} {move.Phase}"));
    }
    catch (RpcException ex)
    {
      return Ok(new ApiResponse(false, $"Config service error: {MediaServerError(ex)}"));
    }
  }

  [HttpGet("cameras/{cameraId}/move")]
  [Authorize(Policy = AuthPolicies.AdminOnly)]
  public async Task<IActionResult> GetCameraMove(string cameraId, CancellationToken ct)
  {
    try
    {
      var move = await _manager.GetCameraMove(cameraId, ct);
      return move is null ? NotFound() : Ok(move);
    }
    catch (RpcException ex)
    {
      return Ok(new ApiResponse(false, MediaServerError(ex)));
    }
  }

  [HttpPost("camera-moves/{moveId}/cancel")]
  [Authorize(Policy = AuthPolicies.AdminOnly)]
  public async Task<IActionResult> CancelCameraMove(string moveId, CancellationToken ct)
  {
    try
    {
      return Ok(await _manager.CancelCameraMove(moveId, ct));
    }
    catch (RpcException ex)
    {
      return Ok(new ApiResponse(false, MediaServerError(ex)));
    }
  }

  [HttpDelete("cameras/{cameraId}")]
  [Authorize(Policy = AuthPolicies.AdminOnly)]
  public async Task<IActionResult> RemoveCamera(string cameraId, CancellationToken ct)
  {
    var current = await _manager.Get(cameraId);
    if (string.IsNullOrWhiteSpace(current?.ServerId))
    {
      return NotFound();
    }

    Vms.Control.OperationStatus response;
    try
    {
      response = await GetMediaClient(current.ServerId).RemoveCameraAsync(
        new SourceRequest { SourceId = cameraId }, MediaCallOptions(ct));
    }
    catch (RpcException ex)
    {
      return Ok(new ApiResponse(false, MediaServerError(ex)));
    }

    if (response.Success)
      await _manager.Remove(cameraId, ct);

    return Ok(ApiResponseMapper.ToApiResponse(response));
  }

  [HttpGet("servers")]
  [Authorize(Policy = AuthPolicies.AdminOnly)]
  public async Task<IActionResult> ListServers(CancellationToken ct)
  {
    return Ok(await _manager.ListServers());
  }

  [HttpGet("cameras")]
  [RequiresRight(RightActions.ViewLive, Source = RightSource.Action)]
  public async Task<IActionResult> ListCameras(CancellationToken ct)
  {
    var cameras = await _manager.List(ct);
    var analyticsCams = await _manager.AnalyticsEnabledCameraIds(ct);

    // Filtered here rather than in the client: this list is what every operator surface builds on
    // (monitor grids, camera pickers), so cameras the caller may not view must never leave the
    // server in the first place.
    var scope = await _access.ScopeAsync(User, RightActions.ViewLive, ct);

    var enriched = scope.Filter(cameras, c => c.CameraId).Select(c => c with
    {
      Streams = WithWhepUrls(c.CameraId, c.Streams),
      CvWatchEnabled = analyticsCams.Contains(c.CameraId),
    }).ToList();

    return Ok(enriched);
  }

  /// <summary>
  /// Which of these cameras are currently configured to stream their own object boxes, so the
  /// monitor knows whether to light the "show boxes" button on each live slot.
  /// </summary>
  /// <remarks>
  /// Batched rather than one call per slot: a 16-slot grid would otherwise open 16 requests on
  /// mount. Answers come from VmsOnvif's cache — a camera it has not probed yet is simply missing
  /// from the map (not reported false), and the client asks again once the probe lands. Lives here
  /// rather than on OnvifController because that one is admin-only and operators are not admins.
  /// </remarks>
  // The action scopes the answer itself (it filters the requested ids through ScopeAsync below),
  // which is what RightSource.Action declares. Without an attribute the global RightsFilter
  // fails closed and answers 403 to everything — see its own comment.
  [RequiresRight(RightActions.ViewLive, Source = RightSource.Action)]
  [HttpPost("onvif-bbox-capable")]
  public async Task<IActionResult> OnvifBboxCapable(
    [FromBody] OnvifBboxCapableBody body, CancellationToken ct)
  {
    var scope = await _access.ScopeAsync(User, RightActions.ViewLive, ct);
    var cameraIds = scope.Filter(body.CameraIds ?? [], id => id).Distinct().ToList();
    if (cameraIds.Count == 0)
      return Ok(new Dictionary<string, bool>());

    // The batching itself lives on OnvifRouter: the camera's Guard tab needs the same answer, and
    // two copies of "one call per node" would drift.
    return Ok(await _onvifRouter.GetBboxCapableAsync(cameraIds, ct));
  }

  private static IReadOnlyList<CameraStreamDto> WithWhepUrls(string cameraId, IReadOnlyList<CameraStreamDto> streams) =>
    streams.Select(s => s.WebRtc
      ? s with { WhepUrl = $"/api/live/whep/offer/{cameraId}/{s.StreamName}" }
      : s).ToList();

  // Writes the whole camera setup (streams, profiles, WebRTC flag) and pushes it to the media
  // server — camera configuration, so admin-only. Operators arm cameras through
  // PUT /api/cameras/{id}/state, which is gated on the Control permission instead.
  [HttpPost("cameras/state")]
  [Authorize(Policy = AuthPolicies.AdminOnly)]
  public async Task<IActionResult> SetCameraState([FromBody] CameraSetupDto state, CancellationToken ct)
  {
    var curState = await _manager.Get(state.CameraId);
    if (curState != null && state.OnvifConn == null)
    {
      state.OnvifConn = curState.OnvifConn;
    }

    var targetServerId = state.ServerId ?? curState?.ServerId;
    if (string.IsNullOrWhiteSpace(targetServerId))
    {
      return NotFound();
    }

    // ScheduleActive is server-side truth (VmsCfg recomputes it from the wall clock), so take it
    // from the stored camera rather than from the request body — otherwise saving a camera inside
    // an open schedule window would push "off" to the media server. An omitted MediaMTX override
    // is also preserved here instead of clearing the stored explicit choice.
    var normalized = CameraManager.Normalize(
      state with
      {
        ServerId = targetServerId,
        AssignmentRevision = curState?.AssignmentRevision ?? state.AssignmentRevision,
        ScheduleActive = curState?.ScheduleActive ?? false,
        MediaMtxServerId = state.MediaMtxServerId ?? curState?.MediaMtxServerId,
      });

    // Config is the source of truth — save first.
    await _manager.SetSetup(normalized, ct);

    // The command depends on the configuration generation written above; a Node may execute it
    // only once its local media server confirmed that generation.
    ulong requiredGeneration = 0;
    try
    {
      requiredGeneration = await _manager.GetNodeConfigGeneration(targetServerId, ct);
    }
    catch (RpcException ex)
    {
      Console.Error.WriteLine(
        $"LiveController: GetNodeConfigGeneration failed for server '{targetServerId}': {ex.Status.Detail}");
    }

    // Push recording state + WebRTC flag directly to video_srv (best-effort fast path).
    // Config (rtsp_url, push URL, credentials) is not sent here — config_subscriber handles
    // that via pub/sub. Only state (recording policy + web_rtc) is set here for immediacy.
    Vms.Control.OperationStatus lastResponse = new() { Success = true, Message = "ok" };
    try
    {
      var stateClient = GetMediaClient(targetServerId);
      foreach (var controlState in ToControlStates(normalized, requiredGeneration))
      {
        lastResponse = await stateClient.SetCameraStateAsync(controlState, BestEffortCallOptions(ct));
        if (!lastResponse.Success) break;
      }
    }
    catch (RpcException ex)
    {
      return Ok(new ApiResponse(true, $"Saved, but media server error: {MediaServerError(ex)}"));
    }

    return Ok(ApiResponseMapper.ToApiResponse(lastResponse));
  }

  /// <summary>
  /// Whether this camera can record, asked of the file service that would have to do the writing.
  /// The UI calls it before switching continuous recording on, so a camera with no storage — or
  /// one whose disk is out of service — says so at the moment the operator asks for it, instead
  /// of accepting the click and recording nothing.
  /// </summary>
  [HttpGet("cameras/{cameraId}/recording-readiness")]
  [RequiresRight(RightActions.ViewLive)]
  public async Task<IActionResult> RecordingReadiness(string cameraId, CancellationToken ct)
  {
    var camera = await _manager.Get(cameraId);
    if (camera is null)
      return NotFound();

    var fsClient = _registry.GetFsClient(camera.ServerId ?? string.Empty);
    var resp = await fsClient.CheckRecordingReadinessAsync(
      new Vms.Fs.RecordingReadinessRequest { CameraId = cameraId }, cancellationToken: ct);

    return Ok(new RecordingReadinessDto(resp.Ready, resp.Reason, resp.StorageId, resp.Detail));
  }

  [HttpGet("cameras/{cameraId}/state")]
  [RequiresRight(RightActions.ViewLive)]
  public async Task<IActionResult> GetCameraState(string cameraId, CancellationToken ct)
  {
    var camera = await _manager.Get(cameraId);
    if (camera is null)
    {
      return NotFound();
    }

    var normalized = CameraManager.Normalize(camera);
    normalized = normalized with
    {
      Streams = WithWhepUrls(normalized.CameraId, normalized.Streams),
      // The monitor renders cameras from this per-camera state poll (not the /cameras list), so the
      // bbox-overlay gate flag has to be set here too — preserved through the `with` copies below.
      CvWatchEnabled = await _manager.HasEnabledAnalyticsWatch(cameraId, ct),
      Armed = await _manager.GetArmed(cameraId, ct),
    };

    // Ensure WebRTC push is active for all webrtc-enabled streams (best-effort).
    // Disabled cameras/streams must not be (re)started here — config_subscriber already
    // tore down their video_srv pipeline, and polling this endpoint should not undo that.
    var webRtcStreams = !normalized.Enabled
      ? []
      : normalized.Streams
        .Where(s => s.WebRtc && s.Disabled != true && !string.IsNullOrWhiteSpace(s.StreamName))
        .ToList();

    if (webRtcStreams.Count > 0 && !string.IsNullOrWhiteSpace(normalized.ServerId))
    {
      try
      {
        var mediaClient = GetMediaClient(normalized.ServerId);
        foreach (var stream in webRtcStreams)
        {
          await mediaClient.EnsureWebRtcStreamingAsync(
            new EnsureWebRtcStreamingRequest { CameraId = cameraId, StreamName = stream.StreamName },
            BestEffortCallOptions(ct));
        }
      }
      catch (RpcException) { /* best-effort: don't fail state query if media server is unavailable */ }
    }

    if (string.Equals(normalized.RecordingMode, "off", StringComparison.OrdinalIgnoreCase))
    {
      return Ok(normalized with { ActiveRetentionWindow = false, AllStreamsRetained = false, RetainedStreams = [] });
    }

    try
    {
      var fsClient = _registry.GetFsClient(normalized.ServerId);
      var retention = await fsClient.GetCameraRetentionStatusAsync(
        new GetCameraRetentionStatusRequest { CameraId = cameraId },
        RetentionCallOptions(ct));
      return Ok(normalized with
      {
        ActiveRetentionWindow = retention.ActiveRetentionWindow,
        AllStreamsRetained = retention.AllStreamsRetained,
        RetainedStreams = retention.RetainedStreams.ToList(),
      });
    }
    catch (RpcException)
    {
      return Ok(normalized with { ActiveRetentionWindow = false, AllStreamsRetained = false, RetainedStreams = [] });
    }
  }
}

public record OnvifBboxCapableBody(List<string>? CameraIds);

/// <summary>Why a camera cannot record, in a key the UI translates rather than a sentence.</summary>
public record RecordingReadinessDto(bool Ready, string Reason, string StorageId, string Detail);
