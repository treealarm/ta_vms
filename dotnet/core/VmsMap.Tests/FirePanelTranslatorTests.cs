using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Vms.Cfg;
using VmsMap.Adapter;
using VmsMap.Clients;
using VmsMap.Db;
using VmsMap.Domain;
using Xunit;

namespace VmsMap.Tests;

// The fire half of a panel snapshot on the in-memory provider: the panel and zones appear,
// the zone state drives FIRE_* and fire alarms, connection loss is not a fault or a clear, and a
// zone that vanishes from a successful manifest is a fault rather than a deletion.
public class FirePanelTranslatorTests
{
  private const string PanelSource = "fire_panel";
  private const string PanelId = "11111111-1111-1111-1111-111111111111";
  private const string PanelName = "fire panel";
  private const string ZoneName = "zone 101";
  private const string ZoneToken = "1";
  private const string Quiet = FirePanelTranslator.Norm;
  private const string Alarm = FirePanelTranslator.FireAlarm;

  private sealed record Services(
    VmsMapDbContext Db, DeviceEventReconciler Reconciler, Guid Panel, Guid Zone);

  private static Services Create()
  {
    var options = new DbContextOptionsBuilder<VmsMapDbContext>()
      .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
      .Options;

    var db = new VmsMapDbContext(options);
    var map = new MapDb(db);
    var stateService = new StateService(db);
    var states = new StatesUpdateService(stateService, map, db);
    var levels = new LevelService(db);
    var tracks = new TracksUpdateService(map, new TrackService(db, levels), new GeoService(db, levels));
    var updates = new MapUpdateService(db, map, tracks, states);
    var nodes = TestWiring.DeviceNodes(db, map, updates);

    var alarms = TestWiring.Alarms(db, map, states);
    var stateWriter = new ObjectStateWriter(db, stateService, states);
    var eventsWriter = new EventsWriter(db, new EventsService(db, map));
    var faults = new DeviceFaultService(db, alarms);
    var sensorAlarms = TestWiring.SensorAlarms(db, states, map);
    var features = new DeviceFeatureStore(db);
    var cameraTranslator = new CameraDeviceTranslator(
      db, nodes, stateWriter, eventsWriter, new DeviceEventTranslator(),
      new DeviceEventWriter(
        db, stateWriter, eventsWriter, new DeviceEventTranslator(), sensorAlarms,
        NullLogger<DeviceEventWriter>.Instance),
      sensorAlarms, faults, features);
    var genericTranslator = new GenericDeviceTranslator(
      db, nodes.Devices, stateWriter, eventsWriter, faults, features,
      new DeviceStateDictionary(db), NullLogger<GenericDeviceTranslator>.Instance);
    var firePanelTranslator = new FirePanelTranslator(
      db, genericTranslator, new FireAlarmService(db, alarms), stateWriter);
    var reconciler = new DeviceEventReconciler(
      cameraTranslator, genericTranslator, firePanelTranslator);

    return new Services(
      db, reconciler,
      Guid.Parse(DeviceObjectId.For(DeviceObjectId.FirePanelSource, PanelId, DeviceObjectId.DevicePart, string.Empty)),
      Guid.Parse(DeviceObjectId.For(DeviceObjectId.FirePanelSource, PanelId, DeviceObjectId.ZonePart, ZoneToken)));
  }

  private static DeviceSnapshotMessage Snapshot(
    string epoch, DateTimeOffset observedAt, bool reachable, params DeviceSnapshotPartMessage[] parts) =>
    new(PanelSource, PanelId, reachable, observedAt, epoch, null, parts, PanelName);

  private static DeviceSnapshotPartMessage Zone(
    string state, bool present = true, string token = ZoneToken, string name = ZoneName) =>
    new(DeviceObjectId.ZonePart, token, null, null, null, present, name, state);

  private static DateTimeOffset At(int seconds) =>
    new(2026, 12, 8, 12, 0, seconds, TimeSpan.Zero);

  private static async Task<HashSet<string>> States(VmsMapDbContext db, Guid objectId)
  {
    var row = await db.ObjectStates.AsNoTracking().Include(s => s.states)
      .FirstOrDefaultAsync(s => s.id == objectId);
    return row is null
      ? []
      : row.states.Select(v => v.state).ToHashSet(StringComparer.Ordinal);
  }

  [Fact]
  public async Task APanelSnapshotCreatesThePanelZonesStateAndAlarm()
  {
    var s = Create();
    var epoch = Guid.NewGuid().ToString();

    await s.Reconciler.ApplySnapshotUncheckedAsync(Snapshot(epoch, At(1), true, Zone(Alarm)), default);

    var panel = await s.Db.Markers.SingleAsync(m => m.id == s.Panel);
    Assert.Equal(PanelName, panel.name);
    Assert.Null(panel.parent_id);
    Assert.Contains(CameraStateWriter.Connected, await States(s.Db, s.Panel));

    Assert.Contains(FirePanelTranslator.FireAlarm, await States(s.Db, s.Zone));
    Assert.DoesNotContain(CameraStateWriter.Alarm, await States(s.Db, s.Zone));

    var alarm = await s.Db.Alarms.SingleAsync(a =>
      a.object_id == s.Zone && a.source == AlarmSource.Fire);
    Assert.Equal(FireAlarmService.DedupKey("alarm", s.Zone), alarm.dedup_key);
    Assert.Equal(AlarmSeverity.Critical, alarm.severity);
    Assert.Equal(AlarmStatus.Active, alarm.status);

    var events = await s.Db.Events.AsNoTracking().Select(e => e.event_name).ToListAsync();
    Assert.Contains(GenericDeviceTranslator.EventName, events);
  }

  [Fact]
  public async Task QuietReturnsTheFireAlarmWithoutClosingIt()
  {
    var s = Create();
    var epoch = Guid.NewGuid().ToString();

    await s.Reconciler.ApplySnapshotUncheckedAsync(Snapshot(epoch, At(1), true, Zone(Alarm)), default);
    await s.Reconciler.ApplySnapshotUncheckedAsync(Snapshot(epoch, At(2), true, Zone(Quiet)), default);

    Assert.Contains(FirePanelTranslator.Norm, await States(s.Db, s.Zone));
    var alarm = await s.Db.Alarms.SingleAsync(a =>
      a.object_id == s.Zone && a.source == AlarmSource.Fire);
    Assert.Equal(AlarmStatus.Returned, alarm.status);
    Assert.False(alarm.condition_active);
    Assert.Null(alarm.closed_at);
  }

  [Fact]
  public async Task UnreachableMarksThePanelOfflineAndLeavesTheZones()
  {
    var s = Create();
    var epoch = Guid.NewGuid().ToString();

    await s.Reconciler.ApplySnapshotUncheckedAsync(Snapshot(epoch, At(1), true, Zone(Alarm)), default);
    await s.Reconciler.ApplySnapshotUncheckedAsync(Snapshot(epoch, At(2), false), default);

    Assert.Contains(DeviceStateDictionary.Offline, await States(s.Db, s.Panel));
    Assert.DoesNotContain(CameraStateWriter.Connected, await States(s.Db, s.Panel));
    Assert.Contains(FirePanelTranslator.FireAlarm, await States(s.Db, s.Zone));
    Assert.True((await s.Db.DeviceNodes.SingleAsync(n => n.object_id == s.Zone)).present);

    var alarm = await s.Db.Alarms.SingleAsync(a =>
      a.object_id == s.Zone && a.source == AlarmSource.Fire);
    Assert.Equal(AlarmStatus.Active, alarm.status);

    // Unreachable is not the panel reporting a fault, and it is not the zone disappearing.
    Assert.False(await s.Db.Alarms.AnyAsync(a =>
      a.object_id == s.Zone && a.source == AlarmSource.Fault));
  }

  [Fact]
  public async Task RecoveryDoesNotCloseTheFireAlarm()
  {
    var s = Create();
    var epoch = Guid.NewGuid().ToString();

    await s.Reconciler.ApplySnapshotUncheckedAsync(Snapshot(epoch, At(1), true, Zone(Alarm)), default);
    await s.Reconciler.ApplySnapshotUncheckedAsync(Snapshot(epoch, At(2), false), default);
    await s.Reconciler.ApplySnapshotUncheckedAsync(Snapshot(epoch, At(3), true, Zone(Quiet)), default);

    Assert.Contains(CameraStateWriter.Connected, await States(s.Db, s.Panel));
    Assert.DoesNotContain(DeviceStateDictionary.Offline, await States(s.Db, s.Panel));

    var alarm = await s.Db.Alarms.SingleAsync(a =>
      a.object_id == s.Zone && a.source == AlarmSource.Fire);
    Assert.Equal(AlarmStatus.Returned, alarm.status);
    Assert.Null(alarm.closed_at);
  }

  [Fact]
  public async Task AZoneMissingFromTheManifestBecomesAFaultNotADeletion()
  {
    var s = Create();
    var epoch = Guid.NewGuid().ToString();

    await s.Reconciler.ApplySnapshotUncheckedAsync(Snapshot(epoch, At(1), true, Zone(Alarm)), default);
    await s.Reconciler.ApplySnapshotUncheckedAsync(Snapshot(epoch, At(2), true), default);

    var zone = await s.Db.DeviceNodes.SingleAsync(n => n.object_id == s.Zone);
    Assert.False(zone.present);
    Assert.NotNull(await s.Db.Markers.SingleOrDefaultAsync(m => m.id == s.Zone));
    Assert.Contains(
      await s.Db.Alarms.AsNoTracking()
        .Where(a => a.object_id == s.Zone && a.source == AlarmSource.Fault)
        .Select(a => a.status)
        .ToListAsync(),
      status => status == AlarmStatus.Active);

    // The fire row is the operator's to close: the zone vanished, the alarm did not clear.
    Assert.DoesNotContain(FirePanelTranslator.FireAlarm, await States(s.Db, s.Zone));
    var fire = await s.Db.Alarms.SingleAsync(a =>
      a.object_id == s.Zone && a.source == AlarmSource.Fire);
    Assert.Equal(AlarmStatus.Active, fire.status);
  }

  [Fact]
  public async Task AnOlderSnapshotDoesNotOverwriteTheNewerState()
  {
    var s = Create();
    var newer = Guid.NewGuid().ToString();
    var older = Guid.NewGuid().ToString();

    await s.Reconciler.ApplySnapshotUncheckedAsync(Snapshot(newer, At(10), true, Zone(Alarm)), default);
    await s.Reconciler.ApplySnapshotUncheckedAsync(Snapshot(older, At(1), true, Zone(Quiet)), default);

    Assert.Contains(FirePanelTranslator.FireAlarm, await States(s.Db, s.Zone));

    // The state is not the whole story: the stale snapshot's NORM was not an observation either,
    // so it must not have returned the alarm.
    var alarm = await s.Db.Alarms.SingleAsync(a =>
      a.object_id == s.Zone && a.source == AlarmSource.Fire);
    Assert.Equal(AlarmStatus.Active, alarm.status);
    Assert.True(alarm.condition_active);
  }

  [Fact]
  public async Task AnOlderSnapshotCannotRaiseAnAlarmThePanelHasCleared()
  {
    var s = Create();
    var first = Guid.NewGuid().ToString();
    var newest = Guid.NewGuid().ToString();
    var stale = Guid.NewGuid().ToString();

    await s.Reconciler.ApplySnapshotUncheckedAsync(Snapshot(first, At(1), true, Zone(Alarm)), default);
    await s.Reconciler.ApplySnapshotUncheckedAsync(Snapshot(newest, At(5), true, Zone(Quiet)), default);
    // The panel cleared the fire at 5. An observation from 2 that still reports it arrives late:
    // the generic pass drops it, and the fire reconciliation must not run on it either.
    await s.Reconciler.ApplySnapshotUncheckedAsync(Snapshot(stale, At(2), true, Zone(Alarm)), default);

    var alarm = await s.Db.Alarms.SingleAsync(a =>
      a.object_id == s.Zone && a.source == AlarmSource.Fire);
    Assert.Equal(AlarmStatus.Returned, alarm.status);
    Assert.False(alarm.condition_active);
    Assert.DoesNotContain(FirePanelTranslator.FireAlarm, await States(s.Db, s.Zone));
  }

  [Fact]
  public async Task AnOlderSnapshotCannotAddOrRestoreAZoneInTheManifest()
  {
    var s = Create();
    var first = Guid.NewGuid().ToString();
    var newest = Guid.NewGuid().ToString();
    var stale = Guid.NewGuid().ToString();
    var lateToken = "2";
    var lateZone = Guid.Parse(DeviceObjectId.For(DeviceObjectId.FirePanelSource, PanelId, DeviceObjectId.ZonePart, lateToken));

    await s.Reconciler.ApplySnapshotUncheckedAsync(Snapshot(first, At(1), true, Zone(Quiet)), default);
    // The newest manifest no longer lists the zone: its node stays, marked absent.
    await s.Reconciler.ApplySnapshotUncheckedAsync(Snapshot(newest, At(5), true), default);
    // An older snapshot still lists it and also a zone the tree has never seen. Neither may
    // touch the manifest: the panel's cursor rejects the whole snapshot.
    await s.Reconciler.ApplySnapshotUncheckedAsync(
      Snapshot(stale, At(2), true,
        Zone(Quiet), Zone(Quiet, token: lateToken)), default);

    var zone = await s.Db.DeviceNodes.SingleAsync(n => n.object_id == s.Zone);
    Assert.False(zone.present);
    Assert.False(await s.Db.DeviceNodes.AnyAsync(n =>
      n.source_kind == PanelSource && n.source_id == PanelId && n.part_token == lateToken));
    Assert.False(await s.Db.Markers.AnyAsync(m => m.id == lateZone));
  }

  [Fact]
  public async Task AnOlderOfflineSnapshotDoesNotUndoTheRecovery()
  {
    var s = Create();
    var first = Guid.NewGuid().ToString();
    var newest = Guid.NewGuid().ToString();
    var stale = Guid.NewGuid().ToString();

    await s.Reconciler.ApplySnapshotUncheckedAsync(Snapshot(first, At(1), true, Zone(Quiet)), default);
    await s.Reconciler.ApplySnapshotUncheckedAsync(Snapshot(newest, At(10), true, Zone(Quiet)), default);
    await s.Reconciler.ApplySnapshotUncheckedAsync(Snapshot(stale, At(2), false), default);

    var states = await States(s.Db, s.Panel);
    Assert.Contains(CameraStateWriter.Connected, states);
    Assert.DoesNotContain(DeviceStateDictionary.Offline, states);
  }

  [Fact]
  public async Task AZoneMissingAfterAReturnedAlarmStaysReturned()
  {
    var s = Create();
    var epoch = Guid.NewGuid().ToString();

    await s.Reconciler.ApplySnapshotUncheckedAsync(
      Snapshot(epoch, At(1), true, Zone(Alarm)), default);
    await s.Reconciler.ApplySnapshotUncheckedAsync(
      Snapshot(epoch, At(2), true, Zone(Quiet)), default);
    await s.Reconciler.ApplySnapshotUncheckedAsync(Snapshot(epoch, At(3), true), default);

    var alarm = await s.Db.Alarms.SingleAsync(a =>
      a.object_id == s.Zone && a.source == AlarmSource.Fire);
    Assert.Equal(AlarmStatus.Returned, alarm.status);
    Assert.False(alarm.condition_active);
    Assert.DoesNotContain(FirePanelTranslator.FireAlarm, await States(s.Db, s.Zone));
    Assert.True(await s.Db.Alarms.AnyAsync(a =>
      a.object_id == s.Zone && a.source == AlarmSource.Fault && a.status == AlarmStatus.Active));
  }

  [Fact]
  public async Task ARecoveredZoneWritesItsStateAgain()
  {
    var s = Create();
    var epoch = Guid.NewGuid().ToString();

    await s.Reconciler.ApplySnapshotUncheckedAsync(
      Snapshot(epoch, At(1), true, Zone(Alarm)), default);
    await s.Reconciler.ApplySnapshotUncheckedAsync(Snapshot(epoch, At(2), true), default);
    await s.Reconciler.ApplySnapshotUncheckedAsync(
      Snapshot(epoch, At(3), true, Zone(Quiet)), default);

    Assert.True((await s.Db.DeviceNodes.SingleAsync(n => n.object_id == s.Zone)).present);
    Assert.Contains(FirePanelTranslator.Norm, await States(s.Db, s.Zone));
    var alarm = await s.Db.Alarms.SingleAsync(a =>
      a.object_id == s.Zone && a.source == AlarmSource.Fire);
    Assert.Equal(AlarmStatus.Returned, alarm.status);
    Assert.Null(alarm.closed_at);
  }

  [Fact]
  public async Task RecoveryWithoutTheZoneKeepsTheFireAlarmOpen()
  {
    var s = Create();
    var epoch = Guid.NewGuid().ToString();

    await s.Reconciler.ApplySnapshotUncheckedAsync(
      Snapshot(epoch, At(1), true, Zone(Alarm)), default);
    await s.Reconciler.ApplySnapshotUncheckedAsync(Snapshot(epoch, At(2), false), default);
    await s.Reconciler.ApplySnapshotUncheckedAsync(Snapshot(epoch, At(3), true), default);

    var zone = await s.Db.DeviceNodes.SingleAsync(n => n.object_id == s.Zone);
    Assert.False(zone.present);
    var fire = await s.Db.Alarms.SingleAsync(a =>
      a.object_id == s.Zone && a.source == AlarmSource.Fire);
    Assert.Equal(AlarmStatus.Active, fire.status);
    Assert.True(await s.Db.Alarms.AnyAsync(a =>
      a.object_id == s.Zone && a.source == AlarmSource.Fault && a.status == AlarmStatus.Active));
  }

  [Fact]
  public async Task TheSameKindFromAnotherIntegrationDoesNotGetFireSemantics()
  {
    var s = Create();
    var message = Snapshot(Guid.NewGuid().ToString(), At(1), true, Zone(Alarm));
    var summary = new DeviceSummaryInfo(
      PanelId, PanelSource, "other", PanelName, true, Generation: null, ConfigRevision: 0,
      ContainerId: string.Empty);
    var descriptor = new DeviceKindDescriptor
    {
      Kind = PanelSource,
      Integration = "other",
    };
    var context = new DeviceContext(
      summary, descriptor,
      DeviceObjectId.For(PanelSource, PanelId, DeviceObjectId.DevicePart, string.Empty));

    await s.Reconciler.ApplySnapshotAsync(context, message, default);

    // The generic path writes the zone's state; only the (fire_panel, bacnet) pair raises fire
    // alarm rows.
    Assert.False(await s.Db.Alarms.AnyAsync(a => a.source == AlarmSource.Fire));
  }

  [Fact]
  public async Task AnOlderOnlineSnapshotDoesNotUndoTheOutage()
  {
    var s = Create();
    var first = Guid.NewGuid().ToString();
    var newest = Guid.NewGuid().ToString();
    var stale = Guid.NewGuid().ToString();

    await s.Reconciler.ApplySnapshotUncheckedAsync(Snapshot(first, At(1), true, Zone(Quiet)), default);
    await s.Reconciler.ApplySnapshotUncheckedAsync(Snapshot(newest, At(10), false), default);
    await s.Reconciler.ApplySnapshotUncheckedAsync(Snapshot(stale, At(2), true, Zone(Quiet)), default);

    var states = await States(s.Db, s.Panel);
    Assert.Contains(DeviceStateDictionary.Offline, states);
    Assert.DoesNotContain(CameraStateWriter.Connected, states);
  }
}
