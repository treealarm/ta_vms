using Dapr.Client;
using Google.Protobuf.WellKnownTypes;
using Vms.Cfg;
using Vms.Fs;
using VmsLog;

namespace VmsSingleton.Reactions;

/// <summary>The call one local retain_recording action makes on the Node's own VmsFs.</summary>
public interface ILocalRetainExecutor
{
  Task RetainEventAsync(string cameraId, RetainEventRequest request, CancellationToken ct);
}

public sealed class LocalFsRetainExecutor(CfgService.CfgServiceClient cfg) : ILocalRetainExecutor
{
  private static readonly TimeSpan CallTimeout = TimeSpan.FromSeconds(10);

  public async Task RetainEventAsync(
    string cameraId, RetainEventRequest request, CancellationToken ct)
  {
    var servers = await cfg.ListMediaServersAsync(
      new ListMediaServersRequest(),
      deadline: DateTime.UtcNow.Add(CallTimeout), cancellationToken: ct);
    var fsId = servers.Servers
      .Select(s => s.FsId)
      .FirstOrDefault(id => !string.IsNullOrWhiteSpace(id))
      ?? throw new InvalidOperationException("local VmsCfg has no node fs_id for the Node");

    var client = new FsService.FsServiceClient(DaprInvocation.CreateInvoker(fsId));
    var response = await client.RetainEventAsync(
      request, deadline: DateTime.UtcNow.Add(CallTimeout), cancellationToken: ct);
    if (response.Status != Vms.Fs.OperationStatus.Types.Status.Success)
      throw new InvalidOperationException(
        $"RetainEvent for camera '{cameraId}' failed ({response.Status}): {response.Message}");
  }
}
