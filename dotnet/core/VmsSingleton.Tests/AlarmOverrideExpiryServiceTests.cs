using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using Microsoft.Extensions.Logging.Abstractions;
using Vms.Cfg;

namespace VmsSingleton.Tests;

// An expired override was already cleared in VmsCfg before the announcement; the service must
// replay the cameras VmsCfg still reports as pending, including after a restart.
public class AlarmOverrideExpiryServiceTests
{
  private const string Camera = "camera-1";

  [Fact]
  public async Task PendingCamerasFromAPreviousSweepAreAnnouncedAfterARestart()
  {
    var cfg = new FakeCfg();
    cfg.Sweeps.Enqueue(Response(pending: [Camera]));
    cfg.Sweeps.Enqueue(Response(pending: [Camera]));
    var service = new AlarmOverrideExpiryService(
      cfg, NullLogger<AlarmOverrideExpiryService>.Instance);

    await service.TickAsync(default);
    Assert.Equal([Camera], Assert.Single(cfg.Notifications));

    // A new process has no in-memory queue; VmsCfg's durable pending list is what replays it.
    var restarted = new AlarmOverrideExpiryService(
      cfg, NullLogger<AlarmOverrideExpiryService>.Instance);
    await restarted.TickAsync(default);
    Assert.Equal(2, cfg.Notifications.Count);
    Assert.Equal([Camera], cfg.Notifications[^1]);
  }

  private static ExpireAlarmOverridesResponse Response(string[] pending)
  {
    var response = new ExpireAlarmOverridesResponse();
    response.PendingCameraIds.AddRange(pending);
    return response;
  }

  private sealed class FakeCfg : CfgService.CfgServiceClient
  {
    public Queue<ExpireAlarmOverridesResponse> Sweeps { get; } = new();
    public List<IReadOnlyList<string>> Notifications { get; } = [];

    public override AsyncUnaryCall<ExpireAlarmOverridesResponse> ExpireAlarmOverridesAsync(
      Empty request, CallOptions options) =>
      Unary(Sweeps.Dequeue());

    public override AsyncUnaryCall<OperationStatus> NotifyCameraRuntimeChangedAsync(
      NotifyCameraRuntimeChangedRequest request, CallOptions options)
    {
      Notifications.Add([.. request.CameraIds]);
      return Unary(new OperationStatus { Success = true });
    }

    private static AsyncUnaryCall<T> Unary<T>(T response) => new(
      Task.FromResult(response),
      Task.FromResult(new Metadata()),
      () => Status.DefaultSuccess,
      () => [],
      () => { });
  }
}
