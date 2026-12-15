using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using VmsMap.Adapter;
using VmsMap.Db;
using VmsMap.Domain;
using VmsMap.Domain.Arming;

namespace VmsMap.Tests;

// The release D2 end of the D1 import: the map's device_object_settings rows, seeded the way the
// D1 importer left them, keep deciding the camera's effective flag and an input's alarm rule
// once VmsCfg no longer carries the legacy columns.
public class D2UpgradeScenarioTests
{
  private const string CameraId = "94681efe-57da-5093-b420-1bed3b28dae8";
  private const string InputToken = "1";
  private const string TriggerClosed = "closed";

  [Fact]
  public async Task SettingsImportedByD1DriveArmingAndAlarmsAfterD2()
  {
    var options = new DbContextOptionsBuilder<VmsMapDbContext>()
      .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
      .Options;
    await using var db = new VmsMapDbContext(options);
    var map = new MapDb(db);
    var states = new StatesUpdateService(new StateService(db), map, db);
    var levels = new LevelService(db);
    var tracks = new TracksUpdateService(map, new TrackService(db, levels), new GeoService(db, levels));
    var updates = new MapUpdateService(db, map, tracks, states);
    var nodes = TestWiring.DeviceNodes(db, map, updates);
    var store = TestWiring.ObjectSettings(db);
    var cameraState = new TestCameraState();
    var cfg = new TestWiring.TestCfgArmingWriter(cameraState);

    var inputId = (await nodes.EnsureAsync(
      DeviceObjectId.CameraSource, CameraId, DeviceObjectId.DigitalInputPart, InputToken,
      default))!;
    var cameraObjectId = CameraObjectId.For(CameraId);

    // What the D1 import wrote: SeedAsync is the write the importer used, so existing rows are
    // never overwritten and a later operator decision stays in charge.
    await store.SeedAsync(cameraObjectId, ArmMode.Armed, null, false, default);
    await store.SeedAsync(inputId, ArmMode.Armed, TriggerClosed, true, default);

    var rows = await db.DeviceObjectSettings.AsNoTracking().ToListAsync();
    Assert.Equal(2, rows.Count);
    var cameraRow = rows.Single(r => r.object_id == Guid.Parse(cameraObjectId));
    Assert.Equal(ArmMode.Armed, cameraRow.arm_mode);
    Assert.Null(cameraRow.trigger_on);
    Assert.False(cameraRow.alarm_enabled);
    var inputRow = rows.Single(r => r.object_id == Guid.Parse(inputId));
    Assert.Equal(ArmMode.Armed, inputRow.arm_mode);
    Assert.Equal(TriggerClosed, inputRow.trigger_on);
    Assert.True(inputRow.alarm_enabled);

    var arming = TestWiring.Arming(db, cameraState, store);
    var cameraArming = await arming.ResolveAsync(cameraObjectId, default);
    Assert.True(cameraArming!.Armed);
    Assert.Equal(EffectiveArmingResolver.Explicit, cameraArming.Source);
    var inputArming = await arming.ResolveAsync(inputId, default);
    Assert.True(inputArming!.Armed);
    Assert.Equal(EffectiveArmingResolver.Explicit, inputArming.Source);

    var reconciler = TestWiring.CameraArming(db, map, cameraState, cfg);
    Assert.True(await reconciler.ReconcileAsync(CameraId, default));
    Assert.True(cameraState.Armed);
    Assert.Contains((CameraId, true), cfg.CameraFlags);

    var sensor = TestWiring.SensorAlarms(db, states, map, cameraState, store);
    await sensor.ReconcileAsync(
      Guid.Parse(inputId), CameraId, DeviceObjectId.DigitalInputPart, InputToken, TriggerClosed);

    var alarm = await db.Alarms.AsNoTracking()
      .Where(a => a.status != AlarmStatus.Closed)
      .OrderByDescending(a => a.raised_at)
      .FirstOrDefaultAsync();
    Assert.NotNull(alarm);
    Assert.Equal(AlarmSource.Sensor, alarm!.source);
    Assert.Equal(
      SensorAlarmService.DedupKey(
        DeviceObjectId.CameraSource, CameraId, DeviceObjectId.DigitalInputPart, InputToken),
      alarm.dedup_key);
  }
}
