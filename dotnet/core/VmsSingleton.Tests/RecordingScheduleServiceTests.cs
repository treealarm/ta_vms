using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using Microsoft.Extensions.Logging.Abstractions;
using Vms.Cfg;
using VmsSingleton.Scheduling;

namespace VmsSingleton.Tests;

// The schedule ticker owns one promise video_srv depends on: every effective-state flip is
// announced, and a failed announcement is retried. Losing a camera's assignment is a flip to
// inactive just like a closing window.
public class RecordingScheduleServiceTests
{
  private const string Camera = "camera-1";

  private static RecordingScheduleStateResponse State(
    string[] scheduled, string[] active)
  {
    var response = new RecordingScheduleStateResponse();
    response.ScheduledCameraIds.AddRange(scheduled);
    response.ActiveCameraIds.AddRange(active);
    return response;
  }

  [Fact]
  public async Task ACameraRemovedFromItsScheduleIsAnnouncedInactiveAndAFailureIsRetried()
  {
    var cfg = new FakeCfg();
    cfg.States.Enqueue(State(scheduled: [Camera], active: [Camera]));
    cfg.States.Enqueue(State(scheduled: [], active: []));
    cfg.States.Enqueue(State(scheduled: [], active: []));
    cfg.States.Enqueue(State(scheduled: [], active: []));
    var service = new RecordingScheduleService(
      cfg, null!, NullLogger<RecordingScheduleService>.Instance);

    await service.TickAsync(default);
    Assert.Equal([Camera], Assert.Single(cfg.Notifications));

    // The camera lost its schedule. The publish fails, so the transition is held for retry.
    cfg.NotifySucceeds = false;
    await service.TickAsync(default);
    Assert.Equal(2, cfg.Notifications.Count);
    Assert.Equal([Camera], cfg.Notifications[^1]);

    // The next tick retries and succeeds; the tick after that has nothing left to announce.
    cfg.NotifySucceeds = true;
    await service.TickAsync(default);
    Assert.Equal(3, cfg.Notifications.Count);
    Assert.Equal([Camera], cfg.Notifications[^1]);

    await service.TickAsync(default);
    Assert.Equal(3, cfg.Notifications.Count);
  }

  private sealed class FakeCfg : CfgService.CfgServiceClient
  {
    public Queue<RecordingScheduleStateResponse> States { get; } = new();
    public List<IReadOnlyList<string>> Notifications { get; } = [];
    public bool NotifySucceeds { get; set; } = true;

    public override AsyncUnaryCall<RecordingScheduleStateResponse> GetRecordingScheduleStateAsync(
      Empty request, CallOptions options) =>
      Unary(States.Dequeue());

    public override AsyncUnaryCall<OperationStatus> NotifyCameraRuntimeChangedAsync(
      NotifyCameraRuntimeChangedRequest request, CallOptions options)
    {
      Notifications.Add([.. request.CameraIds]);
      return Unary(new OperationStatus
      {
        Success = NotifySucceeds,
        Message = NotifySucceeds ? string.Empty : "publish failed",
      });
    }

    private static AsyncUnaryCall<T> Unary<T>(T response) => new(
      Task.FromResult(response),
      Task.FromResult(new Metadata()),
      () => Status.DefaultSuccess,
      () => [],
      () => { });
  }
}
