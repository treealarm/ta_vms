using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using Microsoft.Extensions.Logging.Abstractions;
using Vms.Cfg;
using VmsSingleton.Scheduling;

namespace VmsSingleton.Tests;

// An expired override was already cleared in VmsCfg before the announcement; the service must
// replay the cameras VmsCfg still reports as pending, including after a restart. The sweep and an
// alarm extension race on the same row, so the fake mirrors the compare-and-swap of
// ClearAlarmOverrideAsync: a deadline renewed after the sweep listed it is not cleared.
public class AlarmOverrideExpiryServiceTests
{
  private const string Camera = "camera-1";
  private const string CameraTwo = "camera-2";
  private const string CameraThree = "camera-3";
  private const string Stream = "main";

  private static DateTimeOffset Utc(
    int year, int month, int day, int hour, int minute, int second = 0) =>
    new(year, month, day, hour, minute, second, TimeSpan.Zero);

  private static DateTime UtcTime(
    int year, int month, int day, int hour, int minute, int second = 0) =>
    Utc(year, month, day, hour, minute, second).UtcDateTime;

  private static AlarmOverrideExpiryService Service(FakeCfg cfg) =>
    new(cfg, NullLogger<AlarmOverrideExpiryService>.Instance, cfg.Time);

  [Fact]
  public async Task PendingCamerasFromAPreviousSweepAreAnnouncedAfterARestart()
  {
    var time = new ManualTimeProvider(Utc(2027, 1, 10, 11, 59));
    var cfg = new FakeCfg(time);
    cfg.Activate(Camera, UtcTime(2027, 1, 10, 12, 0));
    cfg.NotifySucceeds = false;
    var service = Service(cfg);

    time.AdvanceTo(Utc(2027, 1, 10, 12, 0, 1));
    await service.TickAsync(default);
    // The sweep cleared the lease and stored a pending marker; the publish failed, so no ack.
    Assert.Single(cfg.Calls);
    Assert.False(cfg.Calls[0].Succeeded);
    Assert.Empty(cfg.Notifications);
    Assert.Empty(cfg.Acknowledgements);
    var generation = cfg.PendingGeneration(Camera);
    Assert.NotNull(generation);

    // A new process has no in-memory queue; VmsCfg's durable pending list is what replays it.
    cfg.NotifySucceeds = true;
    var restarted = Service(cfg);
    await restarted.RestoreActiveAsync(default);
    await restarted.TickAsync(default);
    Assert.Equal([Camera], Assert.Single(cfg.Notifications));
    Assert.Equal(generation, Assert.Single(cfg.Acknowledgements));
    Assert.Null(cfg.PendingGeneration(Camera));

    await restarted.TickAsync(default);
    Assert.Single(cfg.Notifications);
  }

  [Fact]
  public async Task ActiveOverridesAreRestoredBeforeTheLoopAndARestartReAnnouncesThem()
  {
    var time = new ManualTimeProvider(Utc(2027, 1, 10, 11, 0));
    var cfg = new FakeCfg(time);
    cfg.Activate(Camera, UtcTime(2027, 1, 10, 12, 0));
    var service = Service(cfg);

    await service.RestoreActiveAsync(default);
    await service.TickAsync(default);
    await service.TickAsync(default);

    Assert.Equal([Camera], Assert.Single(cfg.Notifications));
    Assert.Empty(cfg.Acknowledgements);

    var restarted = Service(cfg);
    await restarted.RestoreActiveAsync(default);
    await restarted.TickAsync(default);
    await restarted.TickAsync(default);

    Assert.Equal(2, cfg.Notifications.Count);
    Assert.Equal([Camera], cfg.Notifications.Last());
    Assert.Empty(cfg.Acknowledgements);
  }

  [Fact]
  public async Task ARestartBetweenEveryStepKeepsOneAnnouncementPerTransition()
  {
    var time = new ManualTimeProvider(Utc(2027, 1, 10, 11, 0));
    var cfg = new FakeCfg(time);
    cfg.Activate(Camera, UtcTime(2027, 1, 10, 12, 10));

    var first = Service(cfg);
    await first.RestoreActiveAsync(default);
    await first.TickAsync(default);
    Assert.Equal([Camera], Assert.Single(cfg.Notifications));

    // A fresh process mid-lease re-announces the runtime state it restored.
    time.AdvanceTo(Utc(2027, 1, 10, 12, 5));
    var second = Service(cfg);
    await second.RestoreActiveAsync(default);
    await second.TickAsync(default);
    Assert.Equal(2, cfg.Notifications.Count);

    // Restarted right after the deadline: nothing to restore, the sweep expires and announces.
    time.AdvanceTo(Utc(2027, 1, 10, 12, 10, 1));
    var third = Service(cfg);
    await third.RestoreActiveAsync(default);
    await third.TickAsync(default);
    Assert.Equal(3, cfg.Notifications.Count);
    Assert.Single(cfg.Acknowledgements);

    // One more restart after the expiry acknowledged: nothing left to announce.
    var fourth = Service(cfg);
    await fourth.RestoreActiveAsync(default);
    await fourth.TickAsync(default);
    Assert.Equal(3, cfg.Notifications.Count);
  }

  [Fact]
  public async Task ATimeStepForwardExpiresOnceAndARollbackDoesNotResurrectTheLease()
  {
    var time = new ManualTimeProvider(Utc(2027, 1, 10, 11, 0));
    var cfg = new FakeCfg(time);
    cfg.Activate(Camera, UtcTime(2027, 1, 10, 12, 0));
    var service = Service(cfg);
    await service.RestoreActiveAsync(default);
    await service.TickAsync(default);
    Assert.Single(cfg.Notifications);

    time.AdvanceTo(Utc(2027, 1, 10, 11, 59, 59));
    await service.TickAsync(default);
    Assert.Single(cfg.Notifications);

    // The wall clock jumps past the deadline while monotonic time barely moved.
    time.StepWallClockTo(Utc(2027, 1, 10, 12, 0, 1));
    await service.TickAsync(default);
    Assert.Equal(2, cfg.Notifications.Count);
    Assert.Single(cfg.Acknowledgements);

    // Rolling the wall clock back before the old deadline must not bring the cleared lease back.
    time.StepWallClockTo(Utc(2027, 1, 10, 11, 30));
    var restarted = Service(cfg);
    await restarted.RestoreActiveAsync(default);
    await restarted.TickAsync(default);
    Assert.Equal(2, cfg.Notifications.Count);
    Assert.Single(cfg.Acknowledgements);
    Assert.False(cfg.HasActiveLease(Camera));
  }

  [Fact]
  public async Task TheDeadlineIsAbsoluteUtcAcrossMidnightAndTheDstTransition()
  {
    // New York springs forward at 07:00 UTC on 2027-03-14; the lease ends at 07:30 UTC, which is
    // 03:30 EDT. Midnight and the local clock shift do not move the absolute UTC deadline.
    var time = new ManualTimeProvider(Utc(2027, 3, 14, 4, 0));
    var cfg = new FakeCfg(time);
    cfg.Activate(Camera, UtcTime(2027, 3, 14, 7, 30));
    var service = Service(cfg);
    await service.RestoreActiveAsync(default);
    await service.TickAsync(default);
    Assert.Single(cfg.Notifications);

    time.AdvanceTo(Utc(2027, 3, 14, 6, 59, 59));
    await service.TickAsync(default);
    Assert.Single(cfg.Notifications);

    time.AdvanceTo(Utc(2027, 3, 14, 7, 0));
    await service.TickAsync(default);
    Assert.Single(cfg.Notifications);

    // The deadline comparison is strict: the lease is still active at the exact deadline.
    time.AdvanceTo(Utc(2027, 3, 14, 7, 30));
    await service.TickAsync(default);
    Assert.Single(cfg.Notifications);

    time.AdvanceTo(Utc(2027, 3, 14, 7, 30, 1));
    await service.TickAsync(default);
    Assert.Equal(2, cfg.Notifications.Count);
    Assert.Single(cfg.Acknowledgements);
  }

  [Fact]
  public async Task AConcurrentExtensionDuringASweepKeepsTheRenewedLease()
  {
    var time = new ManualTimeProvider(Utc(2027, 1, 10, 11, 59));
    var cfg = new FakeCfg(time);
    cfg.Activate(Camera, UtcTime(2027, 1, 10, 12, 0));
    var service = Service(cfg);

    // The sweep lists the expired row, then an alarm re-fires and extends the same lease before
    // the compare-and-swap clear runs: the clear must see the renewed deadline and skip the row.
    cfg.BeforeSweepClear = () => cfg.Activate(Camera, UtcTime(2027, 1, 10, 12, 10));
    time.AdvanceTo(Utc(2027, 1, 10, 12, 0, 1));
    await service.TickAsync(default);

    Assert.Empty(cfg.Notifications);
    Assert.Empty(cfg.Acknowledgements);
    Assert.True(cfg.HasActiveLease(Camera));
    Assert.Null(cfg.PendingGeneration(Camera));

    // Once the extended lease really elapses it is expired and announced exactly once.
    cfg.BeforeSweepClear = null;
    time.AdvanceTo(Utc(2027, 1, 10, 12, 10, 1));
    await service.TickAsync(default);
    Assert.Equal([Camera], Assert.Single(cfg.Notifications));
    Assert.Single(cfg.Acknowledgements);
  }

  [Fact]
  public async Task ANewLeaseAfterExpiryIsNotClearedByTheOldAcknowledgement()
  {
    var time = new ManualTimeProvider(Utc(2027, 1, 10, 11, 59));
    var cfg = new FakeCfg(time);
    cfg.Activate(Camera, UtcTime(2027, 1, 10, 12, 0));
    var service = Service(cfg);

    // Expiry clears the lease; the publish fails so the old generation stays pending.
    cfg.NotifySucceeds = false;
    time.AdvanceTo(Utc(2027, 1, 10, 12, 0, 1));
    await service.TickAsync(default);
    var firstGeneration = cfg.PendingGeneration(Camera);
    Assert.NotNull(firstGeneration);

    // A new alarm starts a fresh lease while the old announcement is still pending.
    cfg.Activate(Camera, UtcTime(2027, 1, 10, 12, 20));
    Assert.True(cfg.HasActiveLease(Camera));
    cfg.NotifySucceeds = true;
    await service.TickAsync(default);
    Assert.Equal([Camera], Assert.Single(cfg.Notifications));
    Assert.Equal(firstGeneration, Assert.Single(cfg.Acknowledgements));
    Assert.True(cfg.HasActiveLease(Camera));
    Assert.Null(cfg.PendingGeneration(Camera));

    // The new lease keeps running until its own deadline, then expires with a new generation.
    time.AdvanceTo(Utc(2027, 1, 10, 12, 19, 59));
    await service.TickAsync(default);
    Assert.Single(cfg.Notifications);

    time.AdvanceTo(Utc(2027, 1, 10, 12, 20, 1));
    await service.TickAsync(default);
    Assert.Equal(2, cfg.Notifications.Count);
    Assert.Equal(2, cfg.Acknowledgements.Count);
    Assert.NotEqual(cfg.Acknowledgements[0], cfg.Acknowledgements[1]);
    Assert.False(cfg.HasActiveLease(Camera));
  }

  [Fact]
  public async Task ASnapshotChangeReplacesTheActiveLeasesRestoredByARestart()
  {
    var time = new ManualTimeProvider(Utc(2027, 1, 10, 11, 0));
    var cfg = new FakeCfg(time);
    cfg.Activate(Camera, UtcTime(2027, 1, 10, 12, 0));
    cfg.Activate(CameraTwo, UtcTime(2027, 1, 10, 12, 0));

    // A new local configuration snapshot drops camera-1's stream and brings camera-3's lease.
    cfg.ReplaceSnapshot(new Dictionary<string, DateTime>
    {
      [CameraTwo] = UtcTime(2027, 1, 10, 12, 0),
      [CameraThree] = UtcTime(2027, 1, 10, 12, 0),
    });
    var restarted = Service(cfg);
    await restarted.RestoreActiveAsync(default);
    await restarted.TickAsync(default);

    var announced = Assert.Single(cfg.Notifications);
    Assert.Equal([CameraTwo, CameraThree],
      announced.OrderBy(id => id, StringComparer.Ordinal));
  }

  private sealed class FakeCfg(ManualTimeProvider time) : CfgService.CfgServiceClient
  {
    private readonly Dictionary<string, DateTime> _leases = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ulong> _pending = new(StringComparer.Ordinal);
    private ulong _generation;

    public ManualTimeProvider Time { get; } = time;
    public List<(DateTime AtUtc, IReadOnlyList<string> CameraIds, bool Succeeded)> Calls { get; } = [];
    public List<IReadOnlyList<string>> Notifications =>
      Calls.Where(c => c.Succeeded).Select(c => c.CameraIds).ToList();
    public List<ulong> Acknowledgements { get; } = [];
    public bool NotifySucceeds { get; set; } = true;
    public bool AckSucceeds { get; set; } = true;
    public Action? BeforeSweepClear { get; set; }

    public void Activate(string cameraId, DateTime until)
    {
      var now = Time.GetUtcNow().UtcDateTime;
      if (until <= now)
        return;
      if (_leases.TryGetValue(cameraId, out var existing) && existing >= until)
        return;
      _leases[cameraId] = until;
    }

    public void ReplaceSnapshot(IReadOnlyDictionary<string, DateTime> leases)
    {
      _leases.Clear();
      foreach (var (cameraId, until) in leases)
        _leases[cameraId] = until;
    }

    public bool HasActiveLease(string cameraId) => _leases.ContainsKey(cameraId);

    public ulong? PendingGeneration(string cameraId) =>
      _pending.TryGetValue(cameraId, out var generation) ? generation : null;

    public override AsyncUnaryCall<ExpireAlarmOverridesResponse> ExpireAlarmOverridesAsync(
      Empty request, CallOptions options)
    {
      var listed = _leases
        .Where(pair => pair.Value < Time.GetUtcNow().UtcDateTime)
        .Select(pair => pair.Key)
        .ToList();
      BeforeSweepClear?.Invoke();

      var response = new ExpireAlarmOverridesResponse();
      foreach (var cameraId in listed)
      {
        // ClearAlarmOverrideAsync compare-and-swaps on the deadline: a lease renewed after it was
        // listed is no longer expired and stays in force.
        if (!_leases.TryGetValue(cameraId, out var until)
            || until >= Time.GetUtcNow().UtcDateTime)
          continue;
        _leases.Remove(cameraId);
        var generation = ++_generation;
        _pending[cameraId] = generation;
        response.Expired.Add(new ExpiredAlarmOverride
        {
          CameraId = cameraId,
          StreamName = Stream,
        });
      }
      foreach (var (cameraId, generation) in _pending)
      {
        response.Pending.Add(new PendingAlarmOverride
        {
          CameraId = cameraId,
          Generation = generation,
        });
      }
      return Unary(response);
    }

    public override AsyncUnaryCall<ActiveAlarmOverridesResponse> GetActiveAlarmOverridesAsync(
      Empty request, CallOptions options)
    {
      var now = Time.GetUtcNow().UtcDateTime;
      var response = new ActiveAlarmOverridesResponse();
      foreach (var (cameraId, until) in _leases)
      {
        if (until <= now)
          continue;
        response.Overrides.Add(new ActiveAlarmOverride
        {
          CameraId = cameraId,
          StreamName = Stream,
          Until = Timestamp.FromDateTime(DateTime.SpecifyKind(until, DateTimeKind.Utc)),
        });
      }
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

    public override AsyncUnaryCall<OperationStatus> AcknowledgeAlarmOverrideExpiryAsync(
      AcknowledgeAlarmOverrideExpiryRequest request, CallOptions options)
    {
      if (!AckSucceeds)
        return Unary(new OperationStatus { Success = false, Message = "ack failed" });
      foreach (var pending in request.Pending)
      {
        Acknowledgements.Add(pending.Generation);
        if (_pending.TryGetValue(pending.CameraId, out var current)
            && current == pending.Generation)
          _pending.Remove(pending.CameraId);
      }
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
