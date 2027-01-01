using Grpc.Core;
using Microsoft.AspNetCore.Mvc;
using Vms.Control;
using web_srv.Authorization;
using web_srv.Types.Dto;

namespace web_srv;

/// <summary>
/// Authenticated WHEP gateway for live video — see <see cref="WhepProxyService"/> for the actual
/// proxying logic. Browsers never address MediaMTX directly, and the path they send names only
/// `(camera_id, stream_name)`: rights are checked by the camera first, then the physical MediaMTX
/// path is built by the owner side.
/// </summary>
[ApiController]
[Route("api/live/whep")]
public class WhepController(
  WhepProxyService _proxy,
  IRightsService _access,
  ICameraManager _cameras,
  ServerPairRegistry _registry) : ControllerBase
{
  private static readonly TimeSpan EnsureTimeout = TimeSpan.FromSeconds(2);

  private string Owner => User.Identity?.Name ?? string.Empty;

  [RequiresRight(RightActions.ViewLive, Source = RightSource.Action)]
  [HttpPost("offer/{cameraId}/{streamName}")]
  public async Task<IActionResult> CreateOffer(string cameraId, string streamName, CancellationToken ct)
  {
    if (string.IsNullOrWhiteSpace(cameraId) || string.IsNullOrWhiteSpace(streamName))
      return BadRequest("camera id and stream name are required");

    if (!await _access.IsAllowedAsync(User, cameraId, RightActions.ViewLive, ct))
      return StatusCode(StatusCodes.Status403Forbidden);

    await EnsurePushAsync(cameraId, streamName, ct);

    var result = await _proxy.CreateOfferAsync(cameraId, streamName, Request.Body, Owner, ct);
    return await result.WriteTo(this, "/api/live/whep/session/", ct);
  }

  /// <summary>
  /// Renews an open session. Rights are read fresh (no possibly stale cache) and the camera's
  /// current assignment is checked before the owner Node extends the lease; a denial closes the
  /// exact session at its stored source. Browser renews every 30 s; a lease that stops renewing is
  /// closed by the Node no later than 60 s after its last check.
  /// </summary>
  [NoRights("renews the caller's own WHEP session, identified by an opaque token")]
  [HttpPost("session/{token}/renew")]
  public async Task<IActionResult> RenewSession(string token, CancellationToken ct)
  {
    if (!_proxy.TryOpenOwnedSession(token, Owner, out var session))
      return BadRequest("invalid session token");

    if (!await _access.IsAllowedFreshAsync(User, session.CameraId, RightActions.ViewLive, ct))
    {
      await _proxy.CloseOpenedSessionAsync(session, ct);
      return StatusCode(StatusCodes.Status403Forbidden);
    }

    CameraSetupDto? camera;
    try
    {
      camera = await _cameras.Get(session.CameraId, ct);
    }
    catch (RpcException ex)
    {
      // Cannot verify current assignment: refuse renewal without touching the session; the Node
      // lease will expire within 60 s if the condition persists.
      return StatusCode(StatusCodes.Status503ServiceUnavailable,
        $"camera configuration is unavailable: {ex.Status.Detail}");
    }
    var stream = camera?.Streams.FirstOrDefault(s =>
      string.Equals(s.StreamName, session.StreamName, StringComparison.Ordinal));
    var assignmentChanged =
      camera is null ||
      !string.Equals(camera.ServerId, session.OwnerServerId, StringComparison.Ordinal) ||
      camera.AssignmentRevision != session.AssignmentRevision ||
      !string.Equals(camera.EffectiveMediaMtxServerId, session.MediaMtxServerId, StringComparison.Ordinal) ||
      stream is null ||
      !stream.WebRtc ||
      stream.Disabled == true;
    if (assignmentChanged)
    {
      await _proxy.CloseOpenedSessionAsync(session, ct);
      return StatusCode(StatusCodes.Status409Conflict,
        "camera assignment or stream changed; the live session was closed");
    }

    var result = await _proxy.RenewSessionAsync(session, ct);
    return result.Outcome switch
    {
      WhepRenewOutcome.Renewed => Ok(new { leaseSeconds = result.LeaseSeconds }),
      WhepRenewOutcome.AssignmentChanged => StatusCode(StatusCodes.Status409Conflict, result.Detail ?? "assignment changed"),
      WhepRenewOutcome.Closed => StatusCode(StatusCodes.Status410Gone, result.Detail ?? "session closed"),
      _ => StatusCode(StatusCodes.Status503ServiceUnavailable, result.Detail ?? "live session renewal is unavailable"),
    };
  }

  private async Task EnsurePushAsync(string cameraId, string streamName, CancellationToken ct)
  {
    try
    {
      var camera = await _cameras.Get(cameraId, ct);
      if (camera is null ||
          string.IsNullOrWhiteSpace(camera.ServerId) ||
          string.IsNullOrWhiteSpace(camera.EffectiveMediaMtxServerId))
        return;
      var stream = camera.Streams.FirstOrDefault(s =>
        string.Equals(s.StreamName, streamName, StringComparison.Ordinal));
      if (stream is null || !stream.WebRtc || stream.Disabled == true)
        return;

      var client = _registry.GetMediaClient(camera.ServerId);
      var options = new CallOptions(
        deadline: DateTime.UtcNow.Add(EnsureTimeout), cancellationToken: ct);
      await client.EnsureWebRtcStreamingAsync(
        new EnsureWebRtcStreamingRequest { CameraId = cameraId, StreamName = streamName }, options);
    }
    catch (RpcException) { /* best-effort */ }
    catch (OperationCanceledException) { /* client went away mid-offer */ }
  }

  [NoRights("closes the caller's own WHEP session, identified by an opaque token")]
  [HttpDelete("session/{token}")]
  public async Task<IActionResult> DeleteSession(string token, CancellationToken ct)
  {
    var result = await _proxy.DeleteSessionAsync(token, Owner, ct);
    return result.ToActionResult(this);
  }
}
