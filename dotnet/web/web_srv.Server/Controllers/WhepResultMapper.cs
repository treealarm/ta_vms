using Microsoft.AspNetCore.Mvc;

namespace web_srv;

internal static class WhepResultMapper
{
  public static async Task<IActionResult> WriteTo(
    this WhepOfferResult result, ControllerBase controller, string sessionRouteBase, CancellationToken ct)
  {
    switch (result.Outcome)
    {
      case WhepProxyOutcome.InvalidPath:
        return controller.BadRequest(result.Detail ?? "camera id and stream name are required");
      case WhepProxyOutcome.CameraNotFound:
        return controller.NotFound("camera not found");
      case WhepProxyOutcome.StreamNotFound:
        return controller.NotFound(result.Detail ?? "stream not found");
      case WhepProxyOutcome.NoAssignment:
        return controller.NotFound(result.Detail ?? "No MediaMTX destination configured for this camera");
      case WhepProxyOutcome.StaleAssignment:
        return controller.StatusCode(StatusCodes.Status409Conflict,
          result.Detail ?? "camera assignment changed; retry the offer");
      case WhepProxyOutcome.BindingRejected:
        return controller.StatusCode(StatusCodes.Status502BadGateway,
          result.Detail ?? "MediaMTX session binding was rejected");
      case WhepProxyOutcome.MediaMtxUnavailable:
        return controller.StatusCode(StatusCodes.Status502BadGateway,
          result.Detail ?? "MediaMTX is unavailable");
      case WhepProxyOutcome.MediaMtxStreamNotReady:
        controller.Response.Headers.RetryAfter = "1";
        return controller.StatusCode(StatusCodes.Status503ServiceUnavailable,
          result.Detail ?? "stream is still starting, retry");
    }

    if (result.SessionToken is { } token)
      controller.Response.Headers.Location = $"{sessionRouteBase}{token}";

    controller.Response.StatusCode = result.StatusCode;
    controller.Response.ContentType = result.ContentType;
    await controller.Response.Body.WriteAsync(result.Body!, ct);
    return new EmptyResult();
  }

  public static IActionResult ToActionResult(this WhepDeleteResult result, ControllerBase controller) => result.Outcome switch
  {
    WhepProxyOutcome.InvalidToken => controller.BadRequest("invalid session token"),
    WhepProxyOutcome.Success => controller.StatusCode(StatusCodes.Status204NoContent),
    WhepProxyOutcome.CloseUnconfirmed =>
      controller.StatusCode(StatusCodes.Status502BadGateway,
        result.Detail ?? "session close is unconfirmed and will be retried"),
    _ => controller.StatusCode(StatusCodes.Status502BadGateway, result.Detail ?? "session could not be closed"),
  };
}
