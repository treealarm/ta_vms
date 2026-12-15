using Microsoft.EntityFrameworkCore;
using Npgsql;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using VmsDb;
using VmsMap.Db;
using VmsMap.Domain;

namespace VmsMap.Tests;

// The parts that only a real PostgreSQL with PostGIS can check: the recursive CTEs, the
// transaction around an update and the cascade on delete. Enabled by pointing VMS_MAP_TEST_DSN
// at a scratch database (`docker compose up -d postgres`, then
// `createdb ta_map_test`); skipped otherwise, because the Windows CI runner has no PostgreSQL.
[Collection("postgis")]
public class PostgresTests
{  private static readonly string? Dsn =
    Environment.GetEnvironmentVariable("VMS_MAP_TEST_DSN");

  // The fixtures these tests share.
  private const string AlarmState = "ALARM";
  private const string CameraNodeName = "camera";

  private sealed record Services(
    NpgsqlDataSource DataSource,
    VmsMapDbContext Db,
    MapDb Map,
    StatesUpdateService States,
    MapUpdateService Updates) : IAsyncDisposable
  {
    public async ValueTask DisposeAsync()
    {
      await Db.DisposeAsync();
      await DataSource.DisposeAsync();
    }
  }

  private static async Task<Services?> OpenAsync()
  {
    if (string.IsNullOrWhiteSpace(Dsn))
    {
      return null;
    }

    // The migration creates PostGIS, and Npgsql loads a database's types when a data source first
    // connects: migrate on a data source of its own, then build the one the context uses.
    await using (var migrationSource = new NpgsqlDataSourceBuilder(Dsn).Build())
    {
      await new VmsDbMigrator(migrationSource, "VmsMapTest", AppContext.BaseDirectory, "7743512881")
        .MigrateAsync();
    }

    var dataSourceBuilder = new NpgsqlDataSourceBuilder(Dsn);
    dataSourceBuilder.EnableDynamicJson();
    dataSourceBuilder.UseNetTopologySuite();
    var dataSource = dataSourceBuilder.Build();

    var options = new DbContextOptionsBuilder<VmsMapDbContext>()
      .UseNpgsql(dataSource, o => o.UseNetTopologySuite())
      .Options;

    var db = new VmsMapDbContext(options);

    // A test starts from an empty tree; the side tables follow through their keys.
    await db.Database.ExecuteSqlRawAsync("TRUNCATE events, alarms, objects CASCADE;");

    var map = new MapDb(db);
    var stateService = new StateService(db);
    var states = new StatesUpdateService(stateService, map, db);
    var levels = new LevelService(db);
    var trackService = new TrackService(db, levels);
    var geoService = new GeoService(db, levels);
    var tracks = new TracksUpdateService(map, trackService, geoService);
    var updates = new MapUpdateService(db, map, tracks, states);

    return new Services(dataSource, db, map, states, updates);
  }

  private static async Task<(Guid Root, Guid Floor, Guid Leaf)> SeedTreeAsync(VmsMapDbContext db)
  {
    var root = Guid.NewGuid();
    var floor = Guid.NewGuid();
    var leaf = Guid.NewGuid();

    db.Markers.AddRange(
      new DBMarker { id = root, name = "building" },
      new DBMarker { id = floor, name = "floor", parent_id = root },
      new DBMarker { id = leaf, name = CameraNodeName, parent_id = floor });

    await db.SaveChangesAsync();
    return (root, floor, leaf);
  }

  private static Task<DBAlarmState?> AlarmAsync(VmsMapDbContext db, Guid id) =>
    db.AlarmStates.AsNoTracking().FirstOrDefaultAsync(a => a.id == id);

  [Fact]
  public async Task AnAlarmOnALeafReachesTheRootAndClearsAgain()
  {
    await using var s = await OpenAsync();
    if (s is null) return;

    var (root, floor, leaf) = await SeedTreeAsync(s.Db);

    await s.States.UpdateStates(new List<ObjectStateDTO>
    {
      new() { id = Utils.ConvertGuidToObjectId(leaf), states = new List<string> { AlarmState } }
    });

    Assert.True((await AlarmAsync(s.Db, leaf))!.alarm);
    Assert.Equal(1, (await AlarmAsync(s.Db, floor))!.children_alarms);
    Assert.Equal(1, (await AlarmAsync(s.Db, root))!.children_alarms);

    await s.States.UpdateStates(new List<ObjectStateDTO>
    {
      new() { id = Utils.ConvertGuidToObjectId(leaf), states = new List<string> { "NORM" } }
    });

    Assert.False((await AlarmAsync(s.Db, leaf))!.alarm);
    Assert.Equal(0, (await AlarmAsync(s.Db, floor))!.children_alarms);
    Assert.Equal(0, (await AlarmAsync(s.Db, root))!.children_alarms);
  }

  [Fact]
  public async Task RepeatingTheSameStateKeepsTheCounters()
  {
    await using var s = await OpenAsync();
    if (s is null) return;

    var (root, floor, leaf) = await SeedTreeAsync(s.Db);

    var alarm = new List<ObjectStateDTO>
    {
      new() { id = Utils.ConvertGuidToObjectId(leaf), states = new List<string> { AlarmState } }
    };

    await s.States.UpdateStates(alarm);
    await s.States.UpdateStates(alarm);

    Assert.Equal(1, (await AlarmAsync(s.Db, floor))!.children_alarms);
    Assert.Equal(1, (await AlarmAsync(s.Db, root))!.children_alarms);
  }

  [Fact]
  public async Task DeletingAnAlarmedLeafLowersItsParent()
  {
    await using var s = await OpenAsync();
    if (s is null) return;

    var (root, floor, leaf) = await SeedTreeAsync(s.Db);

    await s.States.UpdateStates(new List<ObjectStateDTO>
    {
      new() { id = Utils.ConvertGuidToObjectId(leaf), states = new List<string> { AlarmState } }
    });

    await s.Updates.Delete(new List<string> { Utils.ConvertGuidToObjectId(leaf) });

    Assert.Null(await s.Db.Markers.FirstOrDefaultAsync(m => m.id == leaf));
    Assert.Null(await AlarmAsync(s.Db, leaf));
    Assert.Equal(0, (await AlarmAsync(s.Db, floor))!.children_alarms);
    Assert.Equal(0, (await AlarmAsync(s.Db, root))!.children_alarms);
  }

  [Fact]
  public async Task MovingAnAlarmedNodeRecomputesBothParents()
  {
    await using var s = await OpenAsync();
    if (s is null) return;

    var (root, floor, leaf) = await SeedTreeAsync(s.Db);

    var otherRoot = Guid.NewGuid();
    s.Db.Markers.Add(new DBMarker { id = otherRoot, name = "other building" });
    await s.Db.SaveChangesAsync();

    await s.States.UpdateStates(new List<ObjectStateDTO>
    {
      new() { id = Utils.ConvertGuidToObjectId(leaf), states = new List<string> { AlarmState } }
    });

    Assert.Equal(1, (await AlarmAsync(s.Db, floor))!.children_alarms);

    await s.Updates.UpdateObjects(new List<BaseMarkerDTO>
    {
      new()
      {
        id = Utils.ConvertGuidToObjectId(leaf),
        name = CameraNodeName,
        parent_id = Utils.ConvertGuidToObjectId(otherRoot)
      }
    });

    Assert.Equal(0, (await AlarmAsync(s.Db, floor))!.children_alarms);
    Assert.Equal(1, (await AlarmAsync(s.Db, otherRoot))!.children_alarms);
    Assert.Equal(0, (await AlarmAsync(s.Db, root))!.children_alarms);
  }

  [Fact]
  public async Task DeletingANodeRemovesItsReplicasAndNothingElse()
  {
    await using var s = await OpenAsync();
    if (s is null) return;

    var (root, _, leaf) = await SeedTreeAsync(s.Db);

    var replica = Guid.NewGuid();
    s.Db.Markers.Add(new DBMarker { id = replica, name = CameraNodeName, owner_id = leaf, parent_id = root });
    // A picture of a node that is not being deleted is none of this delete's business.
    var otherReplica = Guid.NewGuid();
    s.Db.Markers.Add(new DBMarker { id = otherReplica, name = "still there", owner_id = root });
    await s.Db.SaveChangesAsync();

    await s.Updates.Delete(new List<string> { Utils.ConvertGuidToObjectId(leaf) });

    Assert.Null(await s.Db.Markers.FirstOrDefaultAsync(m => m.id == replica));
    Assert.NotNull(await s.Db.Markers.FirstOrDefaultAsync(m => m.id == otherReplica));
  }

  [Fact]
  public async Task ADueBypassRowIsClaimedByOneReplicaAndSurvivesARollback()
  {
    await using var s = await OpenAsync();
    if (s is null) return;

    var (_, _, floor) = await SeedTreeAsync(s.Db);
    var due = DateTime.UtcNow.AddMinutes(-1);
    s.Db.ObjectArming.Add(new DBObjectArming
    {
      object_id = floor,
      armed = false,
      bypass_until = due,
      restore_mode = "inherit",
    });
    await s.Db.SaveChangesAsync();

    // A second context on the same data source: another VmsMap replica.
    var options = new DbContextOptionsBuilder<VmsMapDbContext>()
      .UseNpgsql(s.DataSource, o => o.UseNetTopologySuite())
      .Options;
    await using var replica = new VmsMapDbContext(options);

    await using (var first = await s.Db.Database.BeginTransactionAsync())
    {
      var claimed = await s.Db.ObjectArming
        .FromSqlInterpolated($"SELECT * FROM object_arming WHERE bypass_until IS NOT NULL AND bypass_until <= {DateTime.UtcNow} FOR UPDATE SKIP LOCKED")
        .ToListAsync();
      Assert.Single(claimed);

      // The other replica skips the locked row instead of waiting for it.
      await using var second = await replica.Database.BeginTransactionAsync();
      var skipped = await replica.ObjectArming
        .FromSqlInterpolated($"SELECT * FROM object_arming WHERE bypass_until IS NOT NULL AND bypass_until <= {DateTime.UtcNow} FOR UPDATE SKIP LOCKED")
        .ToListAsync();
      Assert.Empty(skipped);

      // A rollback releases the claim: the deadline is still there for the next tick.
      await first.RollbackAsync();
      var retried = await replica.ObjectArming
        .FromSqlInterpolated($"SELECT * FROM object_arming WHERE bypass_until IS NOT NULL AND bypass_until <= {DateTime.UtcNow} FOR UPDATE SKIP LOCKED")
        .ToListAsync();
      Assert.Single(retried);
      await second.RollbackAsync();
    }
  }

  [Fact]
  public async Task DeletingANodeKeepsItsJournalButRemovesItsLiveRows()
  {
    await using var s = await OpenAsync();
    if (s is null) return;

    var (_, _, leaf) = await SeedTreeAsync(s.Db);

    s.Db.Properties.Add(new DBMarkerProp
    {
      id = Guid.NewGuid(),
      prop_name = "serial",
      str_val = "1",
      object_id = leaf
    });
    s.Db.Events.Add(new DBEvent
    {
      id = Guid.NewGuid(),
      object_id = leaf,
      event_name = "alarm",
      timestamp = DateTime.UtcNow
    });
    s.Db.Rights.Add(new DBRight { object_id = leaf, subject = "admin", action = "view" });
    s.Db.Visuals.Add(new DBVisual { object_id = leaf, color = "#fff" });
    await s.Db.SaveChangesAsync();

    await s.Updates.Delete(new List<string> { Utils.ConvertGuidToObjectId(leaf) });

    Assert.Empty(await s.Db.Properties.Where(p => p.object_id == leaf).ToListAsync());
    Assert.Empty(await s.Db.Rights.Where(r => r.object_id == leaf).ToListAsync());
    Assert.Empty(await s.Db.Visuals.Where(v => v.object_id == leaf).ToListAsync());
    // History belongs to the object id, not to the tree row: a recreated id joins it again.
    Assert.Single(await s.Db.Events.Where(e => e.object_id == leaf).ToListAsync());
  }
}
