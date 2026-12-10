using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Vms.Cfg;

namespace VmsMap.Clients
{
  // The map's view of the camera core. A placement is written for a camera that exists, a camera's
  // node is named after it, and the adapter reconciles the whole set after a node-wide change.
  // Summaries are paged; the full setup is fetched per camera because the map needs the streams and
  // the ONVIF endpoint, which the summary does not carry.
  internal sealed class VmsCfgCameraCatalog : ICameraCatalog
  {
    private const int PageSize = 500;

    private readonly CfgService.CfgServiceClient _cfg;

    public VmsCfgCameraCatalog(CfgService.CfgServiceClient cfg)
    {
      _cfg = cfg ?? throw new System.ArgumentNullException(nameof(cfg));
    }

    public async Task<CameraInfo?> GetAsync(string cameraId, CancellationToken ct)
    {
      if (string.IsNullOrWhiteSpace(cameraId))
        return null;

      var response = await _cfg.GetDeviceAsync(
        new GetDeviceRequest { Id = cameraId }, cancellationToken: ct);
      if (!response.Found || response.Device?.Camera is null)
        return null;

      return ToInfo(response.Device.Camera, response.Device.Summary);
    }

    public async Task<List<CameraInfo>> ListAsync(string? serverId, CancellationToken ct)
    {
      var cameras = new List<CameraInfo>();
      var token = string.Empty;

      do
      {
        var page = await _cfg.ListDevicesAsync(new ListDevicesRequest
        {
          Kind = "camera",
          ContainerId = serverId ?? string.Empty,
          OrderBy = "id",
          PageSize = PageSize,
          PageToken = token,
        }, cancellationToken: ct);

        foreach (var summary in page.Devices)
        {
          var device = await _cfg.GetDeviceAsync(
            new GetDeviceRequest { Id = summary.Id }, cancellationToken: ct);
          if (device.Found && device.Device?.Camera is not null)
            cameras.Add(ToInfo(device.Device.Camera, device.Device.Summary));
        }

        token = page.NextPageToken;
      }
      while (!string.IsNullOrEmpty(token));

      return cameras;
    }

    internal static CameraInfo ToInfo(CameraSetup setup, DeviceSummary summary) =>
      new(
        summary.Id,
        summary.Name ?? string.Empty,
        summary.ContainerId ?? string.Empty,
        setup.GeoFromDevice,
        Disabled: !summary.Enabled,
        VideoStreams: setup.Streams
          .Where(s => !(s.HasDisabled && s.Disabled))
          .Select(s => s.StreamName)
          .ToList(),
        HasOnvif: setup.OnvifConn is { } onvif
          && !string.IsNullOrWhiteSpace(onvif.Ip)
          && onvif.Port > 0);
  }
}
