using Grpc.Core;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Vms.Map;
using VmsCfg;
using web_srv.Authentication;
using web_srv.Authorization;
using web_srv.Types.Dto;

namespace web_srv;

/// <summary>Spaces and their landmarks: the worlds cameras are placed in.</summary>
/// <remarks>
/// Reading the spaces is open to every signed-in user, because the operator's map is drawn on them;
/// a space is not a camera and shows no video. Landmarks exist only to calibrate cameras, so they
/// are an administrator's business throughout.
/// </remarks>
[ApiController]
[Route("api/spatial")]
public class SpatialController(MapService.MapServiceClient _map) : ControllerBase
{
  private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

  private static CallOptions Options(CancellationToken ct) =>
    new(deadline: DateTime.UtcNow.Add(Timeout), cancellationToken: ct);

  [HttpGet("spaces")]
  [Authorize(Policy = AuthPolicies.Authenticated)]
  [NoRights("Spaces are the map itself, not a camera; placements are filtered on their own endpoint")]
  public async Task<ActionResult<IReadOnlyList<SpaceDto>>> ListSpaces(CancellationToken ct)
  {
    var response = await _map.ListSpacesAsync(new Google.Protobuf.WellKnownTypes.Empty(), Options(ct));
    return response.Spaces.Select(SpatialMapper.ToDto).ToList();
  }

  [HttpPut("spaces")]
  [Authorize(Policy = AuthPolicies.AdminOnly)]
  public async Task<ActionResult<SpaceDto>> UpsertSpace([FromBody] SpaceDto dto, CancellationToken ct) =>
    SpatialMapper.ToDto(await _map.UpsertSpaceAsync(SpatialMapper.ToProto(dto), Options(ct)));

  [HttpDelete("spaces/{spaceId}")]
  [Authorize(Policy = AuthPolicies.AdminOnly)]
  public async Task<IActionResult> RemoveSpace(string spaceId, CancellationToken ct) =>
    Result(await _map.RemoveSpaceAsync(new SpaceRequest { SpaceId = spaceId }, Options(ct)));

  [HttpGet("spaces/{spaceId}/landmarks")]
  [Authorize(Policy = AuthPolicies.AdminOnly)]
  public async Task<ActionResult<IReadOnlyList<LandmarkDto>>> ListLandmarks(string spaceId, CancellationToken ct)
  {
    var response = await _map.ListLandmarksAsync(new SpaceRequest { SpaceId = spaceId }, Options(ct));
    return response.Landmarks.Select(SpatialMapper.ToDto).ToList();
  }

  [HttpPut("landmarks")]
  [Authorize(Policy = AuthPolicies.AdminOnly)]
  public async Task<ActionResult<LandmarkDto>> UpsertLandmark([FromBody] LandmarkDto dto, CancellationToken ct) =>
    SpatialMapper.ToDto(await _map.UpsertLandmarkAsync(SpatialMapper.ToProto(dto), Options(ct)));

  [HttpDelete("landmarks/{landmarkId}")]
  [Authorize(Policy = AuthPolicies.AdminOnly)]
  public async Task<IActionResult> RemoveLandmark(string landmarkId, CancellationToken ct) =>
    Result(await _map.RemoveLandmarkAsync(new LandmarkRequest { LandmarkId = landmarkId }, Options(ct)));

  /// Same body as RpcExceptionFilter produces, so the client reads one error shape.
  internal static IActionResult Result(OperationStatus status) =>
    status.Success ? new OkResult() : new BadRequestObjectResult(new { error = status.Message });
}

/// <summary>Where devices are drawn, in every space.</summary>
/// <remarks>
/// The list is filtered by the caller's rights: a camera by its live-view grant, the way the camera
/// list is; another kind by the view grant on its canonical node. Placing a device is configuration
/// and belongs to administrators.
/// </remarks>
[ApiController]
[Route("api/spatial/placements")]
public class DevicePlacementController(
  MapService.MapServiceClient _map,
  IRightsService _access) : ControllerBase
{
  private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

  private static CallOptions Options(CancellationToken ct) =>
    new(deadline: DateTime.UtcNow.Add(Timeout), cancellationToken: ct);

  [HttpGet]
  [RequiresRight(RightActions.ViewLive, Source = RightSource.Action)]
  public async Task<ActionResult<IReadOnlyList<DevicePlacementDto>>> List(CancellationToken ct)
  {
    var response = await _map.ListDevicePlacementsAsync(new Google.Protobuf.WellKnownTypes.Empty(), Options(ct));
    var live = await _access.ScopeAsync(User, RightActions.ViewLive, ct);
    var view = await _access.ScopeAsync(User, RightActions.View, ct);
    var visible = response.Placements.Where(placement =>
      string.Equals(placement.Kind, DeviceKinds.Camera, StringComparison.Ordinal)
        ? live.Contains(placement.DeviceId)
        : view.Contains(placement.DeviceNodeId));
    return visible.Select(SpatialMapper.ToDto).ToList();
  }

  [HttpPut("{deviceId}/{spaceId}")]
  [Authorize(Policy = AuthPolicies.AdminOnly)]
  public async Task<IActionResult> Upsert(string deviceId, string spaceId, [FromBody] DevicePlacementDto dto, CancellationToken ct) =>
    SpatialController.Result(await _map.UpsertDevicePlacementAsync(SpatialMapper.ToProto(deviceId, spaceId, dto), Options(ct)));

  [HttpDelete("{deviceId}/{spaceId}")]
  [Authorize(Policy = AuthPolicies.AdminOnly)]
  public async Task<IActionResult> Remove(string deviceId, string spaceId, CancellationToken ct) =>
    SpatialController.Result(await _map.RemoveDevicePlacementAsync(
      new DevicePlacementRequest { DeviceId = deviceId, SpaceId = spaceId }, Options(ct)));
}
