using Dapr.Client;
using Grpc.Core;
using Vms.Cfg;
using Vms.Control;
using web_srv.Types.Dto;
using web_srv.Types.Recording;
using RecordingMode = Vms.Cfg.RecordingMode;

namespace web_srv;

public sealed class StreamStateService(ICameraManager manager, ServerPairRegistry registry)
{
  private static readonly TimeSpan MediaCallTimeout = TimeSpan.FromSeconds(5);

  private static CallOptions MediaCallOptions(CancellationToken ct) =>
    new(deadline: DateTime.UtcNow.Add(MediaCallTimeout), cancellationToken: ct);

  private CameraControlService.CameraControlServiceClient GetMediaClient(string serverId) =>
    registry.GetMediaClient(serverId);

  public async Task PushStreamStateAsync(string cameraId, string streamName, CancellationToken ct)
  {
    var camera = await manager.Get(cameraId, ct);
    if (string.IsNullOrWhiteSpace(camera?.ServerId)) return;

    var stream = (camera.Streams ?? []).FirstOrDefault(s => s.StreamName == streamName);
    if (stream is null) return;

    var profile = stream.OverrideProfile ?? stream.RecordingProfile;
    var recordingMode = RecordingModeProto.ToProto(RecordingRules.Effective(
      camera.ScheduleActive,
      stream.Recordable,
      stream.OverrideProfile is null ? null : RecordingRules.Parse(stream.OverrideProfile.Mode),
      stream.RecordingProfile is null ? null : RecordingRules.Parse(stream.RecordingProfile.Mode)));

    ulong requiredGeneration = 0;
    try
    {
      requiredGeneration = await manager.GetNodeConfigGeneration(camera.ServerId, ct);
    }
    catch (RpcException ex)
    {
      Console.Error.WriteLine(
        $"StreamStateService: GetNodeConfigGeneration failed for server '{camera.ServerId}': {ex.Status.Detail}");
    }

    // WebRtc deliberately left unset: this is a recording-state push only, and setting it
    // would stop a MediaMTX push started on demand (live view, analytics).
    var state = new CameraState
    {
      CameraId      = cameraId,
      StreamName    = streamName,
      RecordingMode = recordingMode,
      AssignmentRevision = camera.AssignmentRevision,
      RequiredGeneration = requiredGeneration,
    };

    if (recordingMode == RecordingMode.RecordingPrealarm && profile != null)
      state.SegmentSeconds = profile.SegmentSeconds > 0 ? profile.SegmentSeconds : 5u;

    try
    {
      await GetMediaClient(camera.ServerId).SetCameraStateAsync(state, MediaCallOptions(ct));
    }
    catch (Exception ex)
    {
      Console.Error.WriteLine($"StreamStateService: SetCameraState failed for '{cameraId}/{streamName}' on server '{camera.ServerId}': {ex.Message}");
    }
  }
}
