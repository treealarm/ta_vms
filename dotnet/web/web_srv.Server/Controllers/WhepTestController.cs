using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace web_srv;

/// <summary>
/// Dev-only, unauthenticated mirror of <see cref="WhepController"/> for testing the MediaMTX
/// WHEP proxy in isolation (e.g. via the /test/live frontend page) without logging in. Only
/// active when VMS_LIVE_TEST_PLAYER=true; every route 404s otherwise.
/// </summary>
[ApiController]
[Route("api/live/whep-test")]
[AllowAnonymous]
public class WhepTestController(WhepProxyService _proxy) : ControllerBase
{
  private static bool Enabled => Controllers.FrontendConfigController.LiveTestPlayerEnabled;

  [HttpPost("offer/{cameraId}/{streamName}")]
  public async Task<IActionResult> CreateOffer(string cameraId, string streamName, CancellationToken ct)
  {
    if (!Enabled)
      return NotFound();
    var result = await _proxy.CreateOfferAsync(cameraId, streamName, Request.Body, string.Empty, ct);
    return await result.WriteTo(this, "/api/live/whep-test/session/", ct);
  }

  [HttpPost("session/{token}/renew")]
  public async Task<IActionResult> RenewSession(string token, CancellationToken ct)
  {
    if (!Enabled)
      return NotFound();
    if (!_proxy.TryOpenOwnedSession(token, string.Empty, out var session))
      return BadRequest("invalid session token");
    var result = await _proxy.RenewSessionAsync(session, ct);
    return result.Outcome == WhepRenewOutcome.Renewed
      ? Ok(new { leaseSeconds = result.LeaseSeconds })
      : StatusCode(StatusCodes.Status410Gone, result.Detail ?? "session closed");
  }

  [HttpDelete("session/{token}")]
  public async Task<IActionResult> DeleteSession(string token, CancellationToken ct)
  {
    if (!Enabled)
      return NotFound();
    var result = await _proxy.DeleteSessionAsync(token, string.Empty, ct);
    return result.ToActionResult(this);
  }
}
