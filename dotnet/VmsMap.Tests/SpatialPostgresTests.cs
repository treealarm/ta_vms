using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Vms.Map;
using VmsDb;
using VmsMap.Adapter;
using VmsMap.Clients;
using VmsMap.Db;
using VmsMap.Domain;
using VmsMap.PubSub;

namespace VmsMap.Tests;

// The spatial paths that only a real PostgreSQL with PostGIS can check: the recursive delete of a
// space's subtree, the cascades behind it, the partial unique index on the reference placement and
// the transaction around a placement write. Enabled by VMS_MAP_TEST_DSN, as PostgresTests is.
[Collection("postgis")]
public class SpatialPostgresTests
{
  // The fixtures these tests share.
  private const string ServerId = "srv";
  private const string FloorPlanName = "floor";
  private const string CameraLabel = "camera";
  private const string LandmarkName = "corner";
  private const string InputLabel = "input 1";
  private const string PartToken = "1";
  private const string TriggerOnClosed = "closed";
  private const string RearPanelLabel = "camera / rear panel";
  private const string GeometryTypeQuery =
    "SELECT ST_GeometryType(figure) AS \"Value\" FROM geo_objects WHERE id = {0}";

  private static readonly string? Dsn = Environment.GetEnvironmentVariable("VMS_MAP_TEST_DSN");

  private sealed class FakeCatalog(IReadOnlySet<string>? geoFromDevice = null) : ICameraCatalog
  {
    public Task<CameraInfo?> GetAsync(string cameraId, CancellationToken ct) =>
      Task.FromResult<CameraInfo?>(new CameraInfo(
        cameraId, "Camera " + cameraId, ServerId, geoFromDevice?.Contains(cameraId) == true));

    public Task<List<CameraInfo>> ListAsync(string? serverId, CancellationToken ct) =>
      Task.FromResult(new List<CameraInfo>());
  }

  private sealed class RecordingNotifier : IMapConfigNotifier
  {
    public List<(IReadOnlyCollection<string> Objects, IReadOnlyCollection<string> Cameras)> Events { get; } = [];

    public Task PublishAsync(
      IReadOnlyCollection<string> objectIds, IReadOnlyCollection<string> cameraIds, CancellationToken ct)
    {
      Events.Add((objectIds, cameraIds));
      return Task.CompletedTask;
    }
  }

  private sealed record Services(
    NpgsqlDataSource DataSource, VmsMapDbContext Db, MapDb Map, MapUpdateService Updates,
    SpatialDb Spatial, RecordingNotifier Notifier)
    : IAsyncDisposable
  {
    public async ValueTask DisposeAsync()
    {
      await Db.DisposeAsync();
      await DataSource.DisposeAsync();
    }
  }

  private static async Task<Services?> OpenAsync(IReadOnlySet<string>? geoFromDevice = null)
  {
    if (string.IsNullOrWhiteSpace(Dsn))
      return null;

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
    await db.Database.ExecuteSqlRawAsync("TRUNCATE events, alarms, objects CASCADE;");

    var map = new MapDb(db);
    var stateService = new StateService(db);
    var states = new StatesUpdateService(stateService, map, db);
    var levels = new LevelService(db);
    var trackService = new TrackService(db, levels);
    var geo = new GeoService(db, levels);
    var tracks = new TracksUpdateService(map, trackService, geo);
    var updates = new MapUpdateService(db, map, tracks, states);
    var notifier = new RecordingNotifier();

    return new Services(
      dataSource, db, map, updates,
      new SpatialDb(db, map, updates, geo, new FakeCatalog(geoFromDevice), TestWiring.DevicesForCameras(), notifier, TestWiring.CameraArming(db, map)), notifier);
  }

  private static Space MapSpace(string name = "main map") => new()
  {
    Name = name,
    Kind = SpaceKind.Map,
    RealCoordinates = true,
    View = new GeoBounds
    {
      SouthWest = new Coordinate { Lat = 0, Lon = 0 },
      NorthEast = new Coordinate { Lat = 1, Lon = 1 },
    },
  };

  private static Space PlanSpace(string name, string parentId) => new()
  {
    Name = name,
    ParentId = parentId,
    Kind = SpaceKind.Plan,
    RealCoordinates = true,
    View = new GeoBounds
    {
      SouthWest = new Coordinate { Lat = 0, Lon = 0 },
      NorthEast = new Coordinate { Lat = 1, Lon = 1 },
    },
  };

  private static DevicePlacement Placement(
    string cameraId, string spaceId, bool reference, double lat = 0.5, double lon = 0.5) => new()
  {
    DeviceId = cameraId,
    SpaceId = spaceId,
    IsReference = reference,
    Lat = lat,
    Lon = lon,
    HeightM = 3,
    HeadingDeg = 90,
    HfovDeg = 60,
    RangeM = 30,
  };

  [Fact]
  public async Task RemovingASpaceDeletesItsSubtreeAndDetachesTheStandingCamera()
  {
    await using var test = await OpenAsync();
    if (test is null)
      return;

    var map = await test.Spatial.UpsertSpaceAsync(MapSpace(), CancellationToken.None);
    var plan = await test.Spatial.UpsertSpaceAsync(PlanSpace(FloorPlanName, map.Id), CancellationToken.None);
    await test.Spatial.UpsertPlacementAsync(Placement(TestCameras.One, plan.Id, reference: true), CancellationToken.None);
    await test.Spatial.UpsertPlacementAsync(Placement(TestCameras.One, map.Id, reference: false), CancellationToken.None);

    var landmark = await test.Spatial.UpsertLandmarkAsync(new Landmark
    {
      SpaceId = plan.Id,
      Name = LandmarkName,
      Lat = 0.4,
      Lon = 0.4,
      HeightM = 2,
    }, CancellationToken.None);
    var observations = new PtzGeoObservations { CameraId = TestCameras.One };
    observations.Observations.Add(new PtzGeoObservation { LandmarkId = landmark.Id, Pan = 10, Tilt = -5 });
    await test.Spatial.SetObservationsAsync(observations, CancellationToken.None);

    Assert.True(await test.Spatial.RemoveSpaceAsync(Guid.Parse(plan.Id), CancellationToken.None));

    Assert.False(await test.Db.Spaces.AnyAsync(s => s.object_id == Guid.Parse(plan.Id)));
    Assert.False(await test.Db.Landmarks.AnyAsync());
    Assert.False(await test.Db.PtzGeoObservations.AnyAsync());

    // The camera loses its reference with the plan but stays in the tree, under its server, for
    // the picture on the map.
    var canonical = Guid.Parse(CameraObjectId.For(TestCameras.One));
    Assert.Equal(
      Guid.Parse(ServerNodeId.For(ServerId)),
      (await test.Db.Markers.SingleAsync(m => m.id == canonical)).parent_id!.Value);
    Assert.False(await test.Db.DevicePlacements.AnyAsync(p => p.is_reference));
    var picture = await test.Db.DevicePlacements.SingleAsync(p => p.device_id == TestCameras.One);
    Assert.Equal(Guid.Parse(map.Id), (await test.Db.Markers.SingleAsync(m => m.id == picture.object_id)).parent_id);
    Assert.Contains(TestCameras.One, test.Notifier.Events.Last().Cameras);
  }

  [Fact]
  public async Task TheReferenceIndexAdmitsOneReferencePerCamera()
  {
    await using var test = await OpenAsync();
    if (test is null)
      return;

    var map = await test.Spatial.UpsertSpaceAsync(MapSpace(), CancellationToken.None);
    var spaceId = Guid.Parse(map.Id);

    var first = Guid.NewGuid();
    test.Db.Markers.Add(new DBMarker { id = first, parent_id = spaceId, name = CameraLabel });
    await test.Db.SaveChangesAsync();
    test.Db.DevicePlacements.Add(new DBDevicePlacement
    {
      object_id = first, device_id = TestCameras.One, is_reference = true,
    });
    await test.Db.SaveChangesAsync();

    var second = Guid.NewGuid();
    test.Db.Markers.Add(new DBMarker { id = second, parent_id = spaceId, name = CameraLabel });
    await test.Db.SaveChangesAsync();
    test.Db.DevicePlacements.Add(new DBDevicePlacement
    {
      object_id = second, device_id = TestCameras.One, is_reference = true,
    });
    await Assert.ThrowsAsync<DbUpdateException>(() => test.Db.SaveChangesAsync());
  }

  [Fact]
  public async Task GeometryIsPostGisAndTheCanvasIsRecorded()
  {
    await using var test = await OpenAsync();
    if (test is null)
      return;

    var map = await test.Spatial.UpsertSpaceAsync(MapSpace(), CancellationToken.None);
    var plan = PlanSpace(FloorPlanName, map.Id);
    plan.Footprint.AddRange([
      new Coordinate { Lat = 0.1, Lon = 0.1 },
      new Coordinate { Lat = 0.2, Lon = 0.1 },
      new Coordinate { Lat = 0.1, Lon = 0.2 },
    ]);
    var saved = await test.Spatial.UpsertSpaceAsync(plan, CancellationToken.None);
    await test.Spatial.UpsertPlacementAsync(Placement(TestCameras.One, saved.Id, reference: true), CancellationToken.None);

    var planId = Guid.Parse(saved.Id);
    // The point belongs to the replica the placement created, not to the canonical node.
    var replica = await test.Db.DevicePlacements.AsNoTracking()
      .SingleAsync(p => p.device_id == TestCameras.One);
    var replicaId = replica.object_id;

    var types = await test.Db.Database
      .SqlQueryRaw<string>(GeometryTypeQuery, planId)
      .ToListAsync();
    Assert.Equal("ST_Polygon", Assert.Single(types));

    var point = await test.Db.Database
      .SqlQueryRaw<string>(GeometryTypeQuery, replicaId)
      .SingleAsync();
    Assert.Equal("ST_Point", point);

    var canvases = await (from g in test.Db.GeoObjects
                          where g.id == planId || g.id == replicaId
                          select new { g.id, g.canvas_id }).ToListAsync();
    Assert.Equal(Guid.Parse(map.Id), canvases.Single(c => c.id == planId).canvas_id);
    Assert.Equal(planId, canvases.Single(c => c.id == replicaId).canvas_id);

    // The canonical node has no figure at all.
    var canonical = Guid.Parse(CameraObjectId.For(TestCameras.One));
    Assert.False(await test.Db.GeoObjects.AnyAsync(g => g.id == canonical));
  }

  // Figures on a canvas, seeded straight into the database: the truncation tests only read them.
  private static async Task<GeoService> SeedCanvasAsync(
    Services test, string canvasId, int figureCount)
  {
    var ids = new List<string>();
    for (var i = 0; i < figureCount; i++)
    {
      var node = new DBMarker
      {
        id = Guid.NewGuid(),
        parent_id = Guid.Parse(canvasId),
        name = "node " + i,
      };
      test.Db.Markers.Add(node);
      ids.Add(Utils.ConvertGuidToObjectId(node.id));
    }
    await test.Db.SaveChangesAsync();

    var geo = new GeoService(test.Db, new LevelService(test.Db));
    await geo.CreateGeo(ids.Select(id => new FigureGeoDTO
    {
      id = id,
      geometry = new GeometryCircleDTO(new Geo2DCoordDTO { Lat = 0.5, Lon = 0.5 }),
    }).ToList());

    return geo;
  }

  [Fact]
  public async Task ACutCanvasKeepsItsOrderAndSaysItIsCut()
  {
    const int pageSize = 2;
    const int figureCount = pageSize + 1; // one figure beyond the cut

    await using var test = await OpenAsync();
    if (test is null)
      return;

    var map = await test.Spatial.UpsertSpaceAsync(MapSpace(), CancellationToken.None);
    var geo = await SeedCanvasAsync(test, map.Id, figureCount);

    var read = await geo.GetGeoAsync(new BoxDTO { canvas_id = map.Id, count = pageSize });

    Assert.True(read.Truncated);
    Assert.Equal(pageSize, read.Objects.Count);

    // The cut is the database's own order by id, not whichever rows it happened to return first.
    var ordered = await test.Db.GeoObjects
      .Where(g => g.canvas_id == Guid.Parse(map.Id))
      .OrderBy(g => g.id)
      .Take(pageSize)
      .Select(g => g.id)
      .ToListAsync();
    Assert.Equal(ordered.Select(id => Utils.ConvertGuidToObjectId(id)), read.Objects.Keys);

    var again = await geo.GetGeoAsync(new BoxDTO { canvas_id = map.Id, count = pageSize });
    Assert.Equal(read.Objects.Keys, again.Objects.Keys);
  }

  [Fact]
  public async Task ACutCanvasIsPagedByItsCursor()
  {
    const int pageSize = 2;
    const int figureCount = pageSize + 1; // a cut page, then a tail

    await using var test = await OpenAsync();
    if (test is null)
      return;

    var map = await test.Spatial.UpsertSpaceAsync(MapSpace(), CancellationToken.None);
    var geo = await SeedCanvasAsync(test, map.Id, figureCount);

    var first = await geo.GetGeoAsync(new BoxDTO { canvas_id = map.Id, count = pageSize });
    Assert.True(first.Truncated);
    Assert.Equal(first.Objects.Keys.Last(), first.NextCursor);

    var second = await geo.GetGeoAsync(new BoxDTO
    {
      canvas_id = map.Id,
      count = pageSize,
      after_id = Guid.Parse(first.NextCursor!),
    });

    // The next page follows in the database's own order by id, and the cursor is the cut itself.
    var ordered = await test.Db.GeoObjects
      .Where(g => g.canvas_id == Guid.Parse(map.Id))
      .OrderBy(g => g.id)
      .Select(g => g.id)
      .ToListAsync();

    Assert.Equal(
      ordered.Skip(pageSize).Select(id => Utils.ConvertGuidToObjectId(id)),
      second.Objects.Keys);
    Assert.False(second.Truncated);
    Assert.Null(second.NextCursor);
  }

  [Fact]
  public async Task PromotingTheReferenceSwapsItWithoutTrippingTheIndex()
  {
    await using var test = await OpenAsync();
    if (test is null)
      return;

    var map = await test.Spatial.UpsertSpaceAsync(MapSpace(), CancellationToken.None);
    var plan = await test.Spatial.UpsertSpaceAsync(PlanSpace(FloorPlanName, map.Id), CancellationToken.None);
    await test.Spatial.UpsertPlacementAsync(Placement(TestCameras.One, map.Id, reference: true), CancellationToken.None);
    await test.Spatial.UpsertPlacementAsync(Placement(TestCameras.One, plan.Id, reference: false), CancellationToken.None);

    // The unique index admits one reference at a time; the write must demote the old one first.
    await test.Spatial.UpsertPlacementAsync(Placement(TestCameras.One, plan.Id, reference: true), CancellationToken.None);

    var rows = await test.Db.DevicePlacements.Where(p => p.device_id == TestCameras.One).ToListAsync();
    Assert.Equal(2, rows.Count);
    var reference = rows.Single(r => r.is_reference);
    Assert.Equal(Guid.Parse(plan.Id),
      (await test.Db.Markers.SingleAsync(m => m.id == reference.object_id)).parent_id!.Value);

    var placements = await test.Spatial.ListPlacementsAsync(CancellationToken.None);
    Assert.Equal(2, placements.Count);
    Assert.Single(placements, p => p.IsReference);
  }

  [Fact]
  public async Task ADeviceReportedPointMovesTheNodeAndNothingElse()
  {
    await using var test = await OpenAsync();
    if (test is null)
      return;

    var map = await test.Spatial.UpsertSpaceAsync(MapSpace(), CancellationToken.None);
    await test.Spatial.UpsertPlacementAsync(Placement(TestCameras.One, map.Id, reference: true, 0.5, 0.5), CancellationToken.None);

    var replica = await test.Db.DevicePlacements.AsNoTracking().SingleAsync(p => p.device_id == TestCameras.One);
    var replicaId = replica.object_id;
    var before = await test.Db.CameraGeometries.AsNoTracking().SingleAsync(g => g.object_id == replicaId);
    var parentBefore = (await test.Db.Markers.AsNoTracking().SingleAsync(m => m.id == replicaId)).parent_id;

    var moved = await test.Spatial.MoveReferencePointAsync(TestCameras.One, 0.61, 0.71, null, CancellationToken.None);

    Assert.True(moved);
    var figure = await test.Db.GeoObjects.AsNoTracking().SingleAsync(g => g.id == replicaId);
    var point = (NetTopologySuite.Geometries.Point)figure.figure;
    Assert.Equal(0.71, point.X, 6); // longitude
    Assert.Equal(0.61, point.Y, 6); // latitude

    // A camera that says nothing about its bearing keeps the one it was mounted at: every other
    // value an administrator set stays too.
    var after = await test.Db.CameraGeometries.AsNoTracking().SingleAsync(g => g.object_id == replicaId);
    Assert.Equal(before.height_m, after.height_m);
    Assert.Equal(before.heading_deg, after.heading_deg);
    Assert.Equal(before.hfov_deg, after.hfov_deg);
    Assert.Equal(before.range_m, after.range_m);
    Assert.Equal(parentBefore, (await test.Db.Markers.AsNoTracking().SingleAsync(m => m.id == replicaId)).parent_id);

    // The canonical node keeps its place under the server: the device moved a picture, not the tree.
    var canonical = Guid.Parse(CameraObjectId.For(TestCameras.One));
    Assert.Equal(
      Guid.Parse(ServerNodeId.For(ServerId)),
      (await test.Db.Markers.AsNoTracking().SingleAsync(m => m.id == canonical)).parent_id!.Value);

    // The map's watch stream and the tracking models both hear about it.
    Assert.Contains(TestCameras.One, test.Notifier.Events.Last().Cameras);
  }

  // A camera that reports a bearing — the one on a vehicle — has its placement turned to it, while
  // the mount's height and the lens's field of view stay as the administrator set them.
  [Fact]
  public async Task ADeviceReportedBearingTurnsThePlacement()
  {
    await using var test = await OpenAsync();
    if (test is null)
      return;

    var map = await test.Spatial.UpsertSpaceAsync(MapSpace(), CancellationToken.None);
    await test.Spatial.UpsertPlacementAsync(Placement(TestCameras.One, map.Id, reference: true, 0.5, 0.5), CancellationToken.None);

    var referenceId = (await test.Db.DevicePlacements.AsNoTracking()
      .SingleAsync(p => p.device_id == TestCameras.One)).object_id;
    var before = await test.Db.CameraGeometries.AsNoTracking().SingleAsync(g => g.object_id == referenceId);
    Assert.True(await test.Spatial.MoveReferencePointAsync(TestCameras.One, 0.61, 0.71, 392.5, CancellationToken.None));

    var after = await test.Db.CameraGeometries.AsNoTracking().SingleAsync(g => g.object_id == referenceId);
    Assert.Equal(32.5, after.heading_deg, 6); // 392.5° the short way round
    Assert.Equal(before.height_m, after.height_m);
    Assert.Equal(before.hfov_deg, after.hfov_deg);
    Assert.Equal(before.range_m, after.range_m);
  }

  [Fact]
  public async Task AnUnplacedCameraHasNowhereToMove()
  {
    await using var test = await OpenAsync();
    if (test is null)
      return;

    Assert.False(await test.Spatial.MoveReferencePointAsync(TestCameras.One, 0.61, 0.71, null, CancellationToken.None));
    // Nor has it a point to compare against: the follower reads before it writes.
    Assert.Null(await test.Spatial.GetReferencePointAsync(TestCameras.One, CancellationToken.None));
  }

  // What the follower compares the first answer of a run against: the row the last run left on the
  // map, bearing included — a camera on a vehicle turns where it stands.
  [Fact]
  public async Task TheStoredReferencePointIsWhereTheCameraStandsAndWhereItLooks()
  {
    await using var test = await OpenAsync();
    if (test is null)
      return;

    var map = await test.Spatial.UpsertSpaceAsync(MapSpace(), CancellationToken.None);
    await test.Spatial.UpsertPlacementAsync(Placement(TestCameras.One, map.Id, reference: true), CancellationToken.None);

    var stored = await test.Spatial.GetReferencePointAsync(TestCameras.One, CancellationToken.None);

    Assert.NotNull(stored);
    Assert.Equal(0.5, stored.Value.Lat, 6);
    Assert.Equal(0.5, stored.Value.Lon, 6);
    Assert.Equal(90, stored.Value.HeadingDeg);
  }

  [Fact]
  public async Task ADeviceFollowingCameraRefusesACalibration()
  {
    await using var test = await OpenAsync(new HashSet<string>(StringComparer.Ordinal) { TestCameras.One });
    if (test is null)
      return;

    var map = await test.Spatial.UpsertSpaceAsync(MapSpace(), CancellationToken.None);
    await test.Spatial.UpsertPlacementAsync(Placement(TestCameras.One, map.Id, reference: true), CancellationToken.None);
    var landmark = await test.Spatial.UpsertLandmarkAsync(new Landmark
    {
      SpaceId = map.Id,
      Name = LandmarkName,
      Lat = 0.4,
      Lon = 0.4,
      HeightM = 2,
    }, CancellationToken.None);

    var marks = new GroundObservations { CameraId = TestCameras.One };
    marks.Observations.Add(new GroundObservation { LandmarkId = landmark.Id, X = 0.5f, Y = 0.5f });
    var ground = await Assert.ThrowsAsync<SpatialConfigException>(
      () => test.Spatial.SetGroundObservationsAsync(marks, CancellationToken.None));
    Assert.Contains("position from the device", ground.Message);

    // The same rule for the PTZ landmark observations: both describe a fixed standpoint.
    var observations = new PtzGeoObservations { CameraId = TestCameras.One };
    observations.Observations.Add(new PtzGeoObservation { LandmarkId = landmark.Id, Pan = 10, Tilt = -5 });
    await Assert.ThrowsAsync<SpatialConfigException>(
      () => test.Spatial.SetObservationsAsync(observations, CancellationToken.None));
  }

  // A brand-new camera's node and its registry row used to be written in one SaveChanges, and EF
  // ordered the inserts by tracking order — the row first, straight into its foreign key. Only
  // PostgreSQL notices, which is why this lives here. Found live: adding `sim-vehicle` made the
  // whole demo install fail.
  [Fact]
  public async Task ANewCamerasNodeIsWrittenBeforeItsRegistryRow()
  {
    await using var test = await OpenAsync();
    if (test is null)
      return;

    var nodes = TestWiring.DeviceNodes(test.Db, test.Map, test.Updates);
    await nodes.EnsureCameraAsync(new CameraInfo(TestCameras.Two, "new camera", "srv-new"), CancellationToken.None);

    var canonical = Guid.Parse(CameraObjectId.For(TestCameras.Two));
    Assert.NotNull(await test.Db.Markers.AsNoTracking().FirstOrDefaultAsync(m => m.id == canonical));
    Assert.Equal(TestCameras.Two, (await test.Db.DeviceNodes.AsNoTracking()
      .SingleAsync(n => n.object_id == canonical)).source_id);
  }

  // The parts are nodes of their own under the camera, and the schema cascades everything a node
  // owns -- states, alarms, events, the registry row -- when the subtree goes. Only PostgreSQL can
  // show that, because the deleted node's whole subtree is removed by the database, not by EF.
  [Fact]
  public async Task DeletingACameraTakesItsPartsAndLiveStateButKeepsTheJournal()
  {
    await using var test = await OpenAsync();
    if (test is null)
      return;

    var cameraId = TestCameras.One;
    var cameraNode = Guid.Parse(CameraObjectId.For(cameraId));
    var input = Guid.Parse(DeviceObjectId.For(
      DeviceObjectId.CameraSource, cameraId, DeviceObjectId.DigitalInputPart, PartToken));
    var relay = Guid.Parse(DeviceObjectId.For(
      DeviceObjectId.CameraSource, cameraId, DeviceObjectId.RelayPart, PartToken));
    var nodes = new[] { cameraNode, input, relay };

    test.Db.Markers.AddRange(
      new DBMarker { id = cameraNode, name = CameraLabel },
      new DBMarker { id = input, parent_id = cameraNode, name = InputLabel },
      new DBMarker { id = relay, parent_id = cameraNode, name = "relay 1" });
    await test.Db.SaveChangesAsync();

    test.Db.DeviceNodes.Add(TestCameras.DeviceNode(cameraId, cameraNode));
    test.Db.DeviceNodes.Add(new DBDeviceNode
    {
      object_id = input, source_kind = DeviceObjectId.CameraSource, source_id = cameraId,
      part_kind = DeviceObjectId.DigitalInputPart, part_token = PartToken,
    });
    test.Db.DeviceNodes.Add(new DBDeviceNode
    {
      object_id = relay, source_kind = DeviceObjectId.CameraSource, source_id = cameraId,
      part_kind = DeviceObjectId.RelayPart, part_token = PartToken,
    });
    // The registry rows follow their objects, and then the states and alarms: EF does not know
    // any of these point at objects, and would otherwise insert a child before its parent.
    await test.Db.SaveChangesAsync();

    foreach (var id in nodes)
    {
      test.Db.ObjectStates.Add(new DBObjectState
      {
        id = id,
        timestamp = DateTime.UtcNow,
        states = [new DBObjectStateValue { object_id = id, state = "SENSOR_OPEN" }],
      });
      test.Db.AlarmStates.Add(new DBAlarmState { id = id, alarm = true });
      test.Db.Events.Add(new DBEvent
      {
        id = Guid.NewGuid(), object_id = id, event_name = "sensor", timestamp = DateTime.UtcNow,
      });
    }
    await test.Db.SaveChangesAsync();

    var cameraNodes = TestWiring.DeviceNodes(test.Db, test.Map, test.Updates);
    await cameraNodes.RemoveCameraAsync(cameraId, CancellationToken.None);

    Assert.Empty(await test.Db.Markers.Where(m => nodes.Contains(m.id)).ToListAsync());
    Assert.Empty(await test.Db.DeviceNodes.Where(n => n.source_id == cameraId).ToListAsync());
    Assert.Empty(await test.Db.ObjectStates.Where(s => nodes.Contains(s.id)).ToListAsync());
    Assert.Empty(await test.Db.AlarmStates.Where(s => nodes.Contains(s.id)).ToListAsync());
    // The journal outlives the nodes since 0003: recreating the same camera id joins it again.
    Assert.Equal(
      nodes.Length,
      await test.Db.Events.CountAsync(e => nodes.Contains(e.object_id)));
  }

  // A picture with a device diagram under it is the ordinary state of a camera the demo installed.
  // The schema cascades a diagram's parts away with the diagram, and EF does not model that foreign
  // key: in one batch it may delete the diagram first, and the parts' own delete then affects no
  // row and throws. Only PostgreSQL shows this, because the in-memory provider has no cascades.
  [Fact]
  public async Task RemovingAPictureTakesItsDiagramAndItsPartsWithoutTrippingTheCascade()
  {
    await using var test = await OpenAsync();
    if (test is null)
      return;

    var cameraId = TestCameras.One;
    var map = await test.Spatial.UpsertSpaceAsync(MapSpace(), CancellationToken.None);
    await test.Spatial.UpsertPlacementAsync(
      Placement(cameraId, map.Id, reference: true), CancellationToken.None);

    var picture = await test.Db.DevicePlacements.AsNoTracking()
      .SingleAsync(p => p.device_id == cameraId);
    var diagram = Guid.Parse(DeviceObjectId.ForDeviceDiagram(
      DeviceObjectId.CameraSource, cameraId, IDeviceDiagramService.DefaultSlot));
    var part = Guid.Parse(DeviceObjectId.For(
      DeviceObjectId.CameraSource, cameraId, DeviceObjectId.DigitalInputPart, PartToken));
    var replica = Guid.NewGuid();

    test.Db.Markers.AddRange(
      new DBMarker { id = diagram, parent_id = picture.object_id, name = RearPanelLabel },
      new DBMarker { id = part, parent_id = Guid.Parse(CameraObjectId.For(cameraId)), name = InputLabel },
      new DBMarker { id = replica, parent_id = diagram, owner_id = part, name = InputLabel });
    // The registry rows point at objects, and EF does not model that either: each step is saved
    // once its parents are in the database.
    await test.Db.SaveChangesAsync();

    test.Db.DeviceDiagrams.Add(new DBDeviceDiagram
    {
      object_id = diagram,
      source_kind = DeviceObjectId.CameraSource,
      source_id = cameraId,
      slot = IDeviceDiagramService.DefaultSlot,
    });
    await test.Db.SaveChangesAsync();

    test.Db.DeviceDiagramParts.Add(new DBDeviceDiagramPart
    {
      diagram_object_id = diagram,
      region_key = "input",
      part_object_id = part,
      replica_object_id = replica,
    });
    await test.Db.SaveChangesAsync();

    Assert.True(await test.Spatial.RemovePlacementAsync(
      cameraId, Guid.Parse(map.Id), CancellationToken.None));

    Assert.Empty(await test.Db.DeviceDiagramParts.ToListAsync());
    Assert.Empty(await test.Db.DeviceDiagrams.ToListAsync());
    Assert.False(await test.Db.Markers.AnyAsync(m => m.id == diagram || m.id == replica));
  }

  // A logical object's behaviour is a typed row in the map, not a free-form property: the schema
  // holds the vocabulary and the rule that an alarm needs a contact state to follow.
  [Fact]
  public async Task DeviceObjectSettingsAreTypedAndFollowTheirNode()
  {
    await using var test = await OpenAsync();
    if (test is null)
      return;

    var node = Guid.NewGuid();
    test.Db.Markers.Add(new DBMarker { id = node, name = CameraLabel });
    await test.Db.SaveChangesAsync();

    var store = new VmsMap.Domain.Arming.DeviceObjectSettingsStore(test.Db);
    await store.SetAsync(
      node.ToString(), VmsMap.Domain.Arming.ArmMode.Disarmed, TriggerOnClosed, true,
      CancellationToken.None);

    var read = await store.GetAsync(node.ToString(), CancellationToken.None);
    Assert.Equal(VmsMap.Domain.Arming.ArmMode.Disarmed, read.Mode);
    Assert.Equal(TriggerOnClosed, read.TriggerOn);
    Assert.True(read.AlarmEnabled);

    // An alarm cannot follow a contact state that was never named.
    await Assert.ThrowsAsync<DbUpdateException>(() => store.SetAsync(
      node.ToString(), VmsMap.Domain.Arming.ArmMode.Disarmed, null, true,
      CancellationToken.None));

    // Deleting the node takes its settings with it, through the schema's cascade.
    await test.Db.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM objects WHERE id = {node}");
    Assert.False(await test.Db.DeviceObjectSettings.AnyAsync(r => r.object_id == node));
  }

  // ── The general delete takes the specialized steps ───────────────────────────────────────

  [Fact]
  public async Task DeletingALandmarkThroughTheGeneralPathTellsItsObservers()
  {
    await using var test = await OpenAsync();
    if (test is null)
      return;

    var map = await test.Spatial.UpsertSpaceAsync(MapSpace(), CancellationToken.None);
    await test.Spatial.UpsertPlacementAsync(
      Placement(TestCameras.One, map.Id, reference: true), CancellationToken.None);
    var landmark = await test.Spatial.UpsertLandmarkAsync(new Landmark
    {
      SpaceId = map.Id,
      Name = LandmarkName,
      Lat = 0.4,
      Lon = 0.4,
      HeightM = 2,
    }, CancellationToken.None);

    var observations = new PtzGeoObservations { CameraId = TestCameras.One };
    observations.Observations.Add(new PtzGeoObservation { LandmarkId = landmark.Id, Pan = 10, Tilt = -5 });
    await test.Spatial.SetObservationsAsync(observations, CancellationToken.None);

    var removed = await test.Spatial.RemoveSubtreeAsync([landmark.Id], CancellationToken.None);

    Assert.True(removed > 0);
    Assert.False(await test.Db.Landmarks.AnyAsync());
    Assert.False(await test.Db.PtzGeoObservations.AnyAsync());
    Assert.False(await test.Db.Markers.AnyAsync(m => m.id == Guid.Parse(landmark.Id)));

    // The camera that was calibrated on it loses a model, and learns so on the same event.
    var last = test.Notifier.Events.Last();
    Assert.Contains(landmark.Id, last.Objects);
    Assert.Contains(TestCameras.One, last.Cameras);
  }

  [Fact]
  public async Task DeletingASpaceThroughTheGeneralPathDoesWhatRemovingTheSpaceDoes()
  {
    await using var test = await OpenAsync();
    if (test is null)
      return;

    var map = await test.Spatial.UpsertSpaceAsync(MapSpace(), CancellationToken.None);
    var plan = await test.Spatial.UpsertSpaceAsync(PlanSpace(FloorPlanName, map.Id), CancellationToken.None);
    await test.Spatial.UpsertPlacementAsync(
      Placement(TestCameras.One, plan.Id, reference: true), CancellationToken.None);
    var landmark = await test.Spatial.UpsertLandmarkAsync(new Landmark
    {
      SpaceId = plan.Id,
      Name = LandmarkName,
      Lat = 0.4,
      Lon = 0.4,
      HeightM = 2,
    }, CancellationToken.None);

    var removed = await test.Spatial.RemoveSubtreeAsync([plan.Id], CancellationToken.None);

    Assert.True(removed > 0);
    Assert.False(await test.Db.Spaces.AnyAsync(s => s.object_id == Guid.Parse(plan.Id)));
    Assert.False(await test.Db.Landmarks.AnyAsync());
    Assert.False(await test.Db.Markers.AnyAsync(m => m.id == Guid.Parse(landmark.Id)));
    Assert.False(await test.Db.DevicePlacements.AnyAsync(p => p.object_id == Guid.Parse(landmark.Id)));

    // The placement inside the plan went with it, and the camera that stood there is named.
    Assert.False(await test.Db.DevicePlacements.AnyAsync());
    Assert.Contains(TestCameras.One, test.Notifier.Events.Last().Cameras);
  }

  [Fact]
  public async Task DeletingAPictureThroughTheGeneralPathTakesItsDiagram()
  {
    await using var test = await OpenAsync();
    if (test is null)
      return;

    var map = await test.Spatial.UpsertSpaceAsync(MapSpace(), CancellationToken.None);
    await test.Spatial.UpsertPlacementAsync(
      Placement(TestCameras.One, map.Id, reference: true), CancellationToken.None);

    var picture = await test.Db.DevicePlacements.AsNoTracking()
      .SingleAsync(p => p.device_id == TestCameras.One);
    var diagram = Guid.Parse(DeviceObjectId.ForDeviceDiagram(
      DeviceObjectId.CameraSource, TestCameras.One, IDeviceDiagramService.DefaultSlot));

    test.Db.Markers.Add(new DBMarker
    {
      id = diagram,
      parent_id = picture.object_id,
      name = RearPanelLabel,
    });
    await test.Db.SaveChangesAsync();
    test.Db.DeviceDiagrams.Add(new DBDeviceDiagram
    {
      object_id = diagram,
      source_kind = DeviceObjectId.CameraSource,
      source_id = TestCameras.One,
      slot = IDeviceDiagramService.DefaultSlot,
    });
    await test.Db.SaveChangesAsync();

    var removed = await test.Spatial.RemoveSubtreeAsync(
      [Utils.ConvertGuidToObjectId(picture.object_id)], CancellationToken.None);

    Assert.True(removed > 0);
    Assert.False(await test.Db.DeviceDiagrams.AnyAsync());
    Assert.False(await test.Db.Markers.AnyAsync(m => m.id == diagram || m.id == picture.object_id));
    Assert.False(await test.Db.DevicePlacements.AnyAsync());
  }
}
