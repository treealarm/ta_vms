using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using Microsoft.Extensions.Logging.Abstractions;
using Vms.Cfg;
using VmsCfg;
using VmsSingleton.Scheduling;

namespace VmsSingleton.Tests;

// The schedule ticker owns one promise video_srv depends on: every effective-state flip is
// announced, and a failed announcement is retried. Losing a camera's assignment is a flip to
// inactive just like a closing window. The state itself is always resolved by VmsCfg's
// RecordingScheduleEvaluator, so these tests drive that evaluator against a manual clock to cover
// night windows, DST transitions, clock steps, snapshot changes, missed signals and restarts.
public class RecordingScheduleServiceTests
{
  private const string Camera = "camera-1";
  private const string NewYork = "America/New_York";
  private const string Berlin = "Europe/Berlin";
  private const string UtcZone = "UTC";
  private const uint NoLeadIn = 0;
  private const uint LeadInSeconds = 30;
  private const int DaysPerWeek = 7;

  private static DateTimeOffset Utc(
    int year, int month, int day, int hour, int minute, int second = 0) =>
    new(year, month, day, hour, minute, second, TimeSpan.Zero);

  private static int Start(int hour, int minute) => hour * 3600 + minute * 60;

  private static int End(int hour, int minute) => hour * 3600 + minute * 60;

  private static RecordingSchedule Daily(
    string id, string timezone, int startSecond, int endSecond, uint leadInSeconds = NoLeadIn)
  {
    var schedule = new RecordingSchedule
    {
      Id = id,
      Name = id,
      Timezone = timezone,
      LeadInSeconds = leadInSeconds,
    };
    for (var day = 0; day < DaysPerWeek; day++)
    {
      schedule.Windows.Add(new ScheduleWindow
      {
        Kind = ScheduleWindowKind.ScheduleWindowWeekly,
        DayOfWeek = (uint)day,
        StartSecond = (uint)startSecond,
        EndSecond = (uint)endSecond,
      });
    }
    return schedule;
  }

  private static RecordingSchedule OnDate(
    string id, string timezone, string date, int startSecond, int endSecond)
  {
    var schedule = new RecordingSchedule
    {
      Id = id,
      Name = id,
      Timezone = timezone,
    };
    schedule.Windows.Add(new ScheduleWindow
    {
      Kind = ScheduleWindowKind.ScheduleWindowDate,
      Date = date,
      StartSecond = (uint)startSecond,
      EndSecond = (uint)endSecond,
    });
    return schedule;
  }

  private static RecordingScheduleService Service(FakeCfg cfg) =>
    new(cfg, null!, NullLogger<RecordingScheduleService>.Instance, cfg.Time);

  [Fact]
  public async Task ANightWindowStaysActiveAcrossMidnightAndClosesAtItsLocalEnd()
  {
    // 20:00 in Berlin (CET, UTC+1).
    var time = new ManualTimeProvider(Utc(2027, 1, 10, 19, 0));
    var cfg = new FakeCfg(time);
    cfg.Assign(Camera, Daily("night", Berlin, Start(22, 0), End(6, 0), LeadInSeconds));
    var service = Service(cfg);

    await service.TickAsync(default);
    Assert.Equal([Camera], Assert.Single(cfg.Notifications));

    // 21:59 local is still before the 30 s lead-in.
    time.AdvanceTo(Utc(2027, 1, 10, 20, 59));
    await service.TickAsync(default);
    Assert.Single(cfg.Notifications);

    // 21:59:30 local: the lead-in opens the window.
    time.AdvanceTo(Utc(2027, 1, 10, 20, 59, 30));
    await service.TickAsync(default);
    Assert.Equal(2, cfg.Notifications.Count);

    // 00:30 local next day: the window wrapped past midnight and stays open.
    time.AdvanceTo(Utc(2027, 1, 10, 23, 30));
    await service.TickAsync(default);
    Assert.Equal(2, cfg.Notifications.Count);

    // 05:59:59 local.
    time.AdvanceTo(Utc(2027, 1, 11, 4, 59, 59));
    await service.TickAsync(default);
    Assert.Equal(2, cfg.Notifications.Count);

    // 06:00 local: the closing edge is exclusive.
    time.AdvanceTo(Utc(2027, 1, 11, 5, 0));
    await service.TickAsync(default);
    Assert.Equal(3, cfg.Notifications.Count);

    time.AdvanceTo(Utc(2027, 1, 11, 5, 0, 1));
    await service.TickAsync(default);
    Assert.Equal(3, cfg.Notifications.Count);
  }

  [Fact]
  public async Task RestartBetweenEveryScheduleStepReAnnouncesTheCurrentStateOnce()
  {
    var time = new ManualTimeProvider(Utc(2027, 1, 10, 19, 0));
    var cfg = new FakeCfg(time);
    cfg.Assign(Camera, Daily("night", Berlin, Start(22, 0), End(6, 0), LeadInSeconds));

    var first = Service(cfg);
    await first.TickAsync(default);
    Assert.Equal([Camera], Assert.Single(cfg.Notifications));

    // The window opens; a fresh process starts before the tick and syncs the current state.
    time.AdvanceTo(Utc(2027, 1, 10, 20, 59, 30));
    var second = Service(cfg);
    await second.TickAsync(default);
    Assert.Equal(2, cfg.Notifications.Count);

    // Restarted mid-window: it announces the active state again and then stays quiet.
    time.AdvanceTo(Utc(2027, 1, 10, 23, 30));
    var third = Service(cfg);
    await third.TickAsync(default);
    await third.TickAsync(default);
    Assert.Equal(3, cfg.Notifications.Count);

    // Restarted at the closing edge: the first tick announces the closed state.
    time.AdvanceTo(Utc(2027, 1, 11, 5, 0));
    var fourth = Service(cfg);
    await fourth.TickAsync(default);
    await fourth.TickAsync(default);
    Assert.Equal(4, cfg.Notifications.Count);
  }

  [Fact]
  public async Task AWindowAcrossSpringForwardStaysOpenAndClosesAtItsLocalEnd()
  {
    // 01:50 EST; the clock skips 02:00-03:00 at 07:00 UTC.
    var time = new ManualTimeProvider(Utc(2027, 3, 14, 6, 50));
    var cfg = new FakeCfg(time);
    cfg.Assign(Camera, OnDate("spring", NewYork, "2027-03-14", Start(1, 0), End(4, 0)));
    var service = Service(cfg);

    await service.TickAsync(default);
    Assert.Equal([Camera], Assert.Single(cfg.Notifications));
    Assert.Equal(Utc(2027, 3, 14, 8, 0), cfg.LastNextTransition);

    // 03:01 EDT after the skipped hour: still open, no spurious boundary.
    time.AdvanceTo(Utc(2027, 3, 14, 7, 1));
    await service.TickAsync(default);
    Assert.Single(cfg.Notifications);

    // 03:59:59 EDT.
    time.AdvanceTo(Utc(2027, 3, 14, 7, 59, 59));
    await service.TickAsync(default);
    Assert.Single(cfg.Notifications);

    // 04:00 EDT: the local end closes the window.
    time.AdvanceTo(Utc(2027, 3, 14, 8, 0));
    await service.TickAsync(default);
    Assert.Equal(2, cfg.Notifications.Count);
  }

  [Fact]
  public async Task AStartInsideTheSpringForwardGapIsAnnouncedByTheNextCeilingTick()
  {
    // 01:59 EST, just before the clock jumps to 03:00 EDT.
    var time = new ManualTimeProvider(Utc(2027, 3, 14, 6, 59));
    var cfg = new FakeCfg(time);
    cfg.Assign(Camera, OnDate("gap", NewYork, "2027-03-14", Start(2, 30), End(3, 30)));
    var service = Service(cfg);

    await service.TickAsync(default);
    Assert.Equal([Camera], Assert.Single(cfg.Notifications));
    // 02:30 does not exist locally, so the boundary calculation lands on 03:30 EDT, while the
    // real flip happens when the local clock reaches 03:00. The 60 s sleep ceiling covers the gap.
    Assert.Equal(Utc(2027, 3, 14, 7, 30), cfg.LastNextTransition);

    time.AdvanceTo(Utc(2027, 3, 14, 7, 0));
    await service.TickAsync(default);
    Assert.Equal(2, cfg.Notifications.Count);

    time.AdvanceTo(Utc(2027, 3, 14, 7, 29, 59));
    await service.TickAsync(default);
    Assert.Equal(2, cfg.Notifications.Count);

    time.AdvanceTo(Utc(2027, 3, 14, 7, 30));
    await service.TickAsync(default);
    Assert.Equal(3, cfg.Notifications.Count);
  }

  [Fact]
  public async Task AWindowAcrossFallBackClosesAtItsLocalEndAfterTheRepeatedHour()
  {
    // 00:59 EDT; the clock repeats 01:00-02:00 when it falls back at 06:00 UTC.
    var time = new ManualTimeProvider(Utc(2027, 11, 7, 4, 59));
    var cfg = new FakeCfg(time);
    cfg.Assign(Camera, OnDate("fall", NewYork, "2027-11-07", Start(1, 0), End(4, 0)));
    var service = Service(cfg);

    await service.TickAsync(default);
    Assert.Equal([Camera], Assert.Single(cfg.Notifications));

    // 01:00 EDT opens the window.
    time.AdvanceTo(Utc(2027, 11, 7, 5, 0));
    await service.TickAsync(default);
    Assert.Equal(2, cfg.Notifications.Count);

    // The second 01:00, now EST, and 01:30 EST stay open without another transition.
    time.AdvanceTo(Utc(2027, 11, 7, 6, 0));
    await service.TickAsync(default);
    Assert.Equal(2, cfg.Notifications.Count);
    Assert.Equal(Utc(2027, 11, 7, 9, 0), cfg.LastNextTransition);

    time.AdvanceTo(Utc(2027, 11, 7, 6, 30));
    await service.TickAsync(default);
    Assert.Equal(2, cfg.Notifications.Count);

    // 03:59:59 EST.
    time.AdvanceTo(Utc(2027, 11, 7, 8, 59, 59));
    await service.TickAsync(default);
    Assert.Equal(2, cfg.Notifications.Count);

    // 04:00 EST closes the window four UTC hours after it opened.
    time.AdvanceTo(Utc(2027, 11, 7, 9, 0));
    await service.TickAsync(default);
    Assert.Equal(3, cfg.Notifications.Count);
  }

  [Fact]
  public async Task AClockStepAcrossABoundaryIsAnnouncedOnTheNextTickAndARollbackReAnnouncesTheState()
  {
    var time = new ManualTimeProvider(Utc(2026, 12, 20, 7, 0));
    var cfg = new FakeCfg(time);
    cfg.Assign(Camera, OnDate("step", UtcZone, "2026-12-20", Start(8, 0), End(9, 0)));
    var service = Service(cfg);

    await service.TickAsync(default);
    Assert.Equal([Camera], Assert.Single(cfg.Notifications));

    time.AdvanceTo(Utc(2026, 12, 20, 7, 59, 59));
    await service.TickAsync(default);
    Assert.Single(cfg.Notifications);

    // The wall clock steps forward over the opening boundary; monotonic time barely moved.
    time.StepWallClockTo(Utc(2026, 12, 20, 8, 1, 59));
    await service.TickAsync(default);
    Assert.Equal(2, cfg.Notifications.Count);
    await service.TickAsync(default);
    Assert.Equal(2, cfg.Notifications.Count);

    time.AdvanceTo(Utc(2026, 12, 20, 9, 5));
    await service.TickAsync(default);
    Assert.Equal(3, cfg.Notifications.Count);

    // Stepping back into the already announced window is a real state change again.
    time.StepWallClockTo(Utc(2026, 12, 20, 8, 25));
    await service.TickAsync(default);
    Assert.Equal(4, cfg.Notifications.Count);

    time.AdvanceTo(Utc(2026, 12, 20, 9, 0));
    await service.TickAsync(default);
    Assert.Equal(5, cfg.Notifications.Count);
  }

  [Fact]
  public async Task ALateTickAfterAMissedBoundaryStillAnnouncesTheFlip()
  {
    var time = new ManualTimeProvider(Utc(2026, 12, 20, 7, 59));
    var cfg = new FakeCfg(time);
    cfg.Assign(Camera, OnDate("late", UtcZone, "2026-12-20", Start(8, 0), End(9, 0)));
    var service = Service(cfg);

    await service.TickAsync(default);
    Assert.Equal([Camera], Assert.Single(cfg.Notifications));

    // No tick and no schedule-change signal at 08:00; the next wake-up sees the open window.
    time.StepWallClockTo(Utc(2026, 12, 20, 8, 10));
    await service.TickAsync(default);
    Assert.Equal(2, cfg.Notifications.Count);

    // Likewise for the closing edge.
    time.StepWallClockTo(Utc(2026, 12, 20, 9, 10));
    await service.TickAsync(default);
    Assert.Equal(3, cfg.Notifications.Count);
  }

  [Fact]
  public async Task AClockJumpOverAWholeWindowLeavesTheAnnouncedStateUnchanged()
  {
    var time = new ManualTimeProvider(Utc(2026, 12, 20, 7, 0));
    var cfg = new FakeCfg(time);
    cfg.Assign(Camera, OnDate("skipped", UtcZone, "2026-12-20", Start(8, 0), End(9, 0)));
    var service = Service(cfg);

    await service.TickAsync(default);
    Assert.Equal([Camera], Assert.Single(cfg.Notifications));

    // Both boundaries passed while the clock was stepped; the net state is still inactive.
    time.StepWallClockTo(Utc(2026, 12, 20, 9, 30));
    await service.TickAsync(default);
    Assert.Single(cfg.Notifications);
  }

  [Fact]
  public async Task AFailedNotificationIsRetriedAfterARestart()
  {
    var time = new ManualTimeProvider(Utc(2026, 12, 20, 8, 30));
    var cfg = new FakeCfg(time);
    cfg.Assign(Camera, OnDate("retry", UtcZone, "2026-12-20", Start(8, 0), End(9, 0)));
    var service = Service(cfg);

    await service.TickAsync(default);
    Assert.Equal([Camera], Assert.Single(cfg.Notifications));

    // The window closes while the publish fails; the transition is held for retry.
    time.AdvanceTo(Utc(2026, 12, 20, 9, 0));
    cfg.NotifySucceeds = false;
    await service.TickAsync(default);
    Assert.Equal(2, cfg.Calls.Count);
    Assert.False(cfg.Calls[^1].Succeeded);
    Assert.Single(cfg.Notifications);

    // A restarted process has no memory of the failed publish, but its first tick syncs the
    // current state and announces the closed window once the publish succeeds again.
    cfg.NotifySucceeds = true;
    var restarted = Service(cfg);
    await restarted.TickAsync(default);
    Assert.Equal(3, cfg.Calls.Count);
    Assert.Equal([Camera], Assert.Single(cfg.Notifications.Skip(1)));
    await restarted.TickAsync(default);
    Assert.Equal(3, cfg.Calls.Count);
  }

  [Fact]
  public async Task ACameraRemovedFromItsScheduleIsAnnouncedInactiveAndAFailureIsRetried()
  {
    var time = new ManualTimeProvider(Utc(2026, 12, 20, 8, 30));
    var cfg = new FakeCfg(time);
    cfg.Assign(Camera, OnDate("removed", UtcZone, "2026-12-20", Start(8, 0), End(9, 0)));
    var service = Service(cfg);

    await service.TickAsync(default);
    Assert.Equal([Camera], Assert.Single(cfg.Notifications));

    // The camera lost its schedule. The publish fails, so the transition is held for retry.
    cfg.NotifySucceeds = false;
    cfg.Assign(Camera);
    await service.TickAsync(default);
    Assert.Equal(2, cfg.Calls.Count);
    Assert.False(cfg.Calls[^1].Succeeded);

    // The next tick retries and succeeds; the tick after that has nothing left to announce.
    cfg.NotifySucceeds = true;
    await service.TickAsync(default);
    Assert.Equal(3, cfg.Calls.Count);
    Assert.Equal([Camera], Assert.Single(cfg.Notifications.Skip(1)));

    await service.TickAsync(default);
    Assert.Equal(3, cfg.Calls.Count);
  }

  [Fact]
  public async Task AScheduleSnapshotChangeIsAppliedOnTheNextTickWithoutADuplicateTransition()
  {
    var time = new ManualTimeProvider(Utc(2027, 1, 10, 10, 30));
    var cfg = new FakeCfg(time);
    var first = OnDate("first", UtcZone, "2027-01-10", Start(10, 0), End(11, 0));
    cfg.Assign(Camera, first);
    var service = Service(cfg);

    await service.TickAsync(default);
    Assert.Equal([Camera], Assert.Single(cfg.Notifications));
    await service.TickAsync(default);
    Assert.Single(cfg.Notifications);

    // The schedule snapshot shortens the window so it is already closed.
    first.Windows[0].EndSecond = (uint)End(10, 20);
    await service.TickAsync(default);
    Assert.Equal(2, cfg.Notifications.Count);

    // The next snapshot reopens it while the clock is inside the window.
    first.Windows[0].EndSecond = (uint)End(11, 0);
    await service.TickAsync(default);
    Assert.Equal(3, cfg.Notifications.Count);

    // The camera drops off the snapshot while it is active: announced inactive.
    cfg.Assign(Camera);
    await service.TickAsync(default);
    Assert.Equal(4, cfg.Notifications.Count);

    // A later snapshot assigns it to another open schedule: announced active again.
    var second = OnDate("second", UtcZone, "2027-01-10", Start(10, 0), End(11, 0));
    cfg.Assign(Camera, second);
    await service.TickAsync(default);
    Assert.Equal(5, cfg.Notifications.Count);

    // Extending a window while the camera is already active is not a transition.
    second.Windows[0].EndSecond = (uint)End(12, 0);
    await service.TickAsync(default);
    Assert.Equal(5, cfg.Notifications.Count);

    time.AdvanceTo(Utc(2027, 1, 10, 12, 0));
    await service.TickAsync(default);
    Assert.Equal(6, cfg.Notifications.Count);
  }

  private sealed class FakeCfg(ManualTimeProvider time) : CfgService.CfgServiceClient
  {
    private readonly Dictionary<string, RecordingSchedule> _schedules = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<string>> _assignments = new(StringComparer.Ordinal);

    public ManualTimeProvider Time { get; } = time;
    public List<(DateTime AtUtc, IReadOnlyList<string> CameraIds, bool Succeeded)> Calls { get; } = [];
    public List<IReadOnlyList<string>> Notifications =>
      Calls.Where(c => c.Succeeded).Select(c => c.CameraIds).ToList();
    public bool NotifySucceeds { get; set; } = true;
    public DateTimeOffset? LastNextTransition { get; private set; }

    public void Assign(string cameraId, params RecordingSchedule[] schedules)
    {
      if (schedules.Length == 0)
      {
        _assignments[cameraId] = [];
        return;
      }
      foreach (var schedule in schedules)
        _schedules[schedule.Id] = schedule;
      _assignments[cameraId] = schedules.Select(s => s.Id).ToList();
    }

    public override AsyncUnaryCall<RecordingScheduleStateResponse> GetRecordingScheduleStateAsync(
      Empty request, CallOptions options)
    {
      var now = Time.GetUtcNow().UtcDateTime;
      var response = new RecordingScheduleStateResponse();
      DateTime? next = null;
      foreach (var (cameraId, scheduleIds) in _assignments)
      {
        if (scheduleIds.Count == 0)
          continue;
        var schedules = scheduleIds.Select(id => _schedules[id]).ToList();
        response.ScheduledCameraIds.Add(cameraId);
        if (schedules.Any(schedule => RecordingScheduleEvaluator.IsActive(schedule, now)))
          response.ActiveCameraIds.Add(cameraId);
        foreach (var schedule in schedules)
        {
          var transition = RecordingScheduleEvaluator.NextTransitionUtc(schedule, now);
          if (transition is not null && (next is null || transition < next))
            next = transition;
        }
      }
      if (next is not null)
        response.NextTransition = Timestamp.FromDateTime(DateTime.SpecifyKind(next.Value, DateTimeKind.Utc));
      LastNextTransition = next is null
        ? null
        : new DateTimeOffset(DateTime.SpecifyKind(next.Value, DateTimeKind.Utc));
      return Unary(response);
    }

    public override AsyncUnaryCall<OperationStatus> NotifyCameraRuntimeChangedAsync(
      NotifyCameraRuntimeChangedRequest request, CallOptions options)
    {
      var succeeded = NotifySucceeds;
      Calls.Add((Time.GetUtcNow().UtcDateTime, [.. request.CameraIds], succeeded));
      return Unary(new OperationStatus
      {
        Success = succeeded,
        Message = succeeded ? string.Empty : "publish failed",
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
