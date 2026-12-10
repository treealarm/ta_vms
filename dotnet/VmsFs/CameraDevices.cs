using Vms.Cfg;
using CfgCameraSetup = Vms.Cfg.CameraSetup;

namespace VmsFs;

// The camera list and the per-camera setup on the new registry contract. Summaries are paged; the
// setup is fetched only for the cameras this node needs, and the enabled flag comes from the
// summary, not from the camera detail.
public sealed record CameraDevice(CfgCameraSetup Setup, bool Enabled);

internal static class CameraDevices
{
  private const int PageSize = 500;

  public static async Task<List<CameraDevice>> ListAsync(
    CfgService.CfgServiceClient cfg, string? serverId, CancellationToken ct)
  {
    var devices = new List<CameraDevice>();
    var token = string.Empty;

    do
    {
      var page = await cfg.ListDevicesAsync(new ListDevicesRequest
      {
        Kind = "camera",
        ContainerId = serverId ?? string.Empty,
        OrderBy = "id",
        PageSize = PageSize,
        PageToken = token,
      }, cancellationToken: ct);

      foreach (var summary in page.Devices)
      {
        var device = await cfg.GetDeviceAsync(
          new GetDeviceRequest { Id = summary.Id }, cancellationToken: ct);
        if (device.Found && device.Device?.Camera is not null)
          devices.Add(new CameraDevice(device.Device.Camera, device.Device.Summary.Enabled));
      }

      token = page.NextPageToken;
    }
    while (!string.IsNullOrEmpty(token));

    return devices;
  }

  public static async Task<CameraDevice?> GetAsync(
    CfgService.CfgServiceClient cfg, string cameraId, CancellationToken ct)
  {
    var response = await cfg.GetDeviceAsync(
      new GetDeviceRequest { Id = cameraId }, cancellationToken: ct);
    return response.Found && response.Device?.Camera is not null
      ? new CameraDevice(response.Device.Camera, response.Device.Summary.Enabled)
      : null;
  }
}
