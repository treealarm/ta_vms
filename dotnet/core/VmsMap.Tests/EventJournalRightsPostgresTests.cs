using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;
using VmsMap.Db;
using VmsMap.Domain;

namespace VmsMap.Tests;

// The journal's rights filter on a real PostgreSQL: the SQL translation of the scope, the
// count+1 page, equal timestamps, and the repeatable-read snapshot that makes Exclude and All
// safe against a node created mid-read. Enabled by VMS_MAP_TEST_DSN; without it every test
// returns, like the other Postgres tests.
[Collection("postgis")]
public class EventJournalRightsPostgresTests
{
  private const string AliceName = "alice";
  private const string BobName = "bob";
  private const string CameraName = "camera";
  private const string HiddenName = "hidden camera";
  private const string SensorName = "sensor";
  private const string HiddenEventName = "hidden";
  private const string PanelName = "panel";
  private const string ZoneName = "zone";
  private const string PictureName = "panel picture";
  private const string PanelSource = "fire_panel";
  private const string PanelSourceId = "11111111-1111-1111-1111-111111111111";
  private const string ZoneToken = "1";
  private const int PageSize = 2;

  private static CallerContext Caller(string user = AliceName) =>
    new(user, [], Unrestricted: false);

  private static async Task<Guid> NodeAsync(
    VmsMapDbContext db, string name, Guid? parentId = null)
  {
    var id = Guid.NewGuid();
    db.Markers.Add(new DBMarker { id = id, name = name, parent_id = parentId });
    await db.SaveChangesAsync();
    return id;
  }

  private static async Task GrantAsync(
    VmsMapDbContext db, Guid node, string subject, string action)
  {
    db.Rights.Add(new DBRight { object_id = node, subject = subject, action = action });
    await db.SaveChangesAsync();
  }

  [Fact]
  public async Task HiddenRowsDoNotShortenThePage()
  {
    await using var connection = await MapPostgres.OpenAsync(fresh: true);
    if (connection is null)
      return;

    var db = connection.Db;
    var events = new EventsService(db, new MapDb(db));
    var rights = new RightsService(db);
    await rights.SetModeAsync(RightsMode.Enforced, default);

    var visible = await NodeAsync(db, CameraName);
    var hidden = await NodeAsync(db, HiddenName);
    await GrantAsync(db, visible, AliceName, RightActions.View);
    var now = DateTime.UtcNow;
    await events.InsertManyAsync([
      new EventDTO { id = Guid.NewGuid().ToString(), object_id = hidden.ToString(),
        event_name = HiddenEventName, timestamp = now },
      new EventDTO { id = Guid.NewGuid().ToString(), object_id = hidden.ToString(),
        event_name = HiddenEventName, timestamp = now.AddMinutes(-1) },
      new EventDTO { id = Guid.NewGuid().ToString(), object_id = visible.ToString(),
        event_name = SensorName, timestamp = now.AddMinutes(-2) },
      new EventDTO { id = Guid.NewGuid().ToString(), object_id = visible.ToString(),
        event_name = SensorName, timestamp = now.AddMinutes(-3) },
      new EventDTO { id = Guid.NewGuid().ToString(), object_id = visible.ToString(),
        event_name = SensorName, timestamp = now.AddMinutes(-4) },
    ]);

    var scope = await rights.GetVisibleNodesAsync(Caller(), default);
    var page = await events.GetEventsPageAsync(
      new SearchEventFilterDTO { count = PageSize }, scope, default);

    Assert.Equal(PageSize, page.Events.Count);
    Assert.All(page.Events, e => Assert.Equal(visible.ToString(), e.object_id));
    Assert.True(page.HasMore);
  }

  [Fact]
  public async Task TheScopeTranslatesToOneAnyParameter()
  {
    var interceptor = new SqlCapture();
    await using var connection = await MapPostgres.OpenAsync(interceptor, fresh: true);
    if (connection is null)
      return;

    var db = connection.Db;
    var rights = new RightsService(db);
    await rights.SetModeAsync(RightsMode.Enforced, default);
    var first = await NodeAsync(db, CameraName);
    var second = await NodeAsync(db, HiddenName);
    var events = new EventsService(db, new MapDb(db));
    var now = DateTime.UtcNow;
    await events.InsertManyAsync([
      new EventDTO { id = Guid.NewGuid().ToString(), object_id = first.ToString(),
        event_name = SensorName, timestamp = now },
      new EventDTO { id = Guid.NewGuid().ToString(), object_id = second.ToString(),
        event_name = SensorName, timestamp = now.AddMinutes(-1) },
      new EventDTO { id = Guid.NewGuid().ToString(), object_id = first.ToString(),
        event_name = SensorName, timestamp = now.AddMinutes(-2) },
    ]);
    var filter = new SearchEventFilterDTO { count = PageSize };

    var include = await events.GetEventsPageAsync(
      filter, NodeScope.Include([first, second]), default);
    Assert.Contains(include.Events, e => e.object_id == first.ToString());

    var exclude = await events.GetEventsPageAsync(
      filter, NodeScope.Exclude([first]), default);
    Assert.All(exclude.Events, e => Assert.NotEqual(first.ToString(), e.object_id));

    // The scope predicate must be in the SQL the database sees, not applied after the page was
    // cut. EF inlines small arrays as IN (...), so accept either shape; what matters is that
    // object_id is filtered in the statement that also carries the LIMIT.
    static bool HasNodePredicate((string Text, int Parameters) command) =>
      command.Text.Contains("object_id")
      && (command.Text.Contains(" IN ") || command.Text.Contains("= ANY"))
      && command.Text.Contains("LIMIT");

    Assert.Contains(interceptor.Commands, HasNodePredicate);
  }

  [Fact]
  public async Task CountPlusOneIsCountedInRootRowsNotJoinedProps()
  {
    await using var connection = await MapPostgres.OpenAsync(fresh: true);
    if (connection is null)
      return;

    var db = connection.Db;
    var rights = new RightsService(db);
    await rights.SetModeAsync(RightsMode.Enforced, default);
    var node = await NodeAsync(db, CameraName);
    await GrantAsync(db, node, AliceName, RightActions.View);
    var events = new EventsService(db, new MapDb(db));
    var now = DateTime.UtcNow;
    const int total = 3;
    await events.InsertManyAsync(Enumerable.Range(0, total).Select(index => new EventDTO
    {
      id = Guid.NewGuid().ToString(),
      object_id = node.ToString(),
      event_name = SensorName,
      timestamp = now.AddMinutes(-index),
      extra_props =
      [
        new ObjExtraPropertyDTO { prop_name = "a", str_val = "1" },
        new ObjExtraPropertyDTO { prop_name = "b", str_val = "2" },
      ],
    }).ToList());

    var scope = await rights.GetVisibleNodesAsync(Caller(), default);
    var page = await events.GetEventsPageAsync(
      new SearchEventFilterDTO { count = total }, scope, default);

    // Two props per event must not inflate the count: the limit is on root rows, and a full
    // page that ends at the journal's end still says HasMore=false.
    Assert.Equal(total, page.Events.Count);
    Assert.False(page.HasMore);
    Assert.All(page.Events, e => Assert.Equal(2, e.extra_props?.Count));
  }

  [Fact]
  public async Task EqualTimestampsPageWithoutGapsOrDuplicates()
  {
    await using var connection = await MapPostgres.OpenAsync(fresh: true);
    if (connection is null)
      return;

    var db = connection.Db;
    var rights = new RightsService(db);
    await rights.SetModeAsync(RightsMode.Enforced, default);
    var node = await NodeAsync(db, CameraName);
    await GrantAsync(db, node, AliceName, RightActions.View);
    var events = new EventsService(db, new MapDb(db));
    var timestamp = DateTime.UtcNow;
    const int total = 5;
    await events.InsertManyAsync(Enumerable.Range(0, total).Select(_ => new EventDTO
    {
      id = Guid.NewGuid().ToString(),
      object_id = node.ToString(),
      event_name = SensorName,
      timestamp = timestamp,
    }).ToList());

    var scope = await rights.GetVisibleNodesAsync(Caller(), default);
    var seen = new List<string>();
    string? cursor = null;
    for (var pageNumber = 0; pageNumber < total; pageNumber++)
    {
      var page = await events.GetEventsPageAsync(new SearchEventFilterDTO
      {
        count = PageSize,
        start_id = cursor,
      }, scope, default);

      Assert.DoesNotContain(page.Events, e => seen.Contains(e.id!));
      seen.AddRange(page.Events.Select(e => e.id!));
      cursor = page.Events[^1].id;
      if (!page.HasMore)
        break;
    }

    Assert.Equal(total, seen.Count);
  }

  [Fact]
  public async Task ASnapshotHidesANewNodeFromExclude()
  {
    await using var connection = await MapPostgres.OpenAsync(fresh: true);
    if (connection is null)
      return;

    var db = connection.Db;
    var rights = new RightsService(db);
    await rights.SetModeAsync(RightsMode.Enforced, default);

    // A granted space with nine children, and a second space nobody may see: ten visible of
    // twelve, so the scope is the shorter Exclude form.
    var granted = await NodeAsync(db, "granted");
    for (var i = 0; i < 9; i++)
      await NodeAsync(db, CameraName, granted);
    var hiddenSpace = await NodeAsync(db, "hidden");
    await NodeAsync(db, HiddenName, hiddenSpace);
    await GrantAsync(db, granted, AliceName, RightActions.View);

    await using var transaction = await db.Database.BeginTransactionAsync(
      IsolationLevel.RepeatableRead);
    var scope = await rights.GetVisibleNodesAsync(Caller(), default);
    Assert.Equal(NodeScopeKind.Exclude, scope.Kind);

    // A node created after the snapshot, with an event on it, from another connection.
    var newNode = Guid.NewGuid();
    var newEvent = Guid.NewGuid();
    await using (var writer = await connection.DataSource.OpenConnectionAsync())
    {
      await using (var insertNode = new NpgsqlCommand(
        "INSERT INTO objects (id, name) VALUES ($1, $2);", writer))
      {
        insertNode.Parameters.AddWithValue(newNode);
        insertNode.Parameters.AddWithValue("late");
        await insertNode.ExecuteNonQueryAsync();
      }

      await using var insertEvent = new NpgsqlCommand(
        "INSERT INTO events (id, object_id, event_name, event_priority, timestamp) "
        + "VALUES ($1, $2, $3, $4, $5);",
        writer);
      insertEvent.Parameters.AddWithValue(newEvent);
      insertEvent.Parameters.AddWithValue(newNode);
      insertEvent.Parameters.AddWithValue(SensorName);
      insertEvent.Parameters.AddWithValue(0);
      insertEvent.Parameters.AddWithValue(DateTime.UtcNow);
      await insertEvent.ExecuteNonQueryAsync();
    }

    var page = await new EventsService(db, new MapDb(db)).GetEventsPageAsync(
      new SearchEventFilterDTO { count = PageSize }, scope, default);
    Assert.DoesNotContain(page.Events, e => e.id == newEvent.ToString());

    await transaction.CommitAsync();
  }

  [Fact]
  public async Task ASnapshotHidesANewNodeFromAll()
  {
    await using var connection = await MapPostgres.OpenAsync(fresh: true);
    if (connection is null)
      return;

    var db = connection.Db;
    var rights = new RightsService(db);
    await rights.SetModeAsync(RightsMode.Enforced, default);

    // Every current node is granted, so the scope is All; a new root created after the snapshot
    // is not granted and must not appear.
    var root = await NodeAsync(db, "root");
    await NodeAsync(db, CameraName, root);
    await GrantAsync(db, root, AliceName, RightActions.View);

    await using var transaction = await db.Database.BeginTransactionAsync(
      IsolationLevel.RepeatableRead);
    var scope = await rights.GetVisibleNodesAsync(Caller(), default);
    Assert.Equal(NodeScopeKind.All, scope.Kind);

    var newNode = Guid.NewGuid();
    var newEvent = Guid.NewGuid();
    await using (var writer = await connection.DataSource.OpenConnectionAsync())
    {
      await using (var insertNode = new NpgsqlCommand(
        "INSERT INTO objects (id, name) VALUES ($1, $2);", writer))
      {
        insertNode.Parameters.AddWithValue(newNode);
        insertNode.Parameters.AddWithValue("late root");
        await insertNode.ExecuteNonQueryAsync();
      }

      await using var insertEvent = new NpgsqlCommand(
        "INSERT INTO events (id, object_id, event_name, event_priority, timestamp) "
        + "VALUES ($1, $2, $3, $4, $5);",
        writer);
      insertEvent.Parameters.AddWithValue(newEvent);
      insertEvent.Parameters.AddWithValue(newNode);
      insertEvent.Parameters.AddWithValue(SensorName);
      insertEvent.Parameters.AddWithValue(0);
      insertEvent.Parameters.AddWithValue(DateTime.UtcNow);
      await insertEvent.ExecuteNonQueryAsync();
    }

    var page = await new EventsService(db, new MapDb(db)).GetEventsPageAsync(
      new SearchEventFilterDTO { count = PageSize }, scope, default);
    Assert.DoesNotContain(page.Events, e => e.id == newEvent.ToString());

    await transaction.CommitAsync();
  }

  [Fact]
  public async Task AGeoPicturePutsTheWholePanelInAFreshExcludeScope()
  {
    await using var connection = await MapPostgres.OpenAsync(fresh: true);
    if (connection is null)
      return;

    var db = connection.Db;
    var rights = new RightsService(db);
    await rights.SetModeAsync(RightsMode.Enforced, default);

    // A granted space with nine children and two nodes nobody may see: with the picture, the
    // panel and the zone, more than half the tree is visible, so the fresh scope is Exclude.
    var space = await NodeAsync(db, "space");
    for (var i = 0; i < 9; i++)
      await NodeAsync(db, CameraName, space);
    var hiddenSpace = await NodeAsync(db, "hidden");
    await NodeAsync(db, HiddenName, hiddenSpace);
    await GrantAsync(db, space, AliceName, RightActions.View);

    var panel = Guid.NewGuid();
    db.Markers.Add(new DBMarker { id = panel, name = PanelName });
    await db.SaveChangesAsync();
    db.DeviceNodes.Add(new DBDeviceNode
    {
      object_id = panel,
      source_kind = PanelSource,
      source_id = PanelSourceId,
      part_kind = DeviceObjectId.DevicePart,
    });
    await db.SaveChangesAsync();

    var zone = Guid.NewGuid();
    db.Markers.Add(new DBMarker { id = zone, name = ZoneName, parent_id = panel });
    await db.SaveChangesAsync();
    db.DeviceNodes.Add(new DBDeviceNode
    {
      object_id = zone,
      source_kind = PanelSource,
      source_id = PanelSourceId,
      part_kind = DeviceObjectId.ZonePart,
      part_token = ZoneToken,
    });
    await db.SaveChangesAsync();

    var picture = Guid.NewGuid();
    db.Markers.Add(new DBMarker
    {
      id = picture,
      name = PictureName,
      parent_id = space,
      owner_id = panel,
    });
    await db.SaveChangesAsync();
    db.GeoObjects.Add(new DBGeoObject
    {
      id = picture,
      figure = new NetTopologySuite.Geometries.Point(0, 0) { SRID = 4326 },
    });
    await db.SaveChangesAsync();

    await using var transaction = await db.Database.BeginTransactionAsync(
      IsolationLevel.RepeatableRead);
    var scope = await rights.GetVisibleNodesAsync(Caller(), default);

    // The picture is visible through its space and anchors the canonical panel and its zone, so
    // the shorter form hides the two nodes nobody may see and nothing else.
    Assert.Equal(NodeScopeKind.Exclude, scope.Kind);
    Assert.Contains(hiddenSpace, scope.Ids);
    Assert.DoesNotContain(panel, scope.Ids);
    Assert.DoesNotContain(zone, scope.Ids);

    await transaction.CommitAsync();
  }

  [Fact]
  public async Task TheSnapshotIsFixedByTheFirstReadNotByBegin()
  {
    await using var connection = await MapPostgres.OpenAsync(fresh: true);
    if (connection is null)
      return;

    var db = connection.Db;
    var rights = new RightsService(db);
    await rights.SetModeAsync(RightsMode.Enforced, default);
    var node = await NodeAsync(db, CameraName);
    await NodeAsync(db, HiddenName);
    await GrantAsync(db, node, AliceName, RightActions.View);

    await using var transaction = await db.Database.BeginTransactionAsync(
      IsolationLevel.RepeatableRead);
    var scope = await rights.GetVisibleNodesAsync(Caller(), default);
    Assert.Equal(NodeScopeKind.Include, scope.Kind);

    // An event on an already visible node, committed after the snapshot. The page inside the
    // transaction must not see it; a fresh request after the commit must.
    var newEvent = Guid.NewGuid();
    await using (var writer = await connection.DataSource.OpenConnectionAsync())
    {
      await using var insertEvent = new NpgsqlCommand(
        "INSERT INTO events (id, object_id, event_name, event_priority, timestamp) "
        + "VALUES ($1, $2, $3, $4, $5);",
        writer);
      insertEvent.Parameters.AddWithValue(newEvent);
      insertEvent.Parameters.AddWithValue(node);
      insertEvent.Parameters.AddWithValue(SensorName);
      insertEvent.Parameters.AddWithValue(0);
      insertEvent.Parameters.AddWithValue(DateTime.UtcNow);
      await insertEvent.ExecuteNonQueryAsync();
    }

    var events = new EventsService(db, new MapDb(db));
    var inside = await events.GetEventsPageAsync(
      new SearchEventFilterDTO { count = PageSize }, scope, default);
    Assert.DoesNotContain(inside.Events, e => e.id == newEvent.ToString());

    await transaction.CommitAsync();

    var afterScope = await rights.GetVisibleNodesAsync(Caller(), default);
    var after = await events.GetEventsPageAsync(
      new SearchEventFilterDTO { count = PageSize }, afterScope, default);
    Assert.Contains(after.Events, e => e.id == newEvent.ToString());
  }

  [Fact]
  public async Task TheEntryExpiresFromTheMarkTakenBeforeTheFirstQuery()
  {
    var clock = new TestClock(new DateTimeOffset(2026, 12, 3, 12, 0, 0, TimeSpan.Zero));
    var loadTime = TimeSpan.FromSeconds(2);
    var interceptor = new SlowFirstQuery(clock, loadTime);
    await using var connection = await MapPostgres.OpenAsync(interceptor, fresh: true);
    if (connection is null)
      return;

    var db = connection.Db;
    var cache = new TreeStructureCache(clock);
    var rights = new RightsService(db, cache);
    await rights.SetModeAsync(RightsMode.Enforced, default);
    var node = await NodeAsync(db, CameraName);
    await GrantAsync(db, node, AliceName, RightActions.View);

    // The first query of the cold request spends `loadTime`. The mark is taken before it, so the
    // published entry is already that old; a mark taken after GetModeAsync, or at Publish, would
    // leave it fresh for a full five seconds from here.
    interceptor.Arm();
    var first = await rights.GetVisibleNodesAsync(Caller(), default);
    Assert.Equal(1, cache.Loads);
    Assert.Equal(NodeScopeKind.Include, first.Kind);
    Assert.Contains(node, first.Ids);

    clock.Advance(TreeStructureCache.DefaultTtl - loadTime);

    // Five seconds from the mark, not from publication: the shape is stale although the entry was
    // published `loadTime` ago.
    var second = await rights.GetVisibleNodesAsync(Caller(), default);
    Assert.Equal(2, cache.Loads);
    Assert.Contains(node, second.Ids);

    // The second load published moments ago, so this one is a hit and no third load runs.
    var third = await rights.GetVisibleNodesAsync(Caller(), default);
    Assert.Equal(2, cache.Loads);
  }

  [Fact]
  public async Task ACachedShapeForcesIncludeAndHidesANewNode()
  {
    await using var connection = await MapPostgres.OpenAsync(fresh: true);
    if (connection is null)
      return;

    var db = connection.Db;
    // A long TTL makes the second request a guaranteed hit on the first load.
    var cache = new TreeStructureCache(TimeProvider.System, TimeSpan.FromMinutes(5));
    var rights = new RightsService(db, cache);
    await rights.SetModeAsync(RightsMode.Enforced, default);

    // Ten of twelve nodes are visible, so a fresh load takes the shorter Exclude form.
    var granted = await NodeAsync(db, "granted");
    for (var i = 0; i < 9; i++)
      await NodeAsync(db, CameraName, granted);
    var hiddenSpace = await NodeAsync(db, "hidden");
    await NodeAsync(db, HiddenName, hiddenSpace);
    await GrantAsync(db, granted, AliceName, RightActions.View);

    await using (var transaction = await db.Database.BeginTransactionAsync(
      IsolationLevel.RepeatableRead))
    {
      var cold = await rights.GetVisibleNodesAsync(Caller(), default);
      Assert.Equal(NodeScopeKind.Exclude, cold.Kind);
      await transaction.CommitAsync();
    }
    Assert.Equal(1, cache.Loads);

    // A node with a grant and an event, committed after the shape was loaded. The cached shape
    // does not contain the node, so the second request must choose Include and hide it.
    var newNode = Guid.NewGuid();
    var newEvent = Guid.NewGuid();
    await using (var writer = await connection.DataSource.OpenConnectionAsync())
    {
      await using (var insertNode = new NpgsqlCommand(
        "INSERT INTO objects (id, name) VALUES ($1, $2);", writer))
      {
        insertNode.Parameters.AddWithValue(newNode);
        insertNode.Parameters.AddWithValue("late");
        await insertNode.ExecuteNonQueryAsync();
      }

      await using (var insertRight = new NpgsqlCommand(
        "INSERT INTO rights (object_id, subject, action) VALUES ($1, $2, $3);", writer))
      {
        insertRight.Parameters.AddWithValue(newNode);
        insertRight.Parameters.AddWithValue(AliceName);
        insertRight.Parameters.AddWithValue(RightActions.View);
        await insertRight.ExecuteNonQueryAsync();
      }

      await using var insertEvent = new NpgsqlCommand(
        "INSERT INTO events (id, object_id, event_name, event_priority, timestamp) "
        + "VALUES ($1, $2, $3, $4, $5);",
        writer);
      insertEvent.Parameters.AddWithValue(newEvent);
      insertEvent.Parameters.AddWithValue(newNode);
      insertEvent.Parameters.AddWithValue(SensorName);
      insertEvent.Parameters.AddWithValue(0);
      insertEvent.Parameters.AddWithValue(DateTime.UtcNow);
      await insertEvent.ExecuteNonQueryAsync();
    }

    var warm = await rights.GetVisibleNodesAsync(Caller(), default);
    Assert.Equal(NodeScopeKind.Include, warm.Kind);
    Assert.Contains(granted, warm.Ids);
    Assert.DoesNotContain(newNode, warm.Ids);
    Assert.Equal(1, cache.Loads);

    var page = await new EventsService(db, new MapDb(db)).GetEventsPageAsync(
      new SearchEventFilterDTO { count = PageSize }, warm, default);
    Assert.DoesNotContain(page.Events, e => e.id == newEvent.ToString());
  }

  // Spends wall-clock time once, on the next query the context runs. Armed right before the call
  // under test so the test's own setup commands are not delayed.
  private sealed class SlowFirstQuery(TestClock clock, TimeSpan delay) : DbCommandInterceptor
  {
    private int _armed;

    public void Arm() => Interlocked.Exchange(ref _armed, 1);

    private void DelayOnce()
    {
      if (Interlocked.Exchange(ref _armed, 0) == 1)
        clock.Advance(delay);
    }

    public override InterceptionResult<DbDataReader> ReaderExecuting(
      DbCommand command,
      CommandEventData eventData,
      InterceptionResult<DbDataReader> result)
    {
      DelayOnce();
      return base.ReaderExecuting(command, eventData, result);
    }

    public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
      DbCommand command,
      CommandEventData eventData,
      InterceptionResult<DbDataReader> result,
      CancellationToken cancellationToken = default)
    {
      DelayOnce();
      return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
    }
  }

  private sealed class SqlCapture : DbCommandInterceptor
  {
    public List<(string Text, int Parameters)> Commands { get; } = [];

    public override InterceptionResult<DbDataReader> ReaderExecuting(
      DbCommand command,
      CommandEventData eventData,
      InterceptionResult<DbDataReader> result)
    {
      Record(command);
      return base.ReaderExecuting(command, eventData, result);
    }

    public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
      DbCommand command,
      CommandEventData eventData,
      InterceptionResult<DbDataReader> result,
      CancellationToken cancellationToken = default)
    {
      Record(command);
      return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
    }

    private void Record(DbCommand command) =>
      Commands.Add((command.CommandText, command.Parameters.Count));
  }
}
