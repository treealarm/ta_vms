using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace VmsMap.Clients
{
  /// <summary>
  /// A camera's effective arming as VmsCfg keeps it: the flag the map resolved from the camera's
  /// mode or the zone it stands in, and other services near the hardware read.
  /// </summary>
  public sealed record CameraArmState(string CameraId, bool Armed);

  // The armed flag VmsCfg keeps for a camera. It is a property of the camera, not a map state:
  // the operator's tree shows it beside the camera, while ALARM and CONNECTED are map states.
  public interface ICameraStateSource
  {
    /// <summary>The camera's state; off when it never had a row.</summary>
    Task<CameraArmState?> GetStateAsync(string cameraId, CancellationToken ct);

    /// <summary>
    /// The same state for a page's worth of cameras. A camera with no row answers off, so a caller
    /// never has to ask whether an id is missing.
    /// </summary>
    Task<IReadOnlyDictionary<string, CameraArmState>> GetStatesAsync(
      IReadOnlyCollection<string> cameraIds, CancellationToken ct);
  }
}
