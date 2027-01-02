using VmsLog;
using Dapr.Client;
using Google.Protobuf.WellKnownTypes;
using Vms.Fs;
using Vms.Onvif;
using VmsSingleton.Link;

namespace VmsSingleton.EventRouting;

/// <summary>
/// The actions that reach a camera's own node: a retention episode in its VmsFs and a relay in its
/// VmsOnvif. Which of the node's services to call comes from VmsCfg's registry, never from a
/// deployment-wide app id — a camera lives on one machine, and its video stays there.
/// </summary>
public sealed class NodeActions(
  MediaServerRegistry servers,
  ISiteLinkFsClient? fsLink = null,
  ISiteLinkMethodClient? methodLink = null) : INodeActions
{
  private static readonly TimeSpan CallTimeout = TimeSpan.FromSeconds(10);

  public async Task RetainRecordingAsync(
    string cameraId, RetainRecordingCommand command, CancellationToken ct)
  {
    var node = await Require(cameraId, ct);

    var request = new RetainEventRequest
    {
      EventId = command.EventId,
      CameraId = cameraId,
      AlarmStartTs = Timestamp.FromDateTime(
        DateTime.SpecifyKind(command.AlarmStartTs, DateTimeKind.Utc)),
      TimeoutSeconds = (uint)command.TimeoutSeconds,
      RaiseAlarm = command.RaiseAlarm,
      DeliveryKey = command.DeliveryKey,
    };
    Vms.Fs.OperationStatus response;
    if (fsLink is not null)
    {
      response = await fsLink.RetainEventAsync(
        node.FsId, request, DateTime.UtcNow.Add(CallTimeout), null, null, ct,
        targetServerId: node.ServerId);
    }
    else
    {
      var client = new FsService.FsServiceClient(DaprInvocation.CreateInvoker(node.FsId));
      response = await client.RetainEventAsync(
        request, deadline: DateTime.UtcNow.Add(CallTimeout), cancellationToken: ct);
    }

    if (response.Status != Vms.Fs.OperationStatus.Types.Status.Success)
      throw new InvalidOperationException(
        $"RetainEvent for camera '{cameraId}' failed ({response.Status}): {response.Message}");
  }

  public async Task SetRelayAsync(
    string cameraId, string token, bool active, CancellationToken ct)
  {
    var node = await Require(cameraId, ct);

    var request = new SetRelayOutputStateRequest
    {
      SourceId = cameraId, Token = token, Active = active,
    };
    DeviceIoResponse response;
    if (methodLink is not null &&
        LinkMethodCatalog.TryGet("/vms.onvif.DeviceIoService/SetRelayOutputState", out var spec))
    {
      response = await methodLink.ForwardMethodAsync<SetRelayOutputStateRequest, DeviceIoResponse>(
        spec.Path, node.OnvifId, node.ServerId, request, DateTime.UtcNow.Add(CallTimeout),
        null, null, ct);
    }
    else
    {
      var client = new DeviceIoService.DeviceIoServiceClient(
        DaprInvocation.CreateInvoker(node.OnvifId));
      response = await client.SetRelayOutputStateAsync(
        request, deadline: DateTime.UtcNow.Add(CallTimeout), cancellationToken: ct);
    }

    if (!response.Success)
      throw new InvalidOperationException(
        $"SetRelayOutputState for camera '{cameraId}' relay '{token}' failed: {response.Error}");
  }

  private async Task<NodeServices> Require(string cameraId, CancellationToken ct) =>
    await servers.ForCameraAsync(cameraId, ct)
    ?? throw new InvalidOperationException(
      $"Camera '{cameraId}' is not in VmsCfg's node registry");
}
