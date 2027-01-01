using Vms.Cfg;

namespace VmsOnvifActors;

/// <summary>
/// Verifies, after a command leaves the actor's serialized queue, that the camera is still
/// assigned to this node. The applied local VmsCfg is the authority on the node.
/// </summary>
public interface ICameraAssignmentAuthority
{
  Task<bool> IsOwnedByAsync(string cameraId, string serverId, CancellationToken ct);
}

public sealed class AllowAllCameraAssignmentAuthority : ICameraAssignmentAuthority
{
  public Task<bool> IsOwnedByAsync(string cameraId, string serverId, CancellationToken ct) =>
    Task.FromResult(true);
}

public sealed class CfgCameraAssignmentAuthority(CfgService.CfgServiceClient cfgClient)
  : ICameraAssignmentAuthority
{
  public async Task<bool> IsOwnedByAsync(string cameraId, string serverId, CancellationToken ct)
  {
    var response = await cfgClient.GetDeviceAsync(
      new GetDeviceRequest { Id = cameraId }, cancellationToken: ct);
    var camera = response.Found ? response.Device?.Camera : null;
    return camera is not null &&
           string.Equals(camera.ServerId, serverId, StringComparison.OrdinalIgnoreCase);
  }
}
