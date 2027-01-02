using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using VmsMap.Adapter;
using VmsMap.Clients;
using VmsMap.Db;
using VmsMap.Domain;
using VmsMap.Domain.Arming;

namespace VmsMap.Tests;

// The contact-to-alarm rule: what raises a sensor alarm, what does not, and how a settings change
// or a snapshot repairs a condition that is live while the alarm is missing.
public class SensorAlarmTests
{
  private sealed record Services(
    VmsMapDbContext Db, MapDb Map, AlarmStore Alarms, SensorAlarmService Sensor,
    TestCameraState Arming, string CameraId, string Token, string DatabaseName);

  private const string Token = "1";

  // The two contact positions the rule compares against and records in the journal event.
  private const string TriggerClosed = "closed";
  private const string TriggerOpen = "open";

  private static Services Create(
    DBDeviceObjectSettings? settings = null,
    bool armed = false,
    string? databaseName = null,
    TestCameraState? existingArming = null)
  {
    var name = databaseName ?? Guid.NewGuid().ToString("N");
    var options = new DbContextOptionsBuilder<VmsMapDbContext>()
      .UseInMemoryDatabase(name)
      .Options;

    var db = new VmsMapDbContext(options);
    var map = new MapDb(db);
    var stateService = new StateService(db);
    var states = new StatesUpdateService(stateService, map, db);
    var arming = existingArming ?? new TestCameraState(armed);
    var store = TestWiring.ObjectSettings(db);
    var alarms = TestWiring.Alarms(db, map, states, arming);
    if (settings is not null)
    {
      db.DeviceObjectSettings.Add(settings);
      db.SaveChanges();
    }

    return new Services(
      db, map, alarms,
      // The resolver reads the same settings the rule does: an input's explicit mode must win over
      // the zone in this path too.
      new SensorAlarmService(db, store, TestWiring.Arming(db, arming, store), alarms, map,
        NullLogger<SensorAlarmService>.Instance),
      arming, TestCameras.One, Token, name);
  }

  // A restarted VmsMap: fresh contexts and services over the same persisted store and arming.
  private static Services Restart(Services s) =>
    Create(databaseName: s.DatabaseName, existingArming: s.Arming);

  private static async Task<Guid> DeviceAsync(Services s)
  {
    var camera = Guid.Parse(CameraObjectId.For(s.CameraId));
    var input = Guid.Parse(DeviceObjectId.For(
      DeviceObjectId.CameraSource, s.CameraId, DeviceObjectId.DigitalInputPart, s.Token));

    await s.Map.UpdateHierarchyAsync([
      new BaseMarkerDTO { id = camera.ToString(), name = "camera" },
      new BaseMarkerDTO { id = input.ToString(), parent_id = camera.ToString(), name = "door" },
    ]);

    s.Db.DeviceNodes.Add(TestCameras.DeviceNode(s.CameraId, camera));
    s.Db.DeviceNodes.Add(new DBDeviceNode
    {
      object_id = input,
      source_kind = DeviceObjectId.CameraSource,
      source_id = s.CameraId,
      part_kind = DeviceObjectId.DigitalInputPart,
      part_token = s.Token,
    });
    await s.Db.SaveChangesAsync();
    return input;
  }

  private static DBDeviceObjectSettings AlarmOn(string cameraId, string triggerOn = TriggerClosed) =>
    new()
    {
      object_id = Guid.Parse(DeviceObjectId.For(
        DeviceObjectId.CameraSource, cameraId, DeviceObjectId.DigitalInputPart, Token)),
      arm_mode = ArmMode.Inherit,
      trigger_on = triggerOn,
      alarm_enabled = true,
    };

  /// <summary>VmsCfg's view of the configured input, which the node facade requires before a write.</summary>
  private sealed class ConfiguredInput : IDeviceSettingsSource
  {
    private static DeviceSettingsInfo Info(string cameraId) =>
      new(cameraId, DeviceObjectId.DigitalInputPart, Token, "door");

    public Task<IReadOnlyList<DeviceSettingsInfo>> ListAsync(
      string cameraId, CancellationToken ct) =>
      Task.FromResult<IReadOnlyList<DeviceSettingsInfo>>([Info(cameraId)]);

    public Task<DeviceSettingsInfo?> FindAsync(
      string cameraId, string kind, string token, CancellationToken ct) =>
      Task.FromResult<DeviceSettingsInfo?>(Info(cameraId));

    public Task<IReadOnlyDictionary<string, IReadOnlyList<DeviceSettingsInfo>>> ListManyAsync(
      IReadOnlyCollection<string> cameraIds, CancellationToken ct) =>
      Task.FromResult<IReadOnlyDictionary<string, IReadOnlyList<DeviceSettingsInfo>>>(
        cameraIds.Distinct(StringComparer.Ordinal).ToDictionary(
          id => id, id => (IReadOnlyList<DeviceSettingsInfo>)[Info(id)], StringComparer.Ordinal));

    public void Invalidate(string cameraId) { }
  }

  private static Task<DBAlarm?> Open(VmsMapDbContext db) =>
    db.Alarms.AsNoTracking().Where(a => a.status != AlarmStatus.Closed)
      .OrderByDescending(a => a.raised_at).FirstOrDefaultAsync();

  [Fact]
  public async Task ATriggeredContactOnAnArmedInputRaises()
  {
    var s = Create(AlarmOn(TestCameras.One), armed: true);
    var input = await DeviceAsync(s);

    await s.Sensor.ReconcileAsync(input, s.CameraId, DeviceObjectId.DigitalInputPart, Token, TriggerClosed);

    var alarm = await Open(s.Db);
    Assert.NotNull(alarm);
    Assert.Equal(AlarmSource.Sensor, alarm!.source);
    Assert.Equal(SensorAlarmService.DedupKey(
      DeviceObjectId.CameraSource, s.CameraId, DeviceObjectId.DigitalInputPart, Token),
      alarm.dedup_key);
    Assert.Equal(AlarmSeverity.Warning, alarm.severity);

    var evt = await s.Db.Events.Include(e => e.extra_props)
      .SingleAsync(e => e.event_name == AlarmStore.RaisedEvent);
    Assert.Equal("warning", evt.param0);
    Assert.Equal(TriggerClosed, evt.param1);
  }

  [Fact]
  public async Task AContactThatIsNotTheTriggerReturnsTheAlarmToNormal()
  {
    var s = Create(AlarmOn(TestCameras.One), armed: true);
    var input = await DeviceAsync(s);

    await s.Sensor.ReconcileAsync(input, s.CameraId, DeviceObjectId.DigitalInputPart, Token, TriggerClosed);
    await s.Sensor.ReconcileAsync(input, s.CameraId, DeviceObjectId.DigitalInputPart, Token, TriggerOpen);

    var alarm = await Open(s.Db);
    Assert.NotNull(alarm);
    Assert.Equal(AlarmStatus.Returned, alarm!.status);
    Assert.False(alarm.condition_active);
  }

  [Fact]
  public async Task AnUnknownPolarityRaisesNothing()
  {
    var s = Create(AlarmOn(TestCameras.One), armed: true);
    var input = await DeviceAsync(s);

    await s.Sensor.ReconcileAsync(input, s.CameraId, DeviceObjectId.DigitalInputPart, Token, null);

    Assert.Null(await Open(s.Db));
  }

  [Fact]
  public async Task ADisarmedInputRaisesNothing()
  {
    var s = Create(AlarmOn(TestCameras.One), armed: false);
    var input = await DeviceAsync(s);

    await s.Sensor.ReconcileAsync(input, s.CameraId, DeviceObjectId.DigitalInputPart, Token, TriggerClosed);

    Assert.Null(await Open(s.Db));
  }

  [Fact]
  public async Task ReturningAnInputToItsZoneRechecksThroughTheNodePath()
  {
    var s = Create(AlarmOn(TestCameras.One), armed: true);
    var input = await DeviceAsync(s);
    var nodeArming = TestWiring.NodeArming(s.Db, s.Map, null, s.Arming, new ConfiguredInput());
    var objectId = input.ToString();

    // Explicitly off, then a live contact: no alarm while the input is excluded. The contact is
    // the state a device event would have written; the node path re-reads it on the way back.
    await nodeArming.SetAsync(objectId, ArmMode.Disarmed, "op", default);
    s.Db.ObjectStates.Add(new DBObjectState
    {
      id = input,
      timestamp = DateTime.UtcNow,
      states = [new DBObjectStateValue { id = Guid.NewGuid(), object_id = input, state = "SENSOR_CLOSED" }],
    });
    await s.Db.SaveChangesAsync();
    Assert.Null(await Open(s.Db));

    // Hand it back to the zone. The node facade must derive once, or the live contact would wait
    // for the next snapshot instead of raising now.
    await nodeArming.SetAsync(objectId, ArmMode.Inherit, "op", default);

    var settings = await TestWiring.ObjectSettings(s.Db).GetAsync(objectId, default);
    Assert.Equal(ArmMode.Inherit, settings.Mode);
    Assert.True(settings.AlarmEnabled);
    var resolved = await TestWiring.Arming(s.Db, s.Arming).ResolveAsync(objectId, default);
    Assert.True(resolved!.Armed);
    Assert.NotEmpty(await s.Db.ObjectStates.AsNoTracking().ToListAsync());

    Assert.NotNull(await Open(s.Db));
  }

  [Fact]
  public async Task ARelayNeverAlarms()
  {
    var s = Create(armed: true);
    var input = await DeviceAsync(s);

    await s.Sensor.ReconcileAsync(input, s.CameraId, DeviceObjectId.RelayPart, Token, TriggerClosed);

    Assert.Null(await Open(s.Db));
  }

  [Fact]
  public async Task TurningTheAlarmOffReturnsTheConditionToNormal()
  {
    var s = Create(AlarmOn(TestCameras.One), armed: true);
    var input = await DeviceAsync(s);
    await s.Sensor.ReconcileAsync(input, s.CameraId, DeviceObjectId.DigitalInputPart, Token, TriggerClosed);

    // The operator saves the input with the alarm off: the open row must not stay as if it were.
    await TestWiring.ObjectSettings(s.Db).SetAsync(
      input.ToString(), ArmMode.Inherit, TriggerClosed, false, default);

    await s.Sensor.ReconcileAsync(input, s.CameraId, DeviceObjectId.DigitalInputPart, Token, TriggerClosed);

    Assert.Equal(AlarmStatus.Returned, (await Open(s.Db))!.status);
  }

  [Fact]
  public async Task ArmingAnInputWhoseContactIsAlreadyTriggeredRaisesImmediately()
  {
    var s = Create(AlarmOn(TestCameras.One), armed: false);
    var input = await DeviceAsync(s);

    // The contact is closed on record while the input is disarmed: no alarm yet.
    await s.Db.ObjectStates.AddAsync(new DBObjectState
    {
      id = input,
      timestamp = DateTime.UtcNow,
      states = [new DBObjectStateValue { id = Guid.NewGuid(), object_id = input, state = SensorAlarmService.SensorClosed }],
    });
    await s.Db.SaveChangesAsync();
    await s.Sensor.ReconcileAsync(input, s.CameraId, DeviceObjectId.DigitalInputPart, Token, TriggerClosed);
    Assert.Null(await Open(s.Db));

    // The camera is armed; the reconcile from the settings change finds the condition already true.
    s.Arming.Armed = true;
    await s.Sensor.ReconcileCameraAsync(s.CameraId, default);

    var alarm = await Open(s.Db);
    Assert.NotNull(alarm);
    Assert.Equal(SensorAlarmService.ArmedWithActiveCondition,
      (await s.Db.Events.SingleAsync(e => e.event_name == AlarmStore.RaisedEvent)).param1);
  }

  [Fact]
  public async Task TheRuleRepairsAMissingAlarmAndClearsOneThatNoLongerHolds()
  {
    var s = Create(AlarmOn(TestCameras.One), armed: true);
    var input = await DeviceAsync(s);

    // State on record says closed while no alarm exists: exactly a lost event.
    await s.Db.ObjectStates.AddAsync(new DBObjectState
    {
      id = input,
      timestamp = DateTime.UtcNow,
      states = [new DBObjectStateValue { id = Guid.NewGuid(), object_id = input, state = SensorAlarmService.SensorClosed }],
    });
    await s.Db.SaveChangesAsync();

    await s.Sensor.ReconcileAsync(input, s.CameraId, DeviceObjectId.DigitalInputPart, Token, TriggerClosed);
    Assert.NotNull(await Open(s.Db));

    await s.Sensor.ReconcileAsync(input, s.CameraId, DeviceObjectId.DigitalInputPart, Token, TriggerOpen);
    Assert.Equal(AlarmStatus.Returned, (await Open(s.Db))!.status);
  }

  // ── A zone ────────────────────────────────────────────────────────────────────────────────────

  /// <summary>A space a camera's reference replica stands in, optionally armed. Arms the zone the
  /// way the facade writes it, and answers the space's node id.</summary>
  private static async Task<string> ZoneAsync(Services s, bool armed)
  {
    var space = new BaseMarkerDTO { id = Guid.NewGuid().ToString(), name = "floor" };
    await s.Map.UpdateHierarchyAsync([space]);

    s.Db.Spaces.Add(new DBSpace { object_id = Guid.Parse(space.id!), kind = SpaceKinds.Map });

    var replica = new BaseMarkerDTO
    {
      id = Guid.NewGuid().ToString(),
      name = "camera on the plan",
      parent_id = space.id,
      owner_id = CameraObjectId.For(s.CameraId),
    };
    await s.Map.UpdateHierarchyAsync([replica]);
    s.Db.DevicePlacements.Add(new DBDevicePlacement
    {
      object_id = Guid.Parse(replica.id!),
      device_id = s.CameraId,
      is_reference = true,
    });

    if (armed)
    {
      s.Db.ObjectArming.Add(new DBObjectArming
      {
        object_id = Guid.Parse(space.id!),
        armed = true,
      });
    }

    await s.Db.SaveChangesAsync();
    return space.id!;
  }

  private static async Task StoreContactAsync(Services s, Guid input, string state)
  {
    await s.Db.ObjectStates.AddAsync(new DBObjectState
    {
      id = input,
      timestamp = DateTime.UtcNow,
      states = [new DBObjectStateValue { id = Guid.NewGuid(), object_id = input, state = state }],
    });
    await s.Db.SaveChangesAsync();
  }

  [Fact]
  public async Task ArmingAZoneRaisesForAContactAlreadyInItsTriggerPosition()
  {
    var s = Create(AlarmOn(TestCameras.One), armed: false);
    var input = await DeviceAsync(s);
    await StoreContactAsync(s, input, SensorAlarmService.SensorClosed);

    // The zone is written after the contact closed while nothing was armed: no alarm so far.
    await s.Sensor.ReconcileAsync(input, s.CameraId, DeviceObjectId.DigitalInputPart, Token, TriggerClosed);
    Assert.Null(await Open(s.Db));

    var space = await ZoneAsync(s, armed: true);
    await s.Sensor.ReconcileSpaceAsync(space, default);

    var alarm = await Open(s.Db);
    Assert.NotNull(alarm);
    Assert.Equal(input, alarm!.object_id);
    Assert.Equal(SensorAlarmService.ArmedWithActiveCondition,
      (await s.Db.Events.SingleAsync(e => e.event_name == AlarmStore.RaisedEvent)).param1);
  }

  [Fact]
  public async Task AZoneRaisesNothingForAContactAtRest()
  {
    var s = Create(AlarmOn(TestCameras.One), armed: false);
    var input = await DeviceAsync(s);
    await StoreContactAsync(s, input, SensorAlarmService.SensorOpen);

    var space = await ZoneAsync(s, armed: true);
    await s.Sensor.ReconcileSpaceAsync(space, default);

    Assert.Null(await Open(s.Db));
  }

  [Fact]
  public async Task RepeatingTheZoneRecheckDoesNotDuplicateTheAlarm()
  {
    var s = Create(AlarmOn(TestCameras.One), armed: false);
    var input = await DeviceAsync(s);
    await StoreContactAsync(s, input, SensorAlarmService.SensorClosed);
    var space = await ZoneAsync(s, armed: true);

    await s.Sensor.ReconcileSpaceAsync(space, default);
    await s.Sensor.ReconcileSpaceAsync(space, default);

    Assert.Single(await s.Db.Alarms.Where(a => a.status != AlarmStatus.Closed).ToListAsync());
  }

  [Fact]
  public async Task AnExplicitlyDisarmedInputIgnoresItsArmedZone()
  {
    var settings = AlarmOn(TestCameras.One);
    settings.arm_mode = ArmMode.Disarmed;
    var s = Create(settings, armed: false);
    var input = await DeviceAsync(s);
    await StoreContactAsync(s, input, SensorAlarmService.SensorClosed);

    var space = await ZoneAsync(s, armed: true);
    await s.Sensor.ReconcileSpaceAsync(space, default);

    Assert.Null(await Open(s.Db));
  }

  [Fact]
  public async Task AMissedTransitionIsRepairedByTheSnapshotAfterARestart()
  {
    var s = Create(AlarmOn(TestCameras.One), armed: true);
    var input = await DeviceAsync(s);

    // The closed transition was lost: no alarm exists, but the stored contact says closed.
    await StoreContactAsync(s, input, SensorAlarmService.SensorClosed);
    Assert.Null(await Open(s.Db));

    // VmsMap restarts and its first snapshot reconciles the stored contact.
    var restarted = Restart(s);
    await restarted.Sensor.ReconcileCameraAsync(restarted.CameraId, default);

    var alarm = await Open(restarted.Db);
    Assert.NotNull(alarm);
    Assert.Equal(AlarmStatus.Active, alarm!.status);
    var raisedEvents = await restarted.Db.Events.CountAsync(e => e.event_name == AlarmStore.RaisedEvent);
    Assert.Equal(1, raisedEvents);

    // Another restart with the same snapshot keeps the one alarm and adds no event.
    var again = Restart(restarted);
    await again.Sensor.ReconcileCameraAsync(again.CameraId, default);

    Assert.Equal(1, await again.Db.Events.CountAsync(e => e.event_name == AlarmStore.RaisedEvent));
    Assert.Single(await again.Db.Alarms.Where(a => a.status != AlarmStatus.Closed).ToListAsync());
  }

  [Fact]
  public async Task ASnapshotChangeRetunesTheTriggerAndReturnsTheAlarmThatNoLongerHolds()
  {
    var s = Create(AlarmOn(TestCameras.One, TriggerClosed), armed: true);
    var input = await DeviceAsync(s);
    await StoreContactAsync(s, input, SensorAlarmService.SensorClosed);
    await s.Sensor.ReconcileAsync(input, s.CameraId, DeviceObjectId.DigitalInputPart, Token, TriggerClosed);
    Assert.Equal(AlarmStatus.Active, (await Open(s.Db))!.status);

    // The operator reverses the rule: an open contact is the alarm now. The stored closed contact
    // no longer matches, so the reconcile after the settings change returns the alarm.
    await TestWiring.ObjectSettings(s.Db).SetAsync(
      input.ToString(), ArmMode.Inherit, TriggerOpen, true, default);
    await s.Sensor.ReconcileCameraAsync(s.CameraId, default);
    Assert.Equal(AlarmStatus.Returned, (await Open(s.Db))!.status);

    // A restart keeps the new snapshot, and the contact reaching the new trigger raises again.
    var restarted = Restart(s);
    await restarted.Sensor.ReconcileAsync(
      input, restarted.CameraId, DeviceObjectId.DigitalInputPart, Token, TriggerOpen);

    Assert.Equal(AlarmStatus.Active, (await Open(restarted.Db))!.status);
    Assert.Single(await restarted.Db.Alarms.ToListAsync());
  }

  [Fact]
  public async Task AnUnknownContactDoesNotClearALiveAlarmAcrossARestart()
  {
    var s = Create(AlarmOn(TestCameras.One), armed: true);
    var input = await DeviceAsync(s);
    await s.Sensor.ReconcileAsync(input, s.CameraId, DeviceObjectId.DigitalInputPart, Token, TriggerClosed);
    Assert.Equal(AlarmStatus.Active, (await Open(s.Db))!.status);

    // A snapshot cannot tell the polarity: the live alarm stays standing.
    var restarted = Restart(s);
    await restarted.Sensor.ReconcileAsync(
      input, restarted.CameraId, DeviceObjectId.DigitalInputPart, Token, contact: null);

    Assert.Equal(AlarmStatus.Active, (await Open(restarted.Db))!.status);
    Assert.Single(await restarted.Db.Events.Where(e => e.event_name == AlarmStore.RaisedEvent).ToListAsync());
  }

  [Fact]
  public async Task AReturnedAlarmComesBackWhenTheZoneIsArmedWithTheContactClosedAgain()
  {
    var s = Create(AlarmOn(TestCameras.One), armed: true);
    var input = await DeviceAsync(s);
    await StoreContactAsync(s, input, SensorAlarmService.SensorClosed);

    await s.Sensor.ReconcileAsync(input, s.CameraId, DeviceObjectId.DigitalInputPart, Token, TriggerClosed);
    Assert.Equal(AlarmStatus.Active, (await Open(s.Db))!.status);

    // The contact opens: the condition is gone, the row is a returned alarm.
    await s.Sensor.ReconcileAsync(input, s.CameraId, DeviceObjectId.DigitalInputPart, Token, TriggerOpen);
    Assert.Equal(AlarmStatus.Returned, (await Open(s.Db))!.status);

    // The camera is disarmed while the contact is closed again — nothing to raise — and then a zone
    // is armed over it. The stored contact is the trigger position, so the re-check must fire.
    s.Arming.Armed = false;

    var space = await ZoneAsync(s, armed: true);
    await s.Sensor.ReconcileSpaceAsync(space, default);

    // The returned row is reactivated, not duplicated: the store's dedup key still holds it.
    var alarm = await Open(s.Db);
    Assert.Equal(AlarmStatus.Active, alarm!.status);
    Assert.Single(await s.Db.Alarms.ToListAsync());
  }
}
