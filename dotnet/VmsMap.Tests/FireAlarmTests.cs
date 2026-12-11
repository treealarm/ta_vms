using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using VmsMap.Adapter;
using VmsMap.Db;
using VmsMap.Domain;
using Xunit;

namespace VmsMap.Tests;

// Fire is a condition alarm with its own source and its own states: it never writes ALARM, a
// panel-reported quiet returns it without closing it, and the panel's fault is not the manifest
// fault. FireAlarmService maps the three zone states onto those rows.
public class FireAlarmTests
{
  private const string ZoneName = "zone";
  private const string PanelSource = "fire_panel";
  private const string ZonePart = "zone";
  private const string ZoneToken = "1";
  private const string AlarmKind = "alarm";
  private const string PrealarmKind = "prealarm";
  private const string FaultKind = "fault";
  private const string UnknownState = "supervisory";

  private sealed record Services(
    VmsMapDbContext Db, MapDb Map, AlarmStore Alarms, FireAlarmService Fire);

  private static Services Create()
  {
    var options = new DbContextOptionsBuilder<VmsMapDbContext>()
      .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
      .Options;

    var db = new VmsMapDbContext(options);
    var map = new MapDb(db);
    var states = new StatesUpdateService(new StateService(db), map, db);
    var alarms = TestWiring.Alarms(db, map, states);

    return new Services(db, map, alarms, new FireAlarmService(db, alarms));
  }

  private static async Task<Guid> ZoneAsync(Services s)
  {
    var zone = Guid.NewGuid();
    await s.Map.UpdateHierarchyAsync([
      new BaseMarkerDTO { id = zone.ToString(), name = ZoneName },
    ]);
    s.Db.DeviceNodes.Add(new DBDeviceNode
    {
      object_id = zone,
      source_kind = PanelSource,
      source_id = Guid.NewGuid().ToString(),
      part_kind = ZonePart,
      part_token = ZoneToken,
    });
    await s.Db.SaveChangesAsync();
    return zone;
  }

  private static Task<DBAlarm?> ByDedup(VmsMapDbContext db, Guid zone, string kind) =>
    db.Alarms.AsNoTracking().FirstOrDefaultAsync(a =>
      a.object_id == zone && a.dedup_key == FireAlarmService.DedupKey(kind, zone));

  private static Task<List<DBAlarm>> FireAlarms(VmsMapDbContext db, Guid zone) =>
    db.Alarms.AsNoTracking()
      .Where(a => a.object_id == zone && a.source == AlarmSource.Fire)
      .ToListAsync();

  private static async Task<HashSet<string>> States(VmsMapDbContext db, Guid objectId)
  {
    var row = await db.ObjectStates.AsNoTracking().Include(s => s.states)
      .FirstOrDefaultAsync(s => s.id == objectId);
    return row is null
      ? []
      : row.states.Select(v => v.state).ToHashSet(StringComparer.Ordinal);
  }

  [Fact]
  public async Task RaisingFireWritesItsOwnRowAndNeverAlarm()
  {
    var s = Create();
    var zone = await ZoneAsync(s);

    var outcome = await s.Alarms.RaiseAsync(new RaiseAlarmSpec(
      ObjectId: zone,
      Source: AlarmSource.Fire,
      DedupKey: FireAlarmService.DedupKey(AlarmKind, zone),
      Severity: AlarmSeverity.Critical,
      Trigger: FireAlarmService.AlarmTrigger), default);

    Assert.Equal(AlarmMove.Applied, outcome.Move);
    Assert.Equal(AlarmSource.Fire, outcome.Alarm!.source);
    Assert.Equal(AlarmSeverity.Critical, outcome.Alarm.severity);
    Assert.Equal(AlarmStatus.Active, outcome.Alarm.status);
    Assert.DoesNotContain(CameraStateWriter.Alarm, await States(s.Db, zone));
  }

  [Fact]
  public async Task NormalFireReturnsButNeverCloses()
  {
    var s = Create();
    var zone = await ZoneAsync(s);
    var key = FireAlarmService.DedupKey(AlarmKind, zone);

    await s.Alarms.RaiseAsync(new RaiseAlarmSpec(
      zone, AlarmSource.Fire, key, AlarmSeverity.Critical), default);
    var outcome = await s.Alarms.NormalFireAsync(zone, key, default);

    Assert.Equal(AlarmMove.Applied, outcome.Move);
    Assert.Equal(AlarmStatus.Returned, outcome.Alarm!.status);
    Assert.False(outcome.Alarm.condition_active);
    Assert.NotNull(outcome.Alarm.cleared_at);
    Assert.Null(outcome.Alarm.closed_at);
    Assert.DoesNotContain(CameraStateWriter.Alarm, await States(s.Db, zone));
  }

  [Fact]
  public async Task OrdinaryNormalizationRefusesFire()
  {
    var s = Create();
    var zone = await ZoneAsync(s);
    var key = FireAlarmService.DedupKey(AlarmKind, zone);

    await s.Alarms.RaiseAsync(new RaiseAlarmSpec(
      zone, AlarmSource.Fire, key, AlarmSeverity.Critical), default);
    var outcome = await s.Alarms.NormalAsync(zone, key, default);

    Assert.Equal(AlarmMove.Refused, outcome.Move);
    Assert.Equal(AlarmStatus.Active, (await ByDedup(s.Db, zone, AlarmKind))!.status);
  }

  [Fact]
  public async Task AReturnedFireComesBackAsTheSameRow()
  {
    var s = Create();
    var zone = await ZoneAsync(s);
    var key = FireAlarmService.DedupKey(AlarmKind, zone);

    var raised = await s.Alarms.RaiseAsync(new RaiseAlarmSpec(
      zone, AlarmSource.Fire, key, AlarmSeverity.Critical), default);
    await s.Alarms.NormalFireAsync(zone, key, default);
    var again = await s.Alarms.RaiseAsync(new RaiseAlarmSpec(
      zone, AlarmSource.Fire, key, AlarmSeverity.Critical), default);

    Assert.Equal(AlarmMove.Applied, again.Move);
    Assert.Equal(raised.Alarm!.id, again.Alarm!.id);
    Assert.Equal(AlarmStatus.Active, (await ByDedup(s.Db, zone, AlarmKind))!.status);
    Assert.Single(await FireAlarms(s.Db, zone));
  }

  [Fact]
  public async Task AClosedFireCanBeClosedByTheOperatorAndDoesNotTouchAlarm()
  {
    var s = Create();
    var zone = await ZoneAsync(s);
    var key = FireAlarmService.DedupKey(AlarmKind, zone);

    var raised = await s.Alarms.RaiseAsync(new RaiseAlarmSpec(
      zone, AlarmSource.Fire, key, AlarmSeverity.Critical), default);
    await s.Alarms.NormalFireAsync(zone, key, default);
    var closed = await s.Alarms.CloseAsync(
      raised.Alarm!.id, "operator", AlarmCloseReason.FalseAlarm, "drill", default);

    Assert.Equal(AlarmMove.Applied, closed.Move);
    Assert.Equal(AlarmStatus.Closed, (await ByDedup(s.Db, zone, AlarmKind))!.status);
    Assert.DoesNotContain(CameraStateWriter.Alarm, await States(s.Db, zone));
  }

  [Fact]
  public async Task ThePanelFaultAndTheManifestFaultAreSeparateRows()
  {
    var s = Create();
    var zone = await ZoneAsync(s);

    await s.Alarms.RaiseAsync(new RaiseAlarmSpec(
      zone, AlarmSource.Fire, FireAlarmService.DedupKey(FaultKind, zone),
      AlarmSeverity.Warning), default);
    await s.Alarms.RaiseAsync(new RaiseAlarmSpec(
      zone, AlarmSource.Fault, DeviceFaultService.DedupKey(zone),
      AlarmSeverity.Warning), default);

    var rows = await s.Db.Alarms.AsNoTracking().ToListAsync();
    Assert.Contains(rows, a => a.source == AlarmSource.Fire);
    Assert.Contains(rows, a => a.source == AlarmSource.Fault);
    Assert.DoesNotContain(CameraStateWriter.Alarm, await States(s.Db, zone));
  }

  [Fact]
  public async Task ZoneStateMapsToItsRowAndTheOthersReturn()
  {
    var s = Create();
    var zone = await ZoneAsync(s);

    await s.Fire.ApplyAsync([(zone, FirePanelTranslator.FireAlarm)], default);

    var alarm = await ByDedup(s.Db, zone, AlarmKind);
    Assert.NotNull(alarm);
    Assert.Equal(AlarmSeverity.Critical, alarm!.severity);

    await s.Fire.ApplyAsync([(zone, FirePanelTranslator.FirePrealarm)], default);

    Assert.Equal(AlarmStatus.Returned, (await ByDedup(s.Db, zone, AlarmKind))!.status);
    var prealarm = await ByDedup(s.Db, zone, PrealarmKind);
    Assert.NotNull(prealarm);
    Assert.Equal(AlarmStatus.Active, prealarm!.status);
    Assert.Equal(AlarmSeverity.Warning, prealarm.severity);

    await s.Fire.ApplyAsync([(zone, FirePanelTranslator.Norm)], default);

    var rows = await FireAlarms(s.Db, zone);
    Assert.All(rows, row => Assert.Equal(AlarmStatus.Returned, row.status));
    Assert.DoesNotContain(rows, row => row.condition_active);
  }

  [Fact]
  public async Task AnUnknownStateChangesNothing()
  {
    var s = Create();
    var zone = await ZoneAsync(s);

    await s.Fire.ApplyAsync([(zone, UnknownState)], default);

    Assert.Empty(await FireAlarms(s.Db, zone));
  }
}
