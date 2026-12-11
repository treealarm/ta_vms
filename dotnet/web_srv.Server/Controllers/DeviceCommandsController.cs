using Grpc.Core;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using web_srv.Authentication;
using web_srv.Authorization;
using web_srv.Types.Dto;
using MapProto = Vms.Map;

namespace web_srv.Controllers;

// A command a device's manifest declares. Authentication is web_srv's; the right and every other
// check are VmsMap's, on the device's canonical node. The command is addressed by device id, like
// the rest of the registry — the browser never computes the hashed node id.
[ApiController]
[Route("api/devices/{id}/commands")]
[Authorize(Policy = AuthPolicies.Authenticated)]
[NoRights("the command's control right is checked by VmsMap on the device node")]
public class DeviceCommandsController(MapProto.MapService.MapServiceClient map) : ControllerBase
{
  // The descriptor allows up to 300 s; the RPC deadline leaves room for the adapter's own timeout
  // and the transport margin. 300 < 305 < 320, so a timeout arrives as a status, not as a cut
  // connection.
  private static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(320);

  [HttpPost("{commandId}")]
  public async Task<IActionResult> Execute(
    string id,
    string commandId,
    [FromBody] DeviceCommandRequest request,
    CancellationToken ct)
  {
    var command = new MapProto.ExecuteDeviceCommandRequest
    {
      DeviceId = id,
      CommandId = commandId,
      // Every attempt carries an id so the adapter can recognise a retry. The browser normally
      // supplies one; a caller that omits it still gets a safe command.
      RequestId = string.IsNullOrWhiteSpace(request.RequestId)
        ? Guid.NewGuid().ToString()
        : request.RequestId,
      Caller = User.ToMapCaller(),
    };
    if (request.Params is not null)
      command.Params = StructJson.ToStruct(request.Params);

    var response = await map.ExecuteDeviceCommandAsync(
      command,
      new CallOptions(
        deadline: DateTime.UtcNow.Add(CommandTimeout), cancellationToken: ct));

    return Ok(new DeviceCommandResultDto
    {
      Accepted = response.Accepted,
      Result = response.Result is null ? null : StructJson.ToJson(response.Result),
      Error = response.Error,
      RequestId = response.RequestId,
    });
  }
}
