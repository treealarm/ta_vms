using Grpc.Core;
using Vms.Cfg;

namespace VmsCfg;

// The camera kind is core-owned: its configuration is typed, read by VmsFs, VmsOnvif and video_srv
// in their hot paths, and its writes have side effects. The handler is thin — CameraConfigService
// owns the write, the default storage and the old-node notification; this adapter shapes the
// registry's draft and response and schedules the post-commit work.
public sealed class CameraLifecycleHandler(
  CameraConfigService config,
  CameraStorage storage) : IDeviceLifecycleHandler
{
  public bool Handles(DeviceKindDescriptor descriptor) =>
    string.Equals(descriptor.ConfigStorage, "typed", StringComparison.Ordinal);

  public async Task<DeviceWriteResult> CreateAsync(
    VmsCfgDbContext db,
    DeviceDraft draft,
    DeviceKindDescriptor descriptor,
    CancellationToken ct)
  {
    var camera = draft.Camera ?? throw InvalidArgument("a camera configuration is required");
    camera.CameraId = draft.Id;
    camera.Name = draft.Name;

    var result = await config.WriteAsync(db, camera, draft.Enabled, draft.InstanceAppId, ct);
    return new DeviceWriteResult(
      Build(result),
      ct => config.AfterCommitAsync(result, ct),
      result.OldServer);
  }

  public async Task<DeviceWriteResult> UpdateAsync(
    VmsCfgDbContext db,
    DeviceDraft draft,
    DeviceKindDescriptor descriptor,
    CancellationToken ct)
  {
    CameraSetup camera;
    if (draft.HasConfig && draft.Camera is not null)
    {
      camera = draft.Camera;
    }
    else
    {
      var (found, stored) = await storage.GetCameraConfigAsync(draft.Id, ct);
      if (!found || stored is null)
        throw new RpcException(new Status(StatusCode.NotFound, $"device '{draft.Id}' is not known"));
      camera = stored;
    }

    camera.CameraId = draft.Id;
    camera.Name = draft.Name;

    var result = await config.WriteAsync(db, camera, draft.Enabled, draft.InstanceAppId, ct);
    return new DeviceWriteResult(
      Build(result),
      ct => config.AfterCommitAsync(result, ct),
      result.OldServer);
  }

  public async Task<Device> LoadAsync(
    DbDevice row,
    DeviceKindDescriptor descriptor,
    string containerId,
    CancellationToken ct)
  {
    var (found, stored) = await storage.GetCameraAsync(row.Id, ct);
    var camera = found && stored is not null
      ? stored
      : new CameraSetup { CameraId = row.Id };

    camera.CameraId = row.Id;
    camera.Name = row.Name;

    return new Device
    {
      Summary = DeviceLifecycleService.ToSummary(row, containerId),
      Camera = camera,
    };
  }

  public async Task<DeviceWriteResult> SetEnabledAsync(
    VmsCfgDbContext db,
    DbDevice row,
    bool enabled,
    CancellationToken ct)
  {
    var result = await config.SetEnabledAsync(db, row, enabled, ct);
    return new DeviceWriteResult(
      Build(result),
      ct => config.AfterCommitAsync(result, ct),
      result.OldServer);
  }

  public async Task<DeviceWriteResult> DeleteAsync(
    VmsCfgDbContext db,
    DbDevice row,
    CancellationToken ct)
  {
    var result = await config.DeleteAsync(db, row, ct);
    return new DeviceWriteResult(
      Build(result),
      ct => config.AfterCommitAsync(result, ct),
      result.OldServer);
  }

  private static Device Build(CameraWriteResult result) => new()
  {
    Summary = DeviceLifecycleService.ToSummary(result.Device, result.ContainerId),
    Camera = result.Camera ?? new CameraSetup
    {
      CameraId = result.Device.Id,
      Name = result.Device.Name,
      ServerId = result.ContainerId,
    },
  };

  private static RpcException InvalidArgument(string message) =>
    new(new Status(StatusCode.InvalidArgument, message));
}
