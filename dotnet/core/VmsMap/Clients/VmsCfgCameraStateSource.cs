using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Vms.Cfg;

namespace VmsMap.Clients
{
  internal sealed class VmsCfgCameraStateSource : ICameraStateSource
  {
    private readonly CfgService.CfgServiceClient _cfg;

    public VmsCfgCameraStateSource(CfgService.CfgServiceClient cfg)
    {
      _cfg = cfg ?? throw new ArgumentNullException(nameof(cfg));
    }

    public async Task<CameraArmState?> GetStateAsync(string cameraId, CancellationToken ct)
    {
      var state = await _cfg.GetCamStateAsync(
        new GetCamStateRequest { CameraId = cameraId }, cancellationToken: ct);
      return new CameraArmState(cameraId, state.Armed);
    }

    public async Task<IReadOnlyDictionary<string, CameraArmState>> GetStatesAsync(
      IReadOnlyCollection<string> cameraIds, CancellationToken ct)
    {
      var result = new Dictionary<string, CameraArmState>(StringComparer.Ordinal);
      if (cameraIds.Count == 0)
        return result;

      var request = new GetCamStatesRequest();
      request.CameraIds.AddRange(cameraIds);
      var response = await _cfg.GetCamStatesAsync(request, cancellationToken: ct);

      foreach (var state in response.States)
        result[state.CameraId] = new CameraArmState(state.CameraId, state.Armed);

      // VmsCfg answers only the rows it has; a camera without one is off.
      foreach (var cameraId in cameraIds)
        result.TryAdd(cameraId, new CameraArmState(cameraId, false));

      return result;
    }
  }
}
