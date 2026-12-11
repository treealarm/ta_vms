using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using VmsMap.Adapter;
using VmsMap.Clients;
using VmsMap.Db;
using VmsMap.Domain;

namespace VmsMap.Tests;

// The camera half of the adapter on the in-memory provider: the canonical node, the server node,
// the device_node reverse index, deletion of a camera VmsCfg no longer knows, and the armed
// property merge.
public class DeviceNodeServiceTests
{
  // The fixtures these tests share. The catalog's camera name and server id are what the adapter
  // writes into the tree; the token is the part address under the camera.
  private const string CameraName = "front door";
  private const string ServerId = "srv1";
  private const string PartToken = "input1";
  private const string BuildingName = "building";
  private const string PanelSource = "fire_panel";
  private const string PanelSourceId = "11111111-1111-1111-1111-111111111111";
  private const string PanelName = "fire panel";
  private const string ZoneName = "zone 101";
  private const string ZoneToken = "1";

  private sealed record Services(VmsMapDbContext Db, MapDb Map, CameraNodeService Nodes);

  private sealed class FrontDoorCatalog : ICameraCatalog
  {
    public Task<CameraInfo?> GetAsync(string cameraId, CancellationToken ct) =>
      Task.FromResult<CameraInfo?>(new CameraInfo(cameraId, CameraName, ServerId));

    public Task<List<CameraInfo>> ListAsync(string? serverId, CancellationToken ct) =>
      Task.FromResult(new List<CameraInfo>());
  }

  private static Services Create()
  {
    var options = new DbContextOptionsBuilder<VmsMapDbContext>()
      .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
      .Options;

    var db = new VmsMapDbContext(options);
    var map = new MapDb(db);
    var states = new StatesUpdateService(new StateService(db), map, db);
    var levels = new LevelService(db);
    var tracks = new TracksUpdateService(map, new TrackService(db, levels), new GeoService(db, levels));
    var updates = new MapUpdateService(db, map, tracks, states);

    return new Services(db, map,
      TestWiring.DeviceNodes(db, map, updates, new FrontDoorCatalog()));
  }

  private static async Task<BaseMarkerDTO> Node(
    MapDb map, string name, string? parentId = null, string? ownerId = null)
  {
    var node = new BaseMarkerDTO { name = name, parent_id = parentId, owner_id = ownerId };
    await map.UpdateHierarchyAsync([node]);
    return node;
  }

  private static Guid ServerGuid(string serverId) =>
    Guid.Parse(ObjectIdGenerator.GenerateObjectId(serverId, "server"));

  [Fact]
  public async Task ANonCameraDeviceStandsAtTheRootWithItsZones()
  {
    var s = Create();
    var panelId = DeviceObjectId.For(DeviceObjectId.FirePanelSource, PanelSourceId, DeviceObjectId.DevicePart, string.Empty);
    var zoneId = DeviceObjectId.For(DeviceObjectId.FirePanelSource, PanelSourceId, DeviceObjectId.ZonePart, ZoneToken);

    await s.Nodes.EnsureDeviceAsync(
      PanelSource, PanelSourceId, PanelName,
      [(DeviceObjectId.ZonePart, ZoneToken, ZoneName)], default);

    var panel = await s.Db.Markers.SingleAsync(m => m.id == Guid.Parse(panelId));
    Assert.Equal(PanelName, panel.name);
    Assert.Null(panel.parent_id);

    var zone = await s.Db.Markers.SingleAsync(m => m.id == Guid.Parse(zoneId));
    Assert.Equal(ZoneName, zone.name);
    Assert.Equal(Guid.Parse(panelId), zone.parent_id);

    var rows = await s.Db.DeviceNodes.OrderBy(n => n.part_kind).ToListAsync();
    Assert.Equal(2, rows.Count);
    Assert.Contains(rows, n => n.object_id == Guid.Parse(panelId)
                               && n.source_kind == PanelSource
                               && n.part_kind == DeviceObjectId.DevicePart);
    Assert.Contains(rows, n => n.object_id == Guid.Parse(zoneId)
                               && n.source_kind == PanelSource
                               && n.part_kind == DeviceObjectId.ZonePart
                               && n.part_token == ZoneToken);

    var kinds = await NodeKindLookup.ResolveAsync(s.Db, [panelId, zoneId], default);
    Assert.Equal(NodeKind.Device, kinds[panelId]);
    Assert.Equal(NodeKind.Part, kinds[zoneId]);
  }

  [Fact]
  public async Task EnsuringANonCameraDeviceTwiceChangesNothing()
  {
    var s = Create();
    var parts = new (string Kind, string Token, string? Name)[]
      { (DeviceObjectId.ZonePart, ZoneToken, ZoneName) };

    await s.Nodes.EnsureDeviceAsync(PanelSource, PanelSourceId, PanelName, parts, default);
    await s.Nodes.EnsureDeviceAsync(PanelSource, PanelSourceId, PanelName, parts, default);

    Assert.Equal(2, await s.Db.DeviceNodes.CountAsync());
    Assert.Equal(2, await s.Db.Markers.CountAsync(m => m.name == PanelName || m.name == ZoneName));
  }

  [Fact]
  public async Task ACameraEventPathDoesNotCreateANonCameraDevice()
  {
    var s = Create();

    var id = await s.Nodes.EnsureAsync(
      PanelSource, PanelSourceId, DeviceObjectId.ZonePart, ZoneToken, default);

    Assert.Null(id);
    Assert.Empty(await s.Db.DeviceNodes.ToListAsync());
  }

  [Fact]
  public async Task ACanonicalPanelCannotBeMovedUnderASpace()
  {
    var s = Create();
    var space = await Node(s.Map, BuildingName);
    var panelId = DeviceObjectId.For(DeviceObjectId.FirePanelSource, PanelSourceId, DeviceObjectId.DevicePart, string.Empty);
    await s.Nodes.EnsureDeviceAsync(
      PanelSource, PanelSourceId, PanelName,
      [(DeviceObjectId.ZonePart, ZoneToken, ZoneName)], default);

    await Assert.ThrowsAsync<ArgumentException>(() =>
      s.Map.UpdateHierarchyAsync([
        new BaseMarkerDTO { id = panelId, parent_id = space.id, name = PanelName }
      ]));
  }

  [Fact]
  public async Task AnUnplacedCameraHangsUnderItsServerNode()
  {
    var s = Create();

    await s.Nodes.EnsureCameraAsync(new CameraInfo(TestCameras.One, CameraName, ServerId), default);

    var canonical = Guid.Parse(CameraObjectId.For(TestCameras.One));
    var marker = await s.Db.Markers.SingleAsync(m => m.id == canonical);
    Assert.Equal(CameraName, marker.name);
    Assert.Equal(ServerGuid(ServerId), marker.parent_id);

    var server = await s.Db.Markers.SingleAsync(m => m.id == ServerGuid(ServerId));
    Assert.Equal(ServerId, server.name);
    Assert.Null(server.parent_id);

    var index = await s.Db.DeviceNodes.SingleAsync();
    Assert.Equal(canonical, index.object_id);
    Assert.Equal(TestCameras.One, index.source_id);
  }

  [Fact]
  public async Task APlacedCameraStaysUnderItsServerAndOnlyItsNameMoves()
  {
    var s = Create();
    var space = await Node(s.Map, BuildingName);
    var canonicalId = Guid.Parse(CameraObjectId.For(TestCameras.One));
    // A stale parent, as a database written under the old model would have it.
    await s.Map.UpdateHierarchyAsync([
      new BaseMarkerDTO { id = canonicalId.ToString(), name = "old name", parent_id = space.id }
    ]);

    await s.Nodes.EnsureCameraAsync(new CameraInfo(TestCameras.One, CameraName, ServerId), default);

    var marker = await s.Db.Markers.SingleAsync(m => m.id == canonicalId);
    Assert.Equal(CameraName, marker.name);
    Assert.Equal(ServerGuid(ServerId), marker.parent_id);
    Assert.Equal(canonicalId, (await s.Db.DeviceNodes.SingleAsync()).object_id);
  }

  [Fact]
  public async Task AReplicaInAContainerKeepsItsParentWhileTheCanonicalNodeStaysUnderTheServer()
  {
    var s = Create();
    var space = await Node(s.Map, BuildingName);
    var container = await Node(s.Map, "car park", space.id);
    var canonicalId = Guid.Parse(CameraObjectId.For(TestCameras.One));

    // A picture names its original, and the original exists: every writer (a placement, the
    // adapter) creates the canonical node first.
    await s.Map.UpdateHierarchyAsync([
      new BaseMarkerDTO { id = canonicalId.ToString(), name = "camera" }
    ]);

    // The camera is drawn in a container on the building's canvas; that is a replica of it.
    var replicaId = Guid.NewGuid();
    await s.Map.UpdateHierarchyAsync([
      new BaseMarkerDTO {
        id = replicaId.ToString(), name = CameraName, parent_id = container.id, owner_id = canonicalId.ToString() }
    ]);
    s.Db.CameraPlacements.Add(new DBCameraPlacement
    {
      object_id = replicaId,
      camera_id = TestCameras.One,
      is_reference = true,
      height_m = 3,
      hfov_deg = 60,
      range_m = 30,
    });
    await s.Db.SaveChangesAsync();

    // The periodic reconcile runs for every camera: the canonical node goes under the server, and
    // the replica keeps the parent the administrator gave it.
    await s.Nodes.EnsureCameraAsync(new CameraInfo(TestCameras.One, CameraName, ServerId), default);

    Assert.Equal(ServerGuid(ServerId), (await s.Db.Markers.SingleAsync(m => m.id == canonicalId)).parent_id);
    Assert.Equal(Guid.Parse(container.id!), (await s.Db.Markers.SingleAsync(m => m.id == replicaId)).parent_id);
  }

  [Fact]
  public async Task AReferencePlacementRemovedElsewhereReturnsTheCameraToItsServer()
  {
    var s = Create();
    var canonicalId = Guid.Parse(CameraObjectId.For(TestCameras.One));
    await Node(s.Map, CameraName);

    await s.Nodes.EnsureCameraAsync(new CameraInfo(TestCameras.One, CameraName, ServerId), default);

    var marker = await s.Db.Markers.SingleAsync(m => m.id == canonicalId);
    Assert.Equal(ServerGuid(ServerId), marker.parent_id);
  }

  [Fact]
  public async Task RemovingACameraDeletesItsPicturesPlacementsAndObservations()
  {
    var s = Create();
    var canonicalId = Guid.Parse(CameraObjectId.For(TestCameras.One));
    await s.Nodes.EnsureCameraAsync(new CameraInfo(TestCameras.One, CameraName, ServerId), default);

    await Node(s.Map, CameraName, ownerId: CameraObjectId.For(TestCameras.One));
    var replicaMarker = await s.Db.Markers.SingleAsync(m => m.owner_id == canonicalId);
    var replica = replicaMarker.id;

    s.Db.CameraPlacements.Add(new DBCameraPlacement
    {
      object_id = canonicalId,
      camera_id = TestCameras.One,
      is_reference = true,
      height_m = 3,
      hfov_deg = 60,
      range_m = 30,
    });
    s.Db.CameraPlacements.Add(new DBCameraPlacement
    {
      object_id = replica,
      camera_id = TestCameras.One,
      is_reference = false,
      height_m = 3,
      hfov_deg = 60,
      range_m = 30,
    });
    s.Db.PtzGeoObservations.Add(new DBPtzGeoObservation
    {
      camera_id = TestCameras.One,
      landmark_id = Guid.NewGuid(),
      pan = 1,
      tilt = 2,
    });
    s.Db.GroundObservations.Add(new DBGroundObservation
    {
      camera_id = TestCameras.One,
      landmark_id = Guid.NewGuid(),
      x = 0.5f,
      y = 0.5f,
    });
    await s.Db.SaveChangesAsync();

    await s.Nodes.RemoveCameraAsync(TestCameras.One, default);

    Assert.False(await s.Db.Markers.AnyAsync(m => m.id == canonicalId || m.id == replica));
    Assert.Empty(await s.Db.CameraPlacements.ToListAsync());
    Assert.Empty(await s.Db.PtzGeoObservations.ToListAsync());
    Assert.Empty(await s.Db.GroundObservations.ToListAsync());
    Assert.Empty(await s.Db.DeviceNodes.ToListAsync());
  }

  [Fact]
  public async Task AResyncRemovesCamerasVmsCfgNoLongerLists()
  {
    var s = Create();
    await s.Nodes.EnsureCameraAsync(new CameraInfo(TestCameras.One, "one", ServerId), default);
    await s.Nodes.EnsureCameraAsync(new CameraInfo(TestCameras.Two, "two", ServerId), default);

    await s.Nodes.RemoveUnknownAsync(
      new HashSet<string>(StringComparer.Ordinal) { TestCameras.Two }, default);

    Assert.False(await s.Db.Markers.AnyAsync(
      m => m.id == Guid.Parse(CameraObjectId.For(TestCameras.One))));
    Assert.True(await s.Db.Markers.AnyAsync(
      m => m.id == Guid.Parse(CameraObjectId.For(TestCameras.Two))));
    Assert.Equal(TestCameras.Two, (await s.Db.DeviceNodes.SingleAsync()).source_id);
  }

  [Fact]
  public async Task APartGetsItsOwnNodeUnderTheCameraAndKeepsItOnASecondEnsure()
  {
    var s = Create();
    await s.Nodes.EnsureCameraAsync(new CameraInfo(TestCameras.One, CameraName, ServerId), default);

    var first = await s.Nodes.EnsureAsync(
      DeviceObjectId.CameraSource, TestCameras.One, DeviceObjectId.DigitalInputPart, PartToken, default);
    var second = await s.Nodes.EnsureAsync(
      DeviceObjectId.CameraSource, TestCameras.One, DeviceObjectId.DigitalInputPart, PartToken, default);

    Assert.NotNull(first);
    Assert.Equal(first, second);
    Assert.Equal(
      DeviceObjectId.For(DeviceObjectId.CameraSource, TestCameras.One, DeviceObjectId.DigitalInputPart, PartToken),
      first);

    var node = await s.Db.Markers.SingleAsync(m => m.id == Guid.Parse(first!));
    Assert.Equal($"{CameraName} / {PartToken}", node.name);
    Assert.Equal(Guid.Parse(CameraObjectId.For(TestCameras.One)), node.parent_id);

    // Idempotent: the second ensure did not add a second registry row.
    const int registryRows = 2; // the camera row and the part row
    Assert.Equal(registryRows, await s.Db.DeviceNodes.CountAsync());
    Assert.False(await s.Db.GeoObjects.AnyAsync(g => g.id == Guid.Parse(first!)));
  }

  [Fact]
  public async Task APartThatArrivesBeforeItsCameraCreatesTheCameraNodeToo()
  {
    var s = Create();

    var id = await s.Nodes.EnsureAsync(
      DeviceObjectId.CameraSource, TestCameras.Two, DeviceObjectId.RelayPart, "relay1", default);

    Assert.NotNull(id);
    Assert.Equal(
      Guid.Parse(CameraObjectId.For(TestCameras.Two)),
      (await s.Db.Markers.SingleAsync(m => m.id == Guid.Parse(id!))).parent_id);
    Assert.Equal(DeviceObjectId.RelayPart,
      (await s.Db.DeviceNodes.SingleAsync(n => n.object_id == Guid.Parse(id!))).part_kind);
  }
}
