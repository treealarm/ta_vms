using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using Microsoft.Extensions.Logging.Abstractions;
using Vms.Cfg;
using VmsSingleton.Scheduling;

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
    Assert.Equal(Generation, Assert.Single(cfg.Acknowledgements));

    // A new process has no in-memory queue; VmsCfg's durable pending list is what replays it.
    var restarted = new AlarmOverrideExpiryService(
      cfg, NullLogger<AlarmOverrideExpiryService>.Instance);
    await restarted.TickAsync(default);
    Assert.Equal(2, cfg.Notifications.Count);
    Assert.Equal([Camera], cfg.Notifications[^1]);
    Assert.Equal(Generation, cfg.Acknowledgements[^1]);
  }

  [Fact]
  public async Task ActiveOverridesAreRestoredBeforeTheLoopAndARestartReAnnouncesThem()
  {
    var cfg = new FakeCfg();
    cfg.Active.Add(Camera);
    cfg.Sweeps.Enqueue(Response(pending: []));
    var service = new AlarmOverrideExpiryService(
      cfg, NullLogger<AlarmOverrideExpiryService>.Instance);

    await service.RestoreActiveAsync(default);
    await service.TickAsync(default);

    Assert.Equal([Camera], Assert.Single(cfg.Notifications));
    Assert.Empty(cfg.Acknowledgements);
  }

  private const ulong Generation = 7;

  private static ExpireAlarmOverridesResponse Response(string[] pending)
  {
    var response = new ExpireAlarmOverridesResponse();
    foreach (var cameraId in pending)
    {
      response.Pending.Add(new PendingAlarmOverride
      {
        CameraId = cameraId,
        Generation = Generation,
      });
    }
    return response;
  }

  private sealed class FakeCfg : CfgService.CfgServiceClient
  {
    public Queue<ExpireAlarmOverridesResponse> Sweeps { get; } = new();
    public List<string> Active { get; } = [];
    public List<IReadOnlyList<string>> Notifications { get; } = [];
    public List<ulong> Acknowledgements { get; } = [];

    public override AsyncUnaryCall<ExpireAlarmOverridesResponse> ExpireAlarmOverridesAsync(
      Empty request, CallOptions options) =>
      Unary(Sweeps.Dequeue());

    public override AsyncUnaryCall<ActiveAlarmOverridesResponse> GetActiveAlarmOverridesAsync(
      Empty request, CallOptions options)
    {
      var response = new ActiveAlarmOverridesResponse();
      foreach (var cameraId in Active)
      {
        response.Overrides.Add(new ActiveAlarmOverride
        {
          CameraId = cameraId,
          Until = Google.Protobuf.WellKnownTypes.Timestamp.FromDateTime(
            DateTime.UtcNow.AddMinutes(1)),
        });
      }
      return Unary(response);
    }

    public override AsyncUnaryCall<OperationStatus> NotifyCameraRuntimeChangedAsync(
      NotifyCameraRuntimeChangedRequest request, CallOptions options)
    {
      Notifications.Add([.. request.CameraIds]);
      return Unary(new OperationStatus { Success = true });
    }

    public override AsyncUnaryCall<OperationStatus> AcknowledgeAlarmOverrideExpiryAsync(
      AcknowledgeAlarmOverrideExpiryRequest request, CallOptions options)
    {
      Acknowledgements.Add(Assert.Single(request.Pending).Generation);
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
