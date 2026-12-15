using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using VmsMap.Adapter;
using VmsMap.Db;
using VmsMap.Domain;

namespace VmsMap.Tests;

// The current baseline: one camera-state lock for the whole deployment, one alarm lock for the
// aggregation. These tests pin what that buys today — independent objects serialise, two writers of
// one object keep both states, and overlapping batches run one after the other. They are the
// reference for the narrowing decision: if M3 narrows camera-state, the first test changes with it.
[Collection("postgis")]
public class CameraStateRacePostgresTests
{
  private const string ParentName = "parent";
  private const string LeafAName = "leaf a";
  private const string LeafBName = "leaf b";
  private const string LeafCName = "leaf c";
  private const string InfoState = "INFO";
  private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

  private static async Task<(Guid Parent, Guid A, Guid B, Guid C, MapDb Map)> TreeAsync(VmsMapDbContext db)
  {
    var map = new MapDb(db);
    var parent = new BaseMarkerDTO { id = Guid.NewGuid().ToString(), name = ParentName };
    var a = new BaseMarkerDTO { id = Guid.NewGuid().ToString(), parent_id = parent.id, name = LeafAName };
    var b = new BaseMarkerDTO { id = Guid.NewGuid().ToString(), parent_id = parent.id, name = LeafBName };
    var c = new BaseMarkerDTO { id = Guid.NewGuid().ToString(), parent_id = parent.id, name = LeafCName };
    await map.UpdateHierarchyAsync([parent, a, b, c]);
    return (Guid.Parse(parent.id!), Guid.Parse(a.id!), Guid.Parse(b.id!), Guid.Parse(c.id!), map);
  }

  private static ObjectStateWriter Writer(VmsMapDbContext db, MapDb map)
  {
    var stateService = new StateService(db);
    var states = new StatesUpdateService(stateService, map, db);
    return new ObjectStateWriter(db, stateService, states);
  }

  private static async Task<List<string>> StatesAsync(VmsMapDbContext db, Guid id)
  {
    var row = await db.ObjectStates.AsNoTracking()
      .Include(s => s.states)
      .SingleAsync(s => s.id == id);
    return row.states.Select(v => v.state).OrderBy(s => s, StringComparer.Ordinal).ToList();
  }

  private static ObjectStateDTO FullSet(Guid id, params string[] states) => new()
  {
    id = Utils.ConvertGuidToObjectId(id),
    states = states.ToList(),
    timestamp = DateTime.UtcNow,
  };

  [Fact]
  public async Task IndependentObjectsSerialiseOnTheGlobalCameraStateLock()
  {
    await using var race = await MapRace.OpenAsync(fresh: true);
    if (race is null)
      return;

    var (_, a, b, _, map) = await TreeAsync(race.First);
    var first = Writer(race.First, map);
    var second = Writer(race.Second, new MapDb(race.Second));

    race.StopAfter("camera-state", sql =>
      sql.Contains("pg_advisory_xact_lock", StringComparison.OrdinalIgnoreCase));

    var one = Task.Run(() => first.ChangeAsync(
      Utils.ConvertGuidToObjectId(a), add: [CameraStateWriter.Alarm], remove: [], CancellationToken.None));
    await race.ReachedAsync("camera-state");

    var two = Task.Run(() => second.ChangeAsync(
      Utils.ConvertGuidToObjectId(b), add: [CameraStateWriter.Alarm], remove: [], CancellationToken.None));

    // Different objects, one deployment-wide key: the second write waits although it touches
    // nothing the first one touches. This is the cost M3 decides about.
    Assert.True(
      await race.WaitForAdvisoryWaiterAsync(MapLocks.CameraState, Timeout),
      "two independent objects did not serialise on the global camera-state lock");

    race.Release("camera-state");
    await Task.WhenAll(one, two);

    Assert.Equal(new[] { CameraStateWriter.Alarm }, await StatesAsync(race.First, a));
    Assert.Equal(new[] { CameraStateWriter.Alarm }, await StatesAsync(race.First, b));
  }

  [Fact]
  public async Task TwoWritersOfOneObjectKeepBothStates()
  {
    await using var race = await MapRace.OpenAsync(fresh: true);
    if (race is null)
      return;

    var (_, a, _, _, map) = await TreeAsync(race.First);
    var first = Writer(race.First, map);
    var second = Writer(race.Second, new MapDb(race.Second));

    await Task.WhenAll(
      first.ChangeAsync(
        Utils.ConvertGuidToObjectId(a), add: [CameraStateWriter.Alarm], remove: [], CancellationToken.None),
      second.ChangeAsync(
        Utils.ConvertGuidToObjectId(a), add: [InfoState], remove: [], CancellationToken.None));

    // The read-modify-write is serialised: the second writer sees the first's set and adds to it.
    Assert.Equal(
      new[] { CameraStateWriter.Alarm, InfoState }.OrderBy(s => s, StringComparer.Ordinal),
      await StatesAsync(race.First, a));
  }

  [Fact]
  public async Task OverlappingBatchesSerialiseOnTheAlarmLock()
  {
    await using var race = await MapRace.OpenAsync(fresh: true);
    if (race is null)
      return;

    var (parent, a, b, c, map) = await TreeAsync(race.First);
    var firstStates = new StatesUpdateService(new StateService(race.First), map, race.First);
    var secondMap = new MapDb(race.Second);
    var secondStates = new StatesUpdateService(new StateService(race.Second), secondMap, race.Second);

    race.StopAfter("alarm", sql =>
      sql.Contains("pg_advisory_xact_lock", StringComparison.OrdinalIgnoreCase));

    var first = Task.Run(() => firstStates.UpdateStates([
      FullSet(a, InfoState),
      FullSet(b, CameraStateWriter.Alarm),
    ]));
    await race.ReachedAsync("alarm");

    // The batches overlap on `b`: the second one must not write while the first is still inside.
    var second = Task.Run(() => secondStates.UpdateStates([
      FullSet(b, CameraStateWriter.Norm),
      FullSet(c, CameraStateWriter.Alarm),
    ]));

    Assert.True(
      await race.WaitForAdvisoryWaiterAsync(MapLocks.Alarm, Timeout),
      "overlapping batches did not serialise on the alarm lock");

    race.Release("alarm");
    await Task.WhenAll(first, second);

    Assert.Equal(new[] { InfoState }, await StatesAsync(race.First, a));
    Assert.Equal(new[] { CameraStateWriter.Norm }, await StatesAsync(race.First, b));
    Assert.Equal(new[] { CameraStateWriter.Alarm }, await StatesAsync(race.First, c));

    var alarmed = 0;
    foreach (var id in new[] { a, b, c })
    {
      if ((await race.First.AlarmStates.AsNoTracking()
            .SingleOrDefaultAsync(s => s.id == id))?.alarm == true)
        alarmed++;
    }

    var parentRow = await race.First.AlarmStates.AsNoTracking().SingleAsync(s => s.id == parent);
    Assert.Equal(alarmed, parentRow.children_alarms);
  }
}
