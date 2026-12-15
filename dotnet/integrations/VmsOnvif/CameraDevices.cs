using Grpc.Core;
using Vms.Cfg;

namespace VmsOnvif;

// The camera list and per-camera setup on the registry contract. The list is paged; the setup is
// fetched for the cameras this node owns, and the summary carries the flag, the generation and the
// revision the map's gate expects.
public sealed record CameraDevice(CameraSetup Setup, DeviceSummary Summary)
{
  public bool Enabled => Summary.Enabled;
}

internal static class CameraDevices
{
  private const int PageSize = 500;
  private static readonly TimeSpan CfgTimeout = TimeSpan.FromSeconds(5);

  public static async Task<List<CameraDevice>> ListAsync(
    CfgService.CfgServiceClient cfg, string ownServerId, CancellationToken ct)
  {
    var devices = new List<CameraDevice>();
    var token = string.Empty;
    var opts = new CallOptions(
      deadline: DateTime.UtcNow.Add(CfgTimeout), cancellationToken: ct);

    do
    {
      var page = await cfg.ListDevicesAsync(new ListDevicesRequest
      {
        Kind = "camera",
        ContainerId = ownServerId,
        OrderBy = "id",
        PageSize = PageSize,
        PageToken = token,
      }, opts);

      foreach (var summary in page.Devices)
      {
        var device = await cfg.GetDeviceAsync(
          new GetDeviceRequest { Id = summary.Id }, opts);
        if (device.Found && device.Device?.Camera is not null)
          devices.Add(new CameraDevice(device.Device.Camera, device.Device.Summary));
      }

      token = page.NextPageToken;
    }
    while (!string.IsNullOrEmpty(token));

    return devices;
  }

  public static async Task<CameraDevice?> GetAsync(
    CfgService.CfgServiceClient cfg, string cameraId, CancellationToken ct)
  {
    var opts = new CallOptions(
      deadline: DateTime.UtcNow.Add(CfgTimeout), cancellationToken: ct);
    var response = await cfg.GetDeviceAsync(
      new GetDeviceRequest { Id = cameraId }, opts);
    return response.Found && response.Device?.Camera is not null
      ? new CameraDevice(response.Device.Camera, response.Device.Summary)
      : null;
  }
}
