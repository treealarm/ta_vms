using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Vms.Map;
using VmsMap.Clients;
using VmsMap.Db;
using VmsMap.Domain;
using VmsMap.PubSub;

namespace VmsMap.Tests;

// The spatial module on the in-memory provider: the tree mapping, the placement rules, landmarks,
// observations and plan metadata. The paths that need PostgreSQL -- the recursive subtree delete
// and the cascades -- are in SpatialPostgresTests.
public class SpatialDbTests
{
  // The fixtures these tests share.
  private const string CameraNamePrefix = "Camera ";
  private const string ServerId = "srv";
  private const string FloorPlanName = "floor";
  private const string LandmarkName = "corner";
  private const string FirstMapName = "first";
  private const string SecondMapName = "second";
  private const string OwnWorldPlanName = "own world";
  private const string ElsewhereLandmarkName = "elsewhere";
  private const string MapName = "main";
  private const string DistrictLabel = "district";
  private const string PngMime = "image/png";
  private const string BuildingLevel = "building";

  private sealed class FakeCatalog : ICameraCatalog
  {
    public HashSet<string> Known { get; } = new(StringComparer.Ordinal) { TestCameras.One, TestCameras.Two };

    public Task<CameraInfo?> GetAsync(string cameraId, CancellationToken ct) =>
      Task.FromResult(Known.Contains(cameraId) ? new CameraInfo(cameraId, CameraNamePrefix + cameraId, ServerId) : null);

    public Task<List<CameraInfo>> ListAsync(string? serverId, CancellationToken ct) =>
      Task.FromResult(Known.Select(id => new CameraInfo(id, CameraNamePrefix + id, ServerId)).ToList());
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
    VmsMapDbContext Db, MapDb Map, SpatialDb Spatial, FakeCatalog Catalog, RecordingNotifier Notifier);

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
    var trackService = new TrackService(db, levels);
    var geo = new GeoService(db, levels);
    var tracks = new TracksUpdateService(map, trackService, geo);
    var updates = new MapUpdateService(db, map, tracks, states);
    var catalog = new FakeCatalog();
    var devices = new TestDeviceCatalog();
    foreach (var id in catalog.Known)
    {
      devices.Summaries[id] = new DeviceSummaryInfo(
        id, DeviceObjectId.CameraSource, "onvif", CameraNamePrefix + id, true, null, 1, ServerId);
    }
    var notifier = new RecordingNotifier();

    return new Services(db, map, new SpatialDb(db, map, updates, geo, catalog, devices, notifier, TestWiring.CameraArming(db, map)), catalog, notifier);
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

  private static Space PlanSpace(string name, string parentId, bool real = true, params (double Lat, double Lon)[] footprint)
  {
    var space = new Space
    {
      Name = name,
      ParentId = parentId,
      Kind = SpaceKind.Plan,
      RealCoordinates = real,
      View = new GeoBounds
      {
        SouthWest = new Coordinate { Lat = 0, Lon = 0 },
        NorthEast = new Coordinate { Lat = 1, Lon = 1 },
      },
    };
    space.Footprint.AddRange(footprint.Select(p => new Coordinate { Lat = p.Lat, Lon = p.Lon }));
    return space;
  }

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

  private static Landmark LandmarkAt(string spaceId, string name, double lat = 0.4, double lon = 0.4) => new()
  {
    SpaceId = spaceId,
    Name = name,
    Lat = lat,
    Lon = lon,
    HeightM = 2,
  };

  private static async Task<BaseMarkerDTO> Node(MapDb map, string name, string? parentId = null)
  {
    var node = new BaseMarkerDTO { name = name, parent_id = parentId };
    await map.UpdateHierarchyAsync([node]);
    return node;
  }

  [Fact]
  public async Task SpaceIsATreeNodeWithItsFootprintOnTheParentCanvas()
  {
    var test = Create();

    var map = await test.Spatial.UpsertSpaceAsync(MapSpace(), CancellationToken.None);
    (double Lat, double Lon)[] footprint = [(0.1, 0.1), (0.2, 0.1), (0.1, 0.2)];
    var plan = await test.Spatial.UpsertSpaceAsync(
      PlanSpace(FloorPlanName, map.Id, real: true, footprint),
      CancellationToken.None);

    var marker = await test.Db.Markers.SingleAsync(m => m.id == Guid.Parse(plan.Id));
    Assert.Equal(FloorPlanName, marker.name);
    Assert.Equal(Guid.Parse(map.Id), marker.parent_id!.Value);

    var row = await test.Db.Spaces.SingleAsync(s => s.object_id == Guid.Parse(plan.Id));
    Assert.Equal(SpaceKinds.Plan, row.kind);

    var figure = await test.Db.GeoObjects.SingleAsync(g => g.id == Guid.Parse(plan.Id));
    Assert.IsType<NetTopologySuite.Geometries.Polygon>(figure.figure);
    // The footprint is drawn on the map, the nearest canvas ancestor.
    Assert.Equal(Guid.Parse(map.Id), figure.canvas_id);

    var spaces = await test.Spatial.ListSpacesAsync(CancellationToken.None);
    Assert.Equal(2, spaces.Spaces.Count);
    Assert.Equal(footprint.Length, spaces.Spaces.Single(s => s.Id == plan.Id).Footprint.Count);
  }

  [Fact]
  public async Task MapCannotBeNestedAndASpaceCannotChangeKind()
  {
    var test = Create();
    var map = await test.Spatial.UpsertSpaceAsync(MapSpace(), CancellationToken.None);

    var nestedMap = MapSpace("nested");
    nestedMap.ParentId = map.Id;
    await Assert.ThrowsAsync<SpatialConfigException>(
      () => test.Spatial.UpsertSpaceAsync(nestedMap, CancellationToken.None));

    var plan = PlanSpace(FloorPlanName, map.Id);
    await test.Spatial.UpsertSpaceAsync(plan, CancellationToken.None);
    var changed = plan.Clone();
    changed.Kind = SpaceKind.Map;
    await Assert.ThrowsAsync<SpatialConfigException>(
      () => test.Spatial.UpsertSpaceAsync(changed, CancellationToken.None));
  }

  [Fact]
  public async Task SiblingSpacesCannotShareAName()
  {
    var test = Create();
    await test.Spatial.UpsertSpaceAsync(MapSpace(MapName), CancellationToken.None);
    await Assert.ThrowsAsync<SpatialConfigException>(
      () => test.Spatial.UpsertSpaceAsync(MapSpace(MapName), CancellationToken.None));
  }

  [Fact]
  public async Task ASpaceCannotBePutInsideItsOwnDescendant()
  {
    var test = Create();
    var map = await test.Spatial.UpsertSpaceAsync(MapSpace(), CancellationToken.None);
    var plan = await test.Spatial.UpsertSpaceAsync(PlanSpace(FloorPlanName, map.Id), CancellationToken.None);

    map.ParentId = plan.Id;
    await Assert.ThrowsAsync<SpatialConfigException>(
      () => test.Spatial.UpsertSpaceAsync(map, CancellationToken.None));
  }

  [Fact]
  public async Task FirstPlacementBecomesTheReferenceOnAReplica()
  {
    var test = Create();
    var map = await test.Spatial.UpsertSpaceAsync(MapSpace(), CancellationToken.None);

    // The client asked for a picture, but this is the camera's first placement.
    await test.Spatial.UpsertPlacementAsync(Placement(TestCameras.One, map.Id, reference: false), CancellationToken.None);

    var canonical = Guid.Parse(CameraObjectId.For(TestCameras.One));
    var row = await test.Db.DevicePlacements.SingleAsync(p => p.device_id == TestCameras.One);
    Assert.NotEqual(canonical, row.object_id);
    Assert.True(row.is_reference);
    var geometry = await test.Db.CameraGeometries.SingleAsync(g => g.object_id == row.object_id);
    Assert.Equal(90.0, geometry.heading_deg);

    var replica = await test.Db.Markers.SingleAsync(m => m.id == row.object_id);
    Assert.Equal(canonical, replica.owner_id);
    Assert.Equal(Guid.Parse(map.Id), replica.parent_id!.Value);
    Assert.Equal(row.object_id, (await test.Db.GeoObjects.SingleAsync(g => g.id == row.object_id)).id);

    // The canonical node is where the model puts it -- under its server -- and carries no picture.
    var canonicalMarker = await test.Db.Markers.SingleAsync(m => m.id == canonical);
    Assert.Equal(Guid.Parse(ServerNodeId.For(ServerId)), canonicalMarker.parent_id!.Value);
    Assert.False(await test.Db.GeoObjects.AnyAsync(g => g.id == canonical));
    Assert.False(await test.Db.DevicePlacements.AnyAsync(p => p.object_id == canonical));

    var reference = (await test.Spatial.ListPlacementsAsync(CancellationToken.None))
      .Single(placement => placement.IsReference);
    Assert.Equal(0.5, reference.Lat);
    Assert.Equal(DeviceObjectId.CameraSource, reference.Kind);
    Assert.Equal(row.object_id.ToString(), reference.NodeId);
  }

  // A position is not the whole figure: the zoom layer the administrator put the picture on, and
  // the radius a point may be drawn with, are set elsewhere and must survive a move -- including
  // the one the camera reports about itself.
  [Fact]
  public async Task AMoveKeepsTheZoomLayerAndTheRadius()
  {
    var test = Create();
    var map = await test.Spatial.UpsertSpaceAsync(MapSpace(), CancellationToken.None);
    await test.Spatial.UpsertPlacementAsync(
      Placement(TestCameras.One, map.Id, reference: true), CancellationToken.None);

    var row = await test.Db.DevicePlacements.SingleAsync(p => p.device_id == TestCameras.One);
    var figure = await test.Db.GeoObjects.SingleAsync(g => g.id == row.object_id);
    figure.zoom_level = BuildingLevel;
    figure.radius = 4;
    await test.Db.SaveChangesAsync();

    await test.Spatial.UpsertPlacementAsync(
      Placement(TestCameras.One, map.Id, reference: true, lat: 0.7, lon: 0.7), CancellationToken.None);
    Assert.True(await test.Spatial.MoveReferencePointAsync(
      TestCameras.One, 0.8, 0.8, null, CancellationToken.None));

    var moved = await test.Db.GeoObjects.AsNoTracking().SingleAsync(g => g.id == row.object_id);
    Assert.Equal(BuildingLevel, moved.zoom_level);
    Assert.Equal(4, moved.radius);
    Assert.Equal(0.8, moved.figure.Coordinate.Y);
  }

  [Fact]
  public async Task APictureInAnotherSpaceIsAReplicaOfTheCameraNode()
  {
    var test = Create();
    var map = await test.Spatial.UpsertSpaceAsync(MapSpace(), CancellationToken.None);
    var plan = await test.Spatial.UpsertSpaceAsync(PlanSpace(FloorPlanName, map.Id), CancellationToken.None);

    await test.Spatial.UpsertPlacementAsync(Placement(TestCameras.One, map.Id, reference: true), CancellationToken.None);
    await test.Spatial.UpsertPlacementAsync(
      Placement(TestCameras.One, plan.Id, reference: false, lat: 0.2, lon: 0.2), CancellationToken.None);

    var canonical = Guid.Parse(CameraObjectId.For(TestCameras.One));
    var picture = await test.Db.DevicePlacements.SingleAsync(p => p.device_id == TestCameras.One && !p.is_reference);
    Assert.NotEqual(canonical, picture.object_id);

    var replica = await test.Db.Markers.SingleAsync(m => m.id == picture.object_id);
    Assert.Equal(canonical, replica.owner_id);
    Assert.Equal(Guid.Parse(plan.Id), replica.parent_id!.Value);

    var placements = await test.Spatial.ListPlacementsAsync(CancellationToken.None);
    Assert.Equal(2, placements.Count);
    Assert.Single(placements, p => p.IsReference);
  }

  [Fact]
  public async Task MovingTheReferenceLeavesTheOldReplicaAsAPicture()
  {
    var test = Create();
    var map = await test.Spatial.UpsertSpaceAsync(MapSpace(), CancellationToken.None);
    var plan = await test.Spatial.UpsertSpaceAsync(PlanSpace(FloorPlanName, map.Id), CancellationToken.None);

    await test.Spatial.UpsertPlacementAsync(
      Placement(TestCameras.One, map.Id, reference: true, lat: 0.3, lon: 0.3), CancellationToken.None);
    await test.Spatial.UpsertPlacementAsync(
      Placement(TestCameras.One, plan.Id, reference: true, lat: 0.2, lon: 0.2), CancellationToken.None);

    var rows = await test.Db.DevicePlacements.Where(p => p.device_id == TestCameras.One).ToListAsync();
    Assert.Equal(2, rows.Count);
    Assert.Single(rows, r => r.is_reference);

    // The reference is the plan's replica, and the map's replica keeps its place and figure.
    var reference = rows.Single(r => r.is_reference);
    Assert.Equal(Guid.Parse(plan.Id), (await test.Db.Markers.SingleAsync(m => m.id == reference.object_id)).parent_id);
    var picture = rows.Single(r => !r.is_reference);
    Assert.Equal(Guid.Parse(map.Id), (await test.Db.GeoObjects.SingleAsync(g => g.id == picture.object_id)).canvas_id);

    // The canonical node never moved.
    var canonical = Guid.Parse(CameraObjectId.For(TestCameras.One));
    Assert.Equal(
      Guid.Parse(ServerNodeId.For(ServerId)),
      (await test.Db.Markers.SingleAsync(m => m.id == canonical)).parent_id!.Value);
  }

  [Fact]
  public async Task PromotingAPictureKeepsTheOldReferenceAsAPicture()
  {
    var test = Create();
    var map = await test.Spatial.UpsertSpaceAsync(MapSpace(), CancellationToken.None);
    var plan = await test.Spatial.UpsertSpaceAsync(PlanSpace(FloorPlanName, map.Id), CancellationToken.None);

    await test.Spatial.UpsertPlacementAsync(Placement(TestCameras.One, map.Id, reference: true), CancellationToken.None);
    await test.Spatial.UpsertPlacementAsync(Placement(TestCameras.One, plan.Id, reference: false), CancellationToken.None);

    // Promote the picture: the flag moves to the replica that already stands there.
    var planRow = (await test.Db.DevicePlacements.AsNoTracking()
      .Where(p => p.device_id == TestCameras.One).ToListAsync())
      .Single(p => !p.is_reference);
    await test.Spatial.UpsertPlacementAsync(Placement(TestCameras.One, plan.Id, reference: true), CancellationToken.None);

    var rows = await test.Db.DevicePlacements.Where(p => p.device_id == TestCameras.One).ToListAsync();
    Assert.Equal(2, rows.Count);
    var reference = Assert.Single(rows, r => r.is_reference);
    Assert.Equal(planRow.object_id, reference.object_id);
    var picture = rows.Single(r => !r.is_reference);
    Assert.Equal(
      Guid.Parse(map.Id),
      (await test.Db.GeoObjects.SingleAsync(g => g.id == picture.object_id)).canvas_id);
  }

  [Fact]
  public async Task ACameraUnderAContainerIsStillPlacedOnItsCanvas()
  {
    var test = Create();
    var map = await test.Spatial.UpsertSpaceAsync(MapSpace(), CancellationToken.None);
    var district = await Node(test.Map, DistrictLabel, map.Id);

    await test.Spatial.UpsertPlacementAsync(Placement(TestCameras.One, map.Id, reference: true), CancellationToken.None);
    var row = await test.Db.DevicePlacements.SingleAsync(p => p.device_id == TestCameras.One);

    // The administrator moves the camera's replica into a container polygon on the same canvas.
    await test.Map.UpdateHierarchyAsync([
      new BaseMarkerDTO { id = row.object_id.ToString(), parent_id = district.id, name = CameraNamePrefix + TestCameras.One }]);

    // The placement names the canvas, not the parent.
    var placement = Assert.Single(await test.Spatial.ListPlacementsAsync(CancellationToken.None));
    Assert.Equal(map.Id, placement.SpaceId);

    var model = await test.Spatial.GetCameraSpatialModelAsync(TestCameras.One, CancellationToken.None);
    Assert.True(model.Found);
    Assert.Equal(map.Id, model.Space.Id);

    // Writing the placement again on the same canvas keeps the container: a camera stays where
    // the administrator put it, only its point moves.
    await test.Spatial.UpsertPlacementAsync(
      Placement(TestCameras.One, map.Id, reference: true, lat: 0.6, lon: 0.6), CancellationToken.None);
    Assert.Equal(Guid.Parse(district.id!), (await test.Db.Markers.SingleAsync(m => m.id == row.object_id)).parent_id!.Value);
  }

  [Fact]
  public async Task MovingAReferenceOffItsCanvasLeavesTheOldReplicaOnThatCanvas()
  {
    var test = Create();
    var first = await test.Spatial.UpsertSpaceAsync(MapSpace(FirstMapName), CancellationToken.None);
    var second = await test.Spatial.UpsertSpaceAsync(MapSpace(SecondMapName), CancellationToken.None);
    var district = await Node(test.Map, DistrictLabel, first.Id);

    await test.Spatial.UpsertPlacementAsync(Placement(TestCameras.One, first.Id, reference: true), CancellationToken.None);
    var firstRow = await test.Db.DevicePlacements.AsNoTracking().SingleAsync(p => p.device_id == TestCameras.One);
    await test.Map.UpdateHierarchyAsync([
      new BaseMarkerDTO { id = firstRow.object_id.ToString(), parent_id = district.id, name = CameraNamePrefix + TestCameras.One }]);

    await test.Spatial.UpsertPlacementAsync(Placement(TestCameras.One, second.Id, reference: true), CancellationToken.None);

    // The new replica is the reference; the old one stays a picture where it stood, container and all.
    var rows = await test.Db.DevicePlacements.Where(p => p.device_id == TestCameras.One).ToListAsync();
    Assert.Equal(2, rows.Count);
    var reference = Assert.Single(rows, r => r.is_reference);
    Assert.NotEqual(firstRow.object_id, reference.object_id);
    Assert.Equal(
      Guid.Parse(first.Id),
      (await test.Db.GeoObjects.SingleAsync(g => g.id == firstRow.object_id)).canvas_id);
    Assert.Equal(
      Guid.Parse(district.id!),
      (await test.Db.Markers.SingleAsync(m => m.id == firstRow.object_id)).parent_id!.Value);

    // The canonical node never moved.
    var canonical = Guid.Parse(CameraObjectId.For(TestCameras.One));
    Assert.Equal(
      Guid.Parse(ServerNodeId.For(ServerId)),
      (await test.Db.Markers.SingleAsync(m => m.id == canonical)).parent_id!.Value);
  }

  [Fact]
  public async Task RemovingTheReferenceTakesOnlyItsReplica()
  {
    var test = Create();
    var map = await test.Spatial.UpsertSpaceAsync(MapSpace(), CancellationToken.None);
    var plan = await test.Spatial.UpsertSpaceAsync(PlanSpace(FloorPlanName, map.Id), CancellationToken.None);
    await test.Spatial.UpsertPlacementAsync(Placement(TestCameras.One, map.Id, reference: true), CancellationToken.None);
    await test.Spatial.UpsertPlacementAsync(Placement(TestCameras.One, plan.Id, reference: false), CancellationToken.None);

    Assert.True(await test.Spatial.RemovePlacementAsync(TestCameras.One, Guid.Parse(map.Id), CancellationToken.None));

    // The canonical node stays under its server, without a position.
    var canonical = Guid.Parse(CameraObjectId.For(TestCameras.One));
    var marker = await test.Db.Markers.SingleAsync(m => m.id == canonical);
    Assert.Equal(Guid.Parse(ServerNodeId.For(ServerId)), marker.parent_id!.Value);
    Assert.False(await test.Db.GeoObjects.AnyAsync(g => g.id == canonical));

    // The picture on the plan stays, and it still points at the node.
    var picture = await test.Db.DevicePlacements.SingleAsync(p => p.device_id == TestCameras.One);
    Assert.False(picture.is_reference);
    Assert.Equal(canonical, (await test.Db.Markers.SingleAsync(m => m.id == picture.object_id)).owner_id);
  }

  [Fact]
  public async Task RemovingAPictureDeletesItsNode()
  {
    var test = Create();
    var map = await test.Spatial.UpsertSpaceAsync(MapSpace(), CancellationToken.None);
    var plan = await test.Spatial.UpsertSpaceAsync(PlanSpace(FloorPlanName, map.Id), CancellationToken.None);
    await test.Spatial.UpsertPlacementAsync(Placement(TestCameras.One, map.Id, reference: true), CancellationToken.None);
    await test.Spatial.UpsertPlacementAsync(Placement(TestCameras.One, plan.Id, reference: false), CancellationToken.None);

    var picture = await test.Db.DevicePlacements.AsNoTracking()
      .SingleAsync(p => p.device_id == TestCameras.One && !p.is_reference);
    Assert.True(await test.Spatial.RemovePlacementAsync(TestCameras.One, Guid.Parse(plan.Id), CancellationToken.None));

    var remaining = await test.Db.DevicePlacements.SingleAsync(p => p.device_id == TestCameras.One);
    Assert.True(remaining.is_reference);
    Assert.False(await test.Db.Markers.AnyAsync(m => m.id == picture.object_id));

    // The canonical node keeps the camera's own name; the picture left is named after it and its
    // own number.
    Assert.Equal(1, await test.Db.Markers.CountAsync(m => m.name == CameraNamePrefix + TestCameras.One));
    Assert.Equal(1, await test.Db.Markers.CountAsync(m => m.name == CameraNamePrefix + TestCameras.One + " rep1"));
  }

  [Fact]
  public async Task RemovingAPictureTakesTheCameraDiagramHangingUnderIt()
  {
    var test = Create();
    var map = await test.Spatial.UpsertSpaceAsync(MapSpace(), CancellationToken.None);
    await test.Spatial.UpsertPlacementAsync(Placement(TestCameras.One, map.Id, reference: true), CancellationToken.None);

    var picture = await test.Db.DevicePlacements.AsNoTracking()
      .SingleAsync(p => p.device_id == TestCameras.One);

    // The device's diagram, nested under the camera's picture on the canvas: the plan shows it
    // under the camera, and taking the camera's picture away takes the drawing with it.
    var diagram = DeviceObjectId.ForDeviceDiagram(
      DeviceObjectId.CameraSource, TestCameras.One, IDeviceDiagramService.DefaultSlot);
    await test.Map.UpdateHierarchyAsync([
      new BaseMarkerDTO { id = diagram, parent_id = picture.object_id.ToString(), name = "camera / rear panel" }
    ]);
    test.Db.DeviceDiagrams.Add(new DBDeviceDiagram
    {
      object_id = Guid.Parse(diagram),
      source_kind = DeviceObjectId.CameraSource,
      source_id = TestCameras.One,
      slot = IDeviceDiagramService.DefaultSlot,
    });
    await test.Db.SaveChangesAsync();

    Assert.True(await test.Spatial.RemovePlacementAsync(TestCameras.One, Guid.Parse(map.Id), CancellationToken.None));

    Assert.False(await test.Db.Markers.AnyAsync(m => m.id == Guid.Parse(diagram)));
    Assert.Empty(await test.Db.DeviceDiagrams.ToListAsync());
  }

  [Fact]
  public async Task UnknownDeviceIsRejected()
  {
    var test = Create();
    var map = await test.Spatial.UpsertSpaceAsync(MapSpace(), CancellationToken.None);

    await Assert.ThrowsAsync<SpatialConfigException>(
      () => test.Spatial.UpsertPlacementAsync(Placement("ghost", map.Id, reference: true), CancellationToken.None));
  }

  [Fact]
  public async Task LandmarkIsANodeAndCannotMoveToAnotherSpace()
  {
    var test = Create();
    var map = await test.Spatial.UpsertSpaceAsync(MapSpace(), CancellationToken.None);
    var plan = await test.Spatial.UpsertSpaceAsync(PlanSpace(FloorPlanName, map.Id), CancellationToken.None);

    var landmark = await test.Spatial.UpsertLandmarkAsync(LandmarkAt(map.Id, LandmarkName), CancellationToken.None);
    var marker = await test.Db.Markers.SingleAsync(m => m.id == Guid.Parse(landmark.Id));
    Assert.Equal(LandmarkName, marker.name);
    Assert.Equal(Guid.Parse(map.Id), marker.parent_id!.Value);
    Assert.Equal(2.0, (await test.Db.Landmarks.SingleAsync(l => l.object_id == Guid.Parse(landmark.Id))).height_m);

    landmark.SpaceId = plan.Id;
    await Assert.ThrowsAsync<SpatialConfigException>(
      () => test.Spatial.UpsertLandmarkAsync(landmark, CancellationToken.None));

    Assert.Single(await test.Spatial.ListLandmarksAsync(Guid.Parse(map.Id), CancellationToken.None));
    Assert.True(await test.Spatial.RemoveLandmarkAsync(Guid.Parse(landmark.Id), CancellationToken.None));
    Assert.False(await test.Db.Markers.AnyAsync(m => m.id == Guid.Parse(landmark.Id)));
  }

  [Fact]
  public async Task ObservationsNeedAReferenceAndSharedGeometry()
  {
    var test = Create();
    var map = await test.Spatial.UpsertSpaceAsync(MapSpace(), CancellationToken.None);
    var plan = await test.Spatial.UpsertSpaceAsync(PlanSpace(FloorPlanName, map.Id), CancellationToken.None);
    var world = await test.Spatial.UpsertSpaceAsync(PlanSpace(OwnWorldPlanName, map.Id, real: false), CancellationToken.None);
    var landmark = await test.Spatial.UpsertLandmarkAsync(LandmarkAt(map.Id, LandmarkName), CancellationToken.None);
    var foreign = await test.Spatial.UpsertLandmarkAsync(LandmarkAt(world.Id, ElsewhereLandmarkName), CancellationToken.None);

    var observations = new PtzGeoObservations { CameraId = TestCameras.One };
    observations.Observations.Add(new PtzGeoObservation { LandmarkId = landmark.Id, Pan = 10, Tilt = -5 });
    await Assert.ThrowsAsync<SpatialConfigException>(
      () => test.Spatial.SetObservationsAsync(observations, CancellationToken.None));

    await test.Spatial.UpsertPlacementAsync(Placement(TestCameras.One, map.Id, reference: true), CancellationToken.None);
    await test.Spatial.SetObservationsAsync(observations, CancellationToken.None);

    var foreignObservations = new PtzGeoObservations { CameraId = TestCameras.One };
    foreignObservations.Observations.Add(new PtzGeoObservation { LandmarkId = foreign.Id, Pan = 10, Tilt = -5 });
    await Assert.ThrowsAsync<SpatialConfigException>(
      () => test.Spatial.SetObservationsAsync(foreignObservations, CancellationToken.None));

    // A landscape in real coordinates is shared, a made-up plan is a world of its own.
    var planLandmark = await test.Spatial.UpsertLandmarkAsync(LandmarkAt(plan.Id, "plan corner"), CancellationToken.None);
    observations.Observations.Add(new PtzGeoObservation { LandmarkId = planLandmark.Id, Pan = 20, Tilt = 5, Zoom = 3 });
    await test.Spatial.SetObservationsAsync(observations, CancellationToken.None);
    Assert.Equal(2, (await test.Spatial.GetObservationsAsync(TestCameras.One, CancellationToken.None)).Observations.Count);

    // The set replaces the camera's whole set, it does not merge.
    var single = new PtzGeoObservations { CameraId = TestCameras.One };
    single.Observations.Add(new PtzGeoObservation { LandmarkId = landmark.Id, Pan = 10, Tilt = -5 });
    await test.Spatial.SetObservationsAsync(single, CancellationToken.None);
    Assert.Single((await test.Spatial.GetObservationsAsync(TestCameras.One, CancellationToken.None)).Observations);
  }

  [Fact]
  public async Task CameraSpatialModelCarriesElevationAndFiltersLandmarks()
  {
    var test = Create();
    var map = await test.Spatial.UpsertSpaceAsync(MapSpace(), CancellationToken.None);
    var floor = PlanSpace(FloorPlanName, map.Id);
    floor.ElevationM = 5;
    var plan = await test.Spatial.UpsertSpaceAsync(floor, CancellationToken.None);
    var world = await test.Spatial.UpsertSpaceAsync(PlanSpace(OwnWorldPlanName, map.Id, real: false), CancellationToken.None);

    await test.Spatial.UpsertPlacementAsync(Placement(TestCameras.One, plan.Id, reference: true), CancellationToken.None);
    var landmark = await test.Spatial.UpsertLandmarkAsync(LandmarkAt(plan.Id, LandmarkName), CancellationToken.None);
    await test.Spatial.UpsertLandmarkAsync(LandmarkAt(world.Id, ElsewhereLandmarkName), CancellationToken.None);

    var observations = new PtzGeoObservations { CameraId = TestCameras.One };
    observations.Observations.Add(new PtzGeoObservation { LandmarkId = landmark.Id, Pan = 10, Tilt = -5 });
    await test.Spatial.SetObservationsAsync(observations, CancellationToken.None);

    var model = await test.Spatial.GetCameraSpatialModelAsync(TestCameras.One, CancellationToken.None);
    Assert.True(model.Found);
    Assert.Equal(5.0, model.Space.ElevationM);
    var observation = Assert.Single(model.Observations);
    Assert.Equal(7.0, observation.HeightAboveGroundM);
    Assert.Equal(10f, observation.Pan);
  }

  [Fact]
  public async Task PlanImageKeepsItsEtagAndCorners()
  {
    var test = Create();
    var map = await test.Spatial.UpsertSpaceAsync(MapSpace(), CancellationToken.None);
    var plan = await test.Spatial.UpsertSpaceAsync(PlanSpace(FloorPlanName, map.Id), CancellationToken.None);
    var image = new byte[] { 0x89, 0x50, 0x4E, 0x47, 1, 2, 3, 4 };

    var header = new SpacePlanUploadHeader
    {
      SpaceId = plan.Id,
      WidthPx = 100,
      HeightPx = 50,
      Mime = PngMime,
      Corners = new PlanCorners
      {
        TopLeft = new Coordinate { Lat = 1, Lon = 0 },
        TopRight = new Coordinate { Lat = 1, Lon = 1 },
        BottomLeft = new Coordinate { Lat = 0, Lon = 0 },
      },
    };
    var saved = await test.Spatial.SavePlanAsync(header, image, CancellationToken.None);
    var expected = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(image));
    Assert.Equal(expected, saved.Plan.Etag);

    var notModified = await test.Spatial.GetPlanImageAsync(
      Guid.Parse(plan.Id), [saved.Plan.Etag], CancellationToken.None);
    Assert.Empty(notModified!.Value.Image);

    var full = await test.Spatial.GetPlanImageAsync(Guid.Parse(plan.Id), [], CancellationToken.None);
    Assert.Equal(image, full!.Value.Image);

    await test.Spatial.SetPlanCornersAsync(Guid.Parse(plan.Id), new PlanCorners
    {
      TopLeft = new Coordinate { Lat = 2, Lon = 0 },
      TopRight = new Coordinate { Lat = 2, Lon = 2 },
      BottomLeft = new Coordinate { Lat = 0, Lon = 0 },
    }, CancellationToken.None);
    Assert.Equal(2.0, (await test.Spatial.GetSpaceAsync(Guid.Parse(plan.Id), CancellationToken.None))!.Plan.Corners.TopLeft.Lat);

    Assert.True(await test.Spatial.RemovePlanAsync(Guid.Parse(plan.Id), CancellationToken.None));

    // A map has no picture to draw.
    await Assert.ThrowsAsync<SpatialConfigException>(() => test.Spatial.SavePlanAsync(
      new SpacePlanUploadHeader { SpaceId = map.Id, WidthPx = 1, HeightPx = 1, Mime = PngMime, Corners = header.Corners },
      image, CancellationToken.None));
  }

  [Fact]
  public async Task TheCanvasFollowsTheNearestSpaceAncestorWhenThePlanMoves()
  {
    var test = Create();
    var first = await test.Spatial.UpsertSpaceAsync(MapSpace(FirstMapName), CancellationToken.None);
    var second = await test.Spatial.UpsertSpaceAsync(MapSpace(SecondMapName), CancellationToken.None);
    var plan = await test.Spatial.UpsertSpaceAsync(
      PlanSpace(FloorPlanName, first.Id, real: true, (0.1, 0.1), (0.2, 0.1), (0.1, 0.2)),
      CancellationToken.None);
    await test.Spatial.UpsertPlacementAsync(Placement(TestCameras.One, plan.Id, reference: true), CancellationToken.None);

    var planId = Guid.Parse(plan.Id);
    // The point belongs to the replica the placement created on the plan.
    var replicaId = (await test.Db.DevicePlacements.SingleAsync(p => p.device_id == TestCameras.One)).object_id;
    Assert.Equal(first.Id, (await test.Db.GeoObjects.SingleAsync(g => g.id == planId)).canvas_id.ToString());
    Assert.Equal(plan.Id, (await test.Db.GeoObjects.SingleAsync(g => g.id == replicaId)).canvas_id.ToString());

    var moved = (await test.Spatial.GetSpaceAsync(planId, CancellationToken.None))!;
    moved.ParentId = second.Id;
    await test.Spatial.UpsertSpaceAsync(moved, CancellationToken.None);

    // The plan's own footprint is now on the other map; its children still draw on the plan.
    Assert.Equal(second.Id, (await test.Db.GeoObjects.SingleAsync(g => g.id == planId)).canvas_id.ToString());
    Assert.Equal(plan.Id, (await test.Db.GeoObjects.SingleAsync(g => g.id == replicaId)).canvas_id.ToString());
  }

  [Fact]
  public async Task SpaceChangesAnnounceAllCamerasAndPlacementChangesNameTheCamera()
  {
    var test = Create();
    var map = await test.Spatial.UpsertSpaceAsync(MapSpace(), CancellationToken.None);
    Assert.Equal(map.Id, Assert.Single(test.Notifier.Events.First().Objects));
    Assert.Empty(test.Notifier.Events.First().Cameras);

    await test.Spatial.UpsertPlacementAsync(Placement(TestCameras.One, map.Id, reference: true), CancellationToken.None);
    var placement = test.Notifier.Events.Last();
    Assert.Contains(TestCameras.One, placement.Cameras);
    var replica = await test.Db.DevicePlacements.SingleAsync(p => p.device_id == TestCameras.One);
    Assert.Contains(replica.object_id.ToString(), placement.Objects);
  }
}
