using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using VmsMap.Db;
using VmsMap.Domain;

namespace VmsMap.Tests;

// The journal and closed alarms belong to the device, not to the tree row that stands for it.
// Deleting the node keeps them, live state and open alarms go, and a restored id picks the history
// up again. PostgreSQL only: the dropped foreign keys and the partial dedup index are the point.
[Collection("postgis")]
public class DeviceHistoryRetentionPostgresTests
{
  private const string NodeName = "panel";
  private const string EventName = "device_state";
  private const string SourceProp = "source_id";
  private const string SourceId = "panel-1";
  private const string DedupKey = "part:1";
  private const string SensorSource = "sensor";
  private const string WarningSeverity = "warning";
  private const string SystemUser = "system";
  private const string OpenState = "OPEN";

  [Fact]
  public async Task DeletingANodeKeepsTheJournalAndClosedAlarmsButNotLiveState()
  {
    await using var connection = await MapPostgres.OpenAsync(fresh: true);
    if (connection is null)
      return;

    var db = connection.Db;
    var map = new MapDb(db);
    var nodeId = await CreateNodeAsync(db, map);
    await SeedAsync(db, nodeId);

    await map.RemoveAsync([Utils.ConvertGuidToObjectId(nodeId)]);

    Assert.Equal(0, await db.Markers.CountAsync());
    Assert.Equal(0, await db.ObjectStates.CountAsync());
    Assert.Equal(0, await db.AlarmStates.CountAsync());

    var journal = await db.Events.AsNoTracking()
      .Include(databaseEvent => databaseEvent.extra_props)
      .SingleAsync();
    Assert.Equal(nodeId, journal.object_id);
    var prop = Assert.Single(journal.extra_props);
    Assert.Equal(SourceId, prop.str_val);

    var alarm = Assert.Single(await db.Alarms.AsNoTracking().ToListAsync());
    Assert.Equal(AlarmStatus.Closed, alarm.status);
  }

  [Fact]
  public async Task ARestoredNodeGetsItsHistoryAndMayRaiseTheSameDedupKey()
  {
    await using var connection = await MapPostgres.OpenAsync(fresh: true);
    if (connection is null)
      return;

    var db = connection.Db;
    var map = new MapDb(db);
    var nodeId = await CreateNodeAsync(db, map);
    await SeedAsync(db, nodeId);
    await map.RemoveAsync([Utils.ConvertGuidToObjectId(nodeId)]);

    // Recreating the device with the same id recreates its deterministic node id; the open alarm
    // with the same dedup_key must not collide with the closed record left behind.
    db.ChangeTracker.Clear();
    db.Markers.Add(new DBMarker { id = nodeId, name = NodeName });
    db.Alarms.Add(Alarm(nodeId, AlarmStatus.Active));
    await db.SaveChangesAsync();

    Assert.Equal(1, await db.Events.AsNoTracking()
      .CountAsync(databaseEvent => databaseEvent.object_id == nodeId));
    Assert.Equal(2, await db.Alarms.AsNoTracking().CountAsync());
  }

  private static async Task<Guid> CreateNodeAsync(VmsMapDbContext db, MapDb map)
  {
    var node = new BaseMarkerDTO { name = NodeName };
    await map.UpdateHierarchyAsync([node]);
    return Guid.Parse(node.id!);
  }

  private static async Task SeedAsync(VmsMapDbContext db, Guid nodeId)
  {
    var eventId = Guid.NewGuid();
    db.Events.Add(new DBEvent
    {
      id = eventId,
      object_id = nodeId,
      event_name = EventName,
      timestamp = DateTime.UtcNow,
      extra_props =
      [
        new EventProp
        {
          id = Guid.NewGuid(),
          owner_id = eventId,
          prop_name = SourceProp,
          str_val = SourceId,
        },
      ],
    });
    db.ObjectStates.Add(new DBObjectState
    {
      id = nodeId,
      timestamp = DateTime.UtcNow,
      states =
      [
        new DBObjectStateValue
        {
          id = Guid.NewGuid(),
          object_id = nodeId,
          state = OpenState,
        },
      ],
    });
    db.AlarmStates.Add(new DBAlarmState { id = nodeId, alarm = true });
    db.Alarms.AddRange(Alarm(nodeId, AlarmStatus.Active), Alarm(nodeId, AlarmStatus.Closed));
    await db.SaveChangesAsync();
  }

  private static DBAlarm Alarm(Guid nodeId, string status)
  {
    var closed = status == AlarmStatus.Closed;
    return new DBAlarm
    {
      id = Guid.NewGuid(),
      object_id = nodeId,
      source = SensorSource,
      dedup_key = DedupKey,
      condition_active = !closed,
      status = status,
      severity = WarningSeverity,
      raised_at = DateTime.UtcNow,
      cleared_at = closed ? DateTime.UtcNow : null,
      closed_at = closed ? DateTime.UtcNow : null,
      closed_by = closed ? SystemUser : null,
    };
  }
}
