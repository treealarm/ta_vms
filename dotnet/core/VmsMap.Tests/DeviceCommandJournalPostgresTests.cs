using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using VmsMap.Db;
using VmsMap.Domain;
using VmsMap.Domain.Control;

namespace VmsMap.Tests;

// The journal is written through the one event writer, so a command attempt must end up as an
// ordinary row with its own id. A fake journal cannot catch a missing id, which is what the
// writer rejects before anything reaches the database.
[Collection("postgis")]
public class DeviceCommandJournalPostgresTests
{
  private const string NodeName = "sensor";
  private const string DeviceId = "sensor-1";
  private const string SourceKind = "test_sensor";
  private const string CommandId = "set_value";
  private const string Outcome = "accepted";
  private const string RequestId = "request-1";
  private const string User = "admin";
  private const string ResultJson = "{\"value\":42}";

  [Fact]
  public async Task AnAttemptBecomesAnEventRowWithItsDeviceAndUser()
  {
    await using var connection = await MapPostgres.OpenAsync(fresh: true);
    if (connection is null)
      return;

    var db = connection.Db;
    var map = new MapDb(db);
    var node = new BaseMarkerDTO { name = NodeName };
    await map.UpdateHierarchyAsync([node]);
    var nodeId = Guid.Parse(node.id!);

    var journal = new EventsDeviceCommandJournal(
      new EventsWriter(db, new EventsService(db, map)));
    await journal.WriteAsync(
      new DeviceCommandEntry(
        nodeId.ToString(), DeviceId, SourceKind, CommandId, Outcome, RequestId, User,
        null, ResultJson),
      CancellationToken.None);

    var entry = await db.Events.AsNoTracking()
      .Include(databaseEvent => databaseEvent.extra_props)
      .SingleAsync(databaseEvent => databaseEvent.event_name == EventsDeviceCommandJournal.EventName);
    Assert.Equal(nodeId, entry.object_id);
    Assert.Equal(CommandId, entry.param0);
    Assert.Equal(Outcome, entry.param1);

    var props = entry.extra_props.ToDictionary(prop => prop.prop_name!, prop => prop.str_val);
    Assert.Equal(DeviceId, props["device_id"]);
    Assert.Equal(SourceKind, props["source_kind"]);
    Assert.Equal(RequestId, props["request_id"]);
    Assert.Equal(User, props["user"]);
    Assert.Equal(ResultJson, props["result"]);
  }
}
