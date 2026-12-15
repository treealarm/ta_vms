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

// Two contracts behind the alarm counters. `UpdateStates` carries the object's full state set and
// replaces it, never merges a delta; changing the `alarm` flag of a state description changes which
// objects alarm and recomputes every affected count. Both are exercised on PostgreSQL because the
// aggregation is SQL over the alarm tables.
[Collection("postgis")]
public class StateContractPostgresTests
{
  private const string ParentName = "parent";
  private const string LeafName = "leaf";
  private const string InfoState = "INFO";
  private const string InfoDescription = "Info";
  private const string InfoColor = "#00FF00";

  private static async Task<(Guid Parent, Guid Leaf, MapDb Map)> TreeAsync(VmsMapDbContext db)
  {
    var map = new MapDb(db);
    var parent = new BaseMarkerDTO { id = Guid.NewGuid().ToString(), name = ParentName };
    var leaf = new BaseMarkerDTO { id = Guid.NewGuid().ToString(), parent_id = parent.id, name = LeafName };
    await map.UpdateHierarchyAsync([parent, leaf]);
    return (Guid.Parse(parent.id!), Guid.Parse(leaf.id!), map);
  }

  private static ObjectStateWriter Writer(VmsMapDbContext db, MapDb map)
  {
    var stateService = new StateService(db);
    var states = new StatesUpdateService(stateService, map, db);
    return new ObjectStateWriter(db, stateService, states);
  }

  [Fact]
  public async Task UpdateStatesReplacesTheFullSetAndTheCountersFollow()
  {
    await using var connection = await MapPostgres.OpenAsync(fresh: true);
    if (connection is null)
      return;

    var db = connection.Db;
    var (parent, leaf, map) = await TreeAsync(db);
    var writer = Writer(db, map);
    var leafId = Utils.ConvertGuidToObjectId(leaf);

    await writer.ChangeAsync(
      leafId, add: [CameraStateWriter.Alarm], remove: [CameraStateWriter.Norm], CancellationToken.None);
    Assert.True(await db.AlarmStates.AnyAsync(a => a.id == leaf && a.alarm));

    // The RPC carries the whole set: an ordinary `NORM` set replaces `ALARM`, it is not merged.
    var states = new StatesUpdateService(new StateService(db), map, db);
    await states.UpdateStates([
      new ObjectStateDTO
      {
        id = leafId,
        states = [CameraStateWriter.Norm],
        timestamp = DateTime.UtcNow,
      },
    ]);

    var stored = await db.ObjectStates.AsNoTracking()
      .Include(s => s.states)
      .SingleAsync(s => s.id == leaf);
    Assert.Equal(
      new[] { CameraStateWriter.Norm },
      stored.states.Select(v => v.state).OrderBy(s => s).ToList());
    Assert.False(await db.AlarmStates.AnyAsync(a => a.id == leaf && a.alarm));
    Assert.Equal(0, (await db.AlarmStates.AsNoTracking().SingleAsync(a => a.id == parent)).children_alarms);
  }

  [Fact]
  public async Task ChangingTheAlarmFlagRecomputesTheCounters()
  {
    await using var connection = await MapPostgres.OpenAsync(fresh: true);
    if (connection is null)
      return;

    var db = connection.Db;
    var (parent, leaf, map) = await TreeAsync(db);
    var writer = Writer(db, map);
    var leafId = Utils.ConvertGuidToObjectId(leaf);

    await writer.SetStatesAsync(leafId, [InfoState], CancellationToken.None);
    Assert.False(await db.AlarmStates.AnyAsync(a => a.id == leaf && a.alarm));

    var states = new StatesUpdateService(new StateService(db), map, db);
    await states.UpdateStateDescrs([
      new ObjectStateDescriptionDTO
      {
        state = InfoState,
        state_descr = InfoDescription,
        state_color = InfoColor,
        alarm = true,
      },
    ]);

    Assert.True(await db.AlarmStates.AnyAsync(a => a.id == leaf && a.alarm));
    Assert.Equal(1, (await db.AlarmStates.AsNoTracking().SingleAsync(a => a.id == parent)).children_alarms);

    // Back to a display-only state: the object stops alarming and the parent stops counting it.
    await states.UpdateStateDescrs([
      new ObjectStateDescriptionDTO
      {
        state = InfoState,
        state_descr = InfoDescription,
        state_color = InfoColor,
        alarm = false,
      },
    ]);

    Assert.False(await db.AlarmStates.AnyAsync(a => a.id == leaf && a.alarm));
    Assert.Equal(0, (await db.AlarmStates.AsNoTracking().SingleAsync(a => a.id == parent)).children_alarms);
  }
}
