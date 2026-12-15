using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Vms.Cfg;

namespace VmsMap.Clients
{
  // The camera adapter over the device catalog. The generic path knows a camera only as a device
  // with a kind, a name and a container; geometry, presence, diagrams, settings and the demo need
  // more — the streams, the ONVIF endpoint, the geo flag — and that is what this adds. It is a
  // camera-specific read, not a second source of truth.
  internal sealed class VmsCfgCameraCatalog : ICameraCatalog
  {
    private readonly IDeviceCatalog _devices;

    public VmsCfgCameraCatalog(IDeviceCatalog devices)
    {
      _devices = devices ?? throw new System.ArgumentNullException(nameof(devices));
    }

    public async Task<CameraInfo?> GetAsync(string cameraId, CancellationToken ct)
    {
      if (string.IsNullOrWhiteSpace(cameraId))
        return null;

      var device = await _devices.GetAsync(cameraId, ct);
      return device?.Camera is null ? null : ToInfo(device.Camera, device.Summary);
    }

    public async Task<List<CameraInfo>> ListAsync(string? serverId, CancellationToken ct)
    {
      var summaries = await _devices.ListAsync("camera", null, serverId, ct);
      var cameras = new List<CameraInfo>(summaries.Count);

      foreach (var summary in summaries)
      {
        var device = await _devices.GetAsync(summary.Id, ct);
        if (device?.Camera is not null)
          cameras.Add(ToInfo(device.Camera, device.Summary));
      }

      return cameras;
    }

    internal static CameraInfo ToInfo(CameraSetup setup, DeviceSummaryInfo summary) =>
      new(
        summary.Id,
        summary.Name,
        summary.ContainerId,
        setup.GeoFromDevice,
        Disabled: !summary.Enabled,
        VideoStreams: setup.Streams
          .Where(s => !(s.HasDisabled && s.Disabled))
          .Select(s => s.StreamName)
          .ToList(),
        HasOnvif: setup.OnvifConn is { } onvif
          && !string.IsNullOrWhiteSpace(onvif.Ip)
          && onvif.Port > 0);

    internal static CameraInfo ToInfo(CameraSetup setup, DeviceSummary summary) =>
      ToInfo(setup, VmsCfgDeviceCatalog.ToSummary(summary));
  }
}
