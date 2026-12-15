using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Grpc.Core;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using VmsMap.Adapter;
using VmsMap.Clients;
using VmsMap.Db;
using VmsMap.Domain;
using VmsMap.Domain.Arming;
using VmsMap.Domain.Context;
using VmsMap.Grpc;
using VmsMap.PubSub;
using Vms.Map;
using MapProto = Vms.Map;

namespace VmsMap.Tests;

// The operator's object context: the area a node describes, the keyset state table cut after the
// caller's rights, the capability answer that shapes the tabs, and the alarm page scoped to the
// same area. All on the in-memory provider; the relational SQL has its own Postgres tests.
public class OperatorContextTests
{
  private const string AliceName = "alice";
  private const string BobName = "bob";
  private const string AdminRole = "admin";
  private const string ServerName = "server";
  private const string SpaceName = "space";
  private const string FloorName = "floor";
  private const string RoomName = "room";
  private const string CameraName = "camera";
  private const string OtherCameraName = "other camera";
  private const string InputName = "input";
  private const string RelayName = "relay";
  private const string CanvasName = "canvas";
  private const string InputToken = "1";
  private const string SensorKey = "sensor:1";
  private const string OtherSensorKey = "sensor:other";
  private const string SpaceKindName = "space";
  private const string CameraKindName = "camera";
  private const string PartKindName = "part";
  private const string PanelSource = "fire_panel";
  private const string PanelSourceId = "11111111-1111-1111-1111-111111111111";
  private const string PanelName = "panel";
  private const string ZoneName = "zone";
  private const string ZoneToken = "1";
  private const int PageSize = 1;
  private const int WholePage = 0;

  private sealed class TestCatalog : ICameraCatalog
  {
    public Task<CameraInfo?> GetAsync(string cameraId, CancellationToken ct) =>
      Task.FromResult<CameraInfo?>(new CameraInfo(cameraId, "Camera " + cameraId, "srv"));

    public Task<List<CameraInfo>> ListAsync(string? serverId, CancellationToken ct) =>
      Task.FromResult(new List<CameraInfo>());
  }

  private sealed class TestNotifier : IMapConfigNotifier
  {
    public Task PublishAsync(
      IReadOnlyCollection<string> objectIds, IReadOnlyCollection<string> cameraIds,
      CancellationToken ct) => Task.CompletedTask;
  }

  private sealed record Camera(string CameraId, Guid Node, Guid Input, Guid Relay);

  private sealed record Services(
    VmsMapDbContext Db,
    MapDb Map,
    SpatialDb Spatial,
    GeoService Geo,
    IRightsService Rights,
    ContextScopeQuery Scope,
    ContextStateQuery ContextStates,
    NodeCapabilitiesQuery Capabilities,
    AlarmStore Alarms,
    MapServiceImpl Grpc);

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
    var rights = new RightsService(db);

    // The tests' world is open: a node with no rights rows is visible, and only a row naming
    // somebody else hides it. That is what makes "a hidden row must not spend the page" provable.
    db.RightsModes.Add(new DBRightsMode { mode = "open" });
    db.SaveChanges();

    var spatial = new SpatialDb(
      db, map, updates, geo, new TestCatalog(), TestWiring.DevicesForCameras(), new TestNotifier(),
      TestWiring.CameraArming(db, map));
    var scope = new ContextScopeQuery(db);
    var contextStates = new ContextStateQuery(db, rights, scope);
    var nodeArming = TestWiring.NodeArming(db, map);
    var capabilities = new NodeCapabilitiesQuery(db, rights, nodeArming);
    var alarms = TestWiring.Alarms(db, map, states);

    var grpc = new MapServiceImpl(
      db, map, updates, geo, levels, trackService, states, stateService,
      null!, null!, null!, tracks,
      null!, null!, null!, rights, null!,
      null!, null!, spatial, null!,
      null!, TestWiring.Arming(db), nodeArming, null!,
      null!, alarms, null!,
      scope, contextStates, capabilities, null!);

    return new Services(db, map, spatial, geo, rights, scope, contextStates, capabilities,
      alarms, grpc);
  }

  // ── The area ────────────────────────────────────────────────────────────────────────────────

  [Fact]
  public async Task TheRootAloneIsInScopeWhenNothingIsAskedFor()
  {
    var s = Create();
    var root = await Node(s.Map, SpaceName);

    var scope = await s.Scope.ResolveAsync(
      Guid.Parse(root.id!), includeDescendants: false, includeDevices: false, default);

    Assert.Equal([Guid.Parse(root.id!)], scope);
  }

  [Fact]
  public async Task ADeviceNodeBringsItsWholeFamily()
  {
    var s = Create();
    var server = await Node(s.Map, ServerName);
    var camera = await CameraAsync(s, TestCameras.One, server.id);

    var scope = await s.Scope.ResolveAsync(
      camera.Node, includeDescendants: false, includeDevices: false, default);

    Assert.Equal(
      new[] { camera.Node, camera.Input, camera.Relay }.OrderBy(id => id).ToList(),
      scope.OrderBy(id => id).ToList());
  }

  [Fact]
  public async Task AReplicaBringsTheFamilyOfItsOwner()
  {
    var s = Create();
    var server = await Node(s.Map, ServerName);
    var camera = await CameraAsync(s, TestCameras.One, server.id);
    var space = await SpaceAsync(s, SpaceName);
    await PlaceAsync(s, TestCameras.One, space);

    var replica = await s.Db.Markers.AsNoTracking()
      .Where(m => m.owner_id == camera.Node)
      .Select(m => m.id)
      .SingleAsync();

    var scope = await s.Scope.ResolveAsync(
      replica, includeDescendants: false, includeDevices: false, default);

    Assert.Contains(camera.Node, scope);
    Assert.Contains(camera.Input, scope);
    Assert.Contains(camera.Relay, scope);
  }

  [Fact]
  public async Task DescendantsFollowTheParentEdgeOnly()
  {
    var s = Create();
    var server = await Node(s.Map, ServerName);
    var camera = await CameraAsync(s, TestCameras.One, server.id);
    var space = await SpaceAsync(s, SpaceName);
    var room = await Node(s.Map, RoomName, space);
    await PlaceAsync(s, TestCameras.One, space);

    // Without devices the canonical camera stays out: it hangs under its server, not the space.
    var containerOnly = await s.Scope.ResolveAsync(
      Guid.Parse(space), includeDescendants: true, includeDevices: false, default);
    Assert.Contains(Guid.Parse(space), containerOnly);
    Assert.Contains(Guid.Parse(room.id!), containerOnly);
    Assert.DoesNotContain(camera.Node, containerOnly);

    // The reference placement in the room's space brings the camera and its parts.
    var withDevices = await s.Scope.ResolveAsync(
      Guid.Parse(space), includeDescendants: true, includeDevices: true, default);
    Assert.Contains(camera.Node, withDevices);
    Assert.Contains(camera.Input, withDevices);
    Assert.Contains(camera.Relay, withDevices);
  }

  [Fact]
  public async Task AGeoReplicaBringsTheFamilyOfANonCameraDevice()
  {
    var s = Create();
    var space = await SpaceAsync(s, SpaceName);

    var panel = DeviceObjectId.For(DeviceObjectId.FirePanelSource, PanelSourceId, DeviceObjectId.DevicePart, string.Empty);
    var zone = DeviceObjectId.For(DeviceObjectId.FirePanelSource, PanelSourceId, DeviceObjectId.ZonePart, ZoneToken);
    await s.Map.UpdateHierarchyAsync([
      new BaseMarkerDTO { id = panel, name = PanelName },
      new BaseMarkerDTO { id = zone, parent_id = panel, name = ZoneName },
    ]);
    s.Db.DeviceNodes.AddRange(
      new DBDeviceNode
      {
        object_id = Guid.Parse(panel),
        source_kind = PanelSource,
        source_id = PanelSourceId,
        part_kind = DeviceObjectId.DevicePart,
      },
      new DBDeviceNode
      {
        object_id = Guid.Parse(zone),
        source_kind = PanelSource,
        source_id = PanelSourceId,
        part_kind = DeviceObjectId.ZonePart,
        part_token = ZoneToken,
      });

    var replica = Guid.NewGuid();
    await s.Map.UpdateHierarchyAsync([
      new BaseMarkerDTO
      {
        id = replica.ToString(),
        parent_id = space,
        owner_id = panel,
        name = "panel point",
      },
    ]);
    s.Db.GeoObjects.Add(new DBGeoObject
    {
      id = replica,
      figure = new NetTopologySuite.Geometries.Point(0, 0) { SRID = 4326 },
    });
    await s.Db.SaveChangesAsync();

    var scope = await s.Scope.ResolveAsync(
      Guid.Parse(space), includeDescendants: true, includeDevices: true, default);

    Assert.Contains(Guid.Parse(panel), scope);
    Assert.Contains(Guid.Parse(zone), scope);
  }

  [Fact]
  public async Task ADiagramPictureBringsNoNonCameraFamily()
  {
    var s = Create();
    var canvas = await SpaceAsync(s, CanvasName);

    var panel = DeviceObjectId.For(DeviceObjectId.FirePanelSource, PanelSourceId, DeviceObjectId.DevicePart, string.Empty);
    var zone = DeviceObjectId.For(DeviceObjectId.FirePanelSource, PanelSourceId, DeviceObjectId.ZonePart, ZoneToken);
    await s.Map.UpdateHierarchyAsync([
      new BaseMarkerDTO { id = panel, name = PanelName },
      new BaseMarkerDTO { id = zone, parent_id = panel, name = ZoneName },
    ]);
    s.Db.DeviceNodes.AddRange(
      new DBDeviceNode
      {
        object_id = Guid.Parse(panel),
        source_kind = PanelSource,
        source_id = PanelSourceId,
        part_kind = DeviceObjectId.DevicePart,
      },
      new DBDeviceNode
      {
        object_id = Guid.Parse(zone),
        source_kind = PanelSource,
        source_id = PanelSourceId,
        part_kind = DeviceObjectId.ZonePart,
        part_token = ZoneToken,
      });

    // A picture on a diagram draws the panel but names no place: no geo_objects row.
    await s.Map.UpdateHierarchyAsync([
      new BaseMarkerDTO
      {
        id = Guid.NewGuid().ToString(),
        parent_id = canvas,
        owner_id = panel,
        name = PanelName,
      },
    ]);
    await s.Db.SaveChangesAsync();

    var scope = await s.Scope.ResolveAsync(
      Guid.Parse(canvas), includeDescendants: true, includeDevices: true, default);

    Assert.DoesNotContain(Guid.Parse(panel), scope);
    Assert.DoesNotContain(Guid.Parse(zone), scope);
  }

  [Fact]
  public async Task ANonReferencePlacementAddsNoDevice()
  {
    var s = Create();
    var server = await Node(s.Map, ServerName);
    var camera = await CameraAsync(s, TestCameras.One, server.id);
    var standing = await SpaceAsync(s, SpaceName);
    var picture = await SpaceAsync(s, CanvasName);

    await PlaceAsync(s, TestCameras.One, standing, reference: true);
    await PlaceAsync(s, TestCameras.One, picture, reference: false);

    var scope = await s.Scope.ResolveAsync(
      Guid.Parse(picture), includeDescendants: true, includeDevices: true, default);

    Assert.DoesNotContain(camera.Node, scope);
    Assert.DoesNotContain(camera.Input, scope);
  }

  // ── The state table ─────────────────────────────────────────────────────────────────────────

  [Fact]
  public async Task TheContextPageAnswersCanonicalRowsAndTheDeviceFamily()
  {
    var s = Create();
    var server = await Node(s.Map, ServerName);
    var camera = await CameraAsync(s, TestCameras.One, server.id);
    var space = await SpaceAsync(s, SpaceName);
    await PlaceAsync(s, TestCameras.One, space);

    var page = await s.ContextStates.ListAsync(
      space, includeDescendants: true, includeDevices: true, WholePage,
      afterName: null, afterId: null, new CallerContext(AdminRole, [AdminRole], false), default);

    var ids = page.Rows.Select(r => Guid.Parse(r.Id)).ToList();
    Assert.Contains(Guid.Parse(space), ids);
    Assert.Contains(camera.Node, ids);
    Assert.Contains(camera.Input, ids);
    Assert.Contains(camera.Relay, ids);

    // The picture that stands on the plan is a row of its owner, not a row of its own.
    Assert.Equal(ids.Count, ids.Distinct().Count());

    var spaceKind = page.Rows.Single(r => r.Id == space).NodeKind;
    Assert.Equal(SpaceKindName, spaceKind);
    Assert.Equal(CameraKindName, page.Rows.Single(r => r.Id == camera.Node.ToString()).NodeKind);
    Assert.Equal(PartKindName, page.Rows.Single(r => r.Id == camera.Relay.ToString()).NodeKind);
  }

  [Fact]
  public async Task ARowWithoutStatesIsStillListed()
  {
    var s = Create();
    var space = await SpaceAsync(s, SpaceName);

    var page = await s.ContextStates.ListAsync(
      space, includeDescendants: false, includeDevices: false, WholePage,
      afterName: null, afterId: null, new CallerContext(AdminRole, [AdminRole], false), default);

    var row = Assert.Single(page.Rows);
    Assert.Empty(row.States);
    Assert.Null(row.Timestamp);
    Assert.False(row.Alarm);
  }

  [Fact]
  public async Task TheCursorWalksEveryRowByNormalizedName()
  {
    var s = Create();
    var space = await SpaceAsync(s, SpaceName);
    await Node(s.Map, "Beta", space);
    await Node(s.Map, "alpha", space);
    await Node(s.Map, "Gamma", space);

    var seen = new List<string>();
    string? afterName = null;
    string? afterId = null;
    var pages = 0;

    while (true)
    {
      var page = await s.ContextStates.ListAsync(
        space, includeDescendants: true, includeDevices: false, PageSize,
        afterName, afterId, new CallerContext(AdminRole, [AdminRole], false), default);

      seen.AddRange(page.Rows.Select(r => r.Name));
      pages++;
      if (!page.HasMore)
        break;

      // The cursor is normalized: the caller echoes the server's own value.
      Assert.Equal(page.NextName, page.NextName!.ToLowerInvariant());
      afterName = page.NextName;
      afterId = page.NextId;
    }

    // Case-insensitive order: alpha, Beta, Gamma, space.
    Assert.Equal(["alpha", "Beta", "Gamma", SpaceName], seen);
    Assert.Equal(seen.Count, pages);
  }

  [Fact]
  public async Task RightsAreAppliedBeforeThePageIsCut()
  {
    var s = Create();
    var space = await SpaceAsync(s, SpaceName);
    var alpha = await Node(s.Map, "alpha", space);
    await Node(s.Map, "beta", space);

    // Enforced: only alpha is granted, so the raw scope has three rows and the accessible part
    // has one. A page of one must be full and closed, not short with more behind it.
    await s.Rights.SetModeAsync(VmsMap.Domain.RightsMode.Enforced, default);
    s.Db.Rights.Add(new DBRight
    {
      object_id = Guid.Parse(alpha.id!),
      subject = AliceName,
      action = RightActions.View,
    });
    await s.Db.SaveChangesAsync();

    var page = await s.ContextStates.ListAsync(
      space, includeDescendants: true, includeDevices: false, PageSize,
      afterName: null, afterId: null, new CallerContext(AliceName, [], false), default);

    Assert.Equal("alpha", Assert.Single(page.Rows).Name);
    Assert.False(page.HasMore);
  }

  // ── Capabilities ────────────────────────────────────────────────────────────────────────────

  [Fact]
  public async Task ASpaceAndAFigureCanBeLocated()
  {
    var s = Create();
    var space = await SpaceAsync(s, SpaceName);
    var figure = await Node(s.Map, CanvasName, space);
    await s.Geo.CreateGeo([Point(figure.id!, 0.5, 0.5)]);

    var admin = new CallerContext(AdminRole, [AdminRole], false);
    Assert.True((await s.Capabilities.GetAsync(space, admin, default))!.CanLocate);
    Assert.True((await s.Capabilities.GetAsync(figure.id!, admin, default))!.CanLocate);
  }

  [Fact]
  public async Task ACameraIsLocatedOnlyThroughItsReferencePlacement()
  {
    var s = Create();
    var server = await Node(s.Map, ServerName);
    var camera = await CameraAsync(s, TestCameras.One, server.id);
    var space = await SpaceAsync(s, SpaceName);
    var admin = new CallerContext(AdminRole, [AdminRole], false);

    Assert.False((await s.Capabilities.GetAsync(
      camera.Node.ToString(), admin, default))!.CanLocate);

    await PlaceAsync(s, TestCameras.One, space);

    Assert.True((await s.Capabilities.GetAsync(
      camera.Node.ToString(), admin, default))!.CanLocate);
  }

  [Fact]
  public async Task RightsAndArmingComeFromTheirOwnSources()
  {
    var s = Create();
    var server = await Node(s.Map, ServerName);
    var camera = await CameraAsync(s, TestCameras.One, server.id);
    var space = await SpaceAsync(s, SpaceName);
    await PlaceAsync(s, TestCameras.One, space);

    // The right is granted on the space; the camera inherits it through its reference replica.
    s.Db.Rights.Add(new DBRight
    {
      object_id = Guid.Parse(space),
      subject = AliceName,
      action = RightActions.ViewLive,
    });
    await s.Db.SaveChangesAsync();

    var alice = new CallerContext(AliceName, [], false);
    var container = (await s.Capabilities.GetAsync(space, alice, default))!;
    Assert.True(container.CanViewLive);
    Assert.False(container.CanControl);
    Assert.True(container.Armable); // a space takes part in the arming scheme

    // The camera's own row says only `view_live`: in open mode the row closes it to everything
    // not named there, so control stays denied while watching is granted.
    s.Db.Rights.Add(new DBRight
    {
      object_id = camera.Node,
      subject = AliceName,
      action = RightActions.ViewLive,
    });
    await s.Db.SaveChangesAsync();

    var cameraCaps = (await s.Capabilities.GetAsync(camera.Node.ToString(), alice, default))!;
    Assert.True(cameraCaps.CanViewLive);
    Assert.False(cameraCaps.CanControl);

    var relay = (await s.Capabilities.GetAsync(camera.Relay.ToString(), alice, default))!;
    Assert.False(relay.Armable); // a relay is driven, never armed
  }

  // ── The alarm page ──────────────────────────────────────────────────────────────────────────

  [Fact]
  public async Task TheContextQueueKeepsOnlyTheArea()
  {
    var s = Create();
    var server = await Node(s.Map, ServerName);
    var inside = await CameraAsync(s, TestCameras.One, server.id);
    var outside = await CameraAsync(s, TestCameras.Two, null);
    var space = await SpaceAsync(s, SpaceName);
    await PlaceAsync(s, TestCameras.One, space);

    await s.Alarms.RaiseAsync(new RaiseAlarmSpec(inside.Node, AlarmSource.Sensor, SensorKey), default);
    await s.Alarms.RaiseAsync(new RaiseAlarmSpec(outside.Node, AlarmSource.Sensor, OtherSensorKey), default);

    var admin = Admin();
    var scoped = await s.Grpc.GetAlarms(new MapProto.GetAlarmsRequest
    {
      Caller = admin,
      ObjectId = space,
      IncludeDescendants = true,
      IncludeDevices = true,
    }, new TestContext());

    Assert.Equal(inside.Node.ToString(), Assert.Single(scoped.Open.Alarms).ObjectId);

    // No object id is the whole queue, unchanged.
    var whole = await s.Grpc.GetAlarms(new MapProto.GetAlarmsRequest { Caller = admin },
      new TestContext());
    Assert.Equal(2, whole.Open.Alarms.Count);
  }

  [Fact]
  public async Task VisibilityIsAppliedBeforeTheAlarmPageIsCut()
  {
    var s = Create();
    var server = await Node(s.Map, ServerName);
    var visible = await CameraAsync(s, TestCameras.One, server.id);
    var hidden = await CameraAsync(s, TestCameras.Two, server.id);
    var space = await SpaceAsync(s, SpaceName);
    await PlaceAsync(s, TestCameras.One, space);
    await PlaceAsync(s, TestCameras.Two, space);

    // The hidden camera has a row naming somebody else, which closes it to alice in open mode.
    s.Db.Rights.Add(new DBRight
    {
      object_id = hidden.Node,
      subject = BobName,
      action = RightActions.View,
    });
    await s.Db.SaveChangesAsync();

    await s.Alarms.RaiseAsync(new RaiseAlarmSpec(visible.Node, AlarmSource.Sensor, SensorKey), default);
    await s.Alarms.RaiseAsync(new RaiseAlarmSpec(hidden.Node, AlarmSource.Sensor, OtherSensorKey), default);

    var page = await s.Grpc.GetAlarms(new MapProto.GetAlarmsRequest
    {
      Caller = new MapProto.Caller { Username = AliceName },
      ObjectId = space,
      IncludeDescendants = true,
      IncludeDevices = true,
      PageSize = PageSize,
    }, new TestContext());

    Assert.Equal(visible.Node.ToString(), Assert.Single(page.Open.Alarms).ObjectId);
    Assert.False(page.Open.HasMore);
  }

  // ── Fixtures ────────────────────────────────────────────────────────────────────────────────

  private static MapProto.Caller Admin() => new() { Roles = { AdminRole } };

  private sealed class TestContext : ServerCallContext
  {
    private readonly Metadata _headers = new();
    private readonly Metadata _trailers = new();
    private Status _status;
    private WriteOptions? _writeOptions;

    protected override string MethodCore => string.Empty;
    protected override string HostCore => string.Empty;
    protected override string PeerCore => string.Empty;
    protected override DateTime DeadlineCore => DateTime.MaxValue;
    protected override Metadata RequestHeadersCore => _headers;
    protected override CancellationToken CancellationTokenCore => CancellationToken.None;
    protected override Metadata ResponseTrailersCore => _trailers;
    protected override Status StatusCore { get => _status; set => _status = value; }
    protected override WriteOptions? WriteOptionsCore
    {
      get => _writeOptions;
      set => _writeOptions = value;
    }
    protected override AuthContext AuthContextCore => new(
      null, new Dictionary<string, List<AuthProperty>>());
    protected override Task WriteResponseHeadersAsyncCore(Metadata responseHeaders) =>
      Task.CompletedTask;
    protected override ContextPropagationToken CreatePropagationTokenCore(
      ContextPropagationOptions? options) => throw new NotSupportedException();
  }

  private static async Task<BaseMarkerDTO> Node(
    MapDb map, string name, string? parentId = null, string? ownerId = null)
  {
    var node = new BaseMarkerDTO { name = name, parent_id = parentId, owner_id = ownerId };
    await map.UpdateHierarchyAsync([node]);
    return node;
  }

  private static async Task<Camera> CameraAsync(
    Services s, string cameraId, string? parentId)
  {
    var node = Guid.Parse(CameraObjectId.For(cameraId));
    await s.Map.UpdateHierarchyAsync([
      new BaseMarkerDTO { id = node.ToString(), name = CameraName, parent_id = parentId },
    ]);

    var input = Guid.Parse(DeviceObjectId.For(
      DeviceObjectId.CameraSource, cameraId, DeviceObjectId.DigitalInputPart, InputToken));
    var relay = Guid.Parse(DeviceObjectId.For(
      DeviceObjectId.CameraSource, cameraId, DeviceObjectId.RelayPart, InputToken));
    await s.Map.UpdateHierarchyAsync([
      new BaseMarkerDTO { id = input.ToString(), parent_id = node.ToString(), name = InputName },
      new BaseMarkerDTO { id = relay.ToString(), parent_id = node.ToString(), name = RelayName },
    ]);

    s.Db.DeviceNodes.Add(TestCameras.DeviceNode(cameraId, node));
    s.Db.DeviceNodes.Add(new DBDeviceNode
    {
      object_id = input,
      source_kind = DeviceObjectId.CameraSource,
      source_id = cameraId,
      part_kind = DeviceObjectId.DigitalInputPart,
      part_token = InputToken,
    });
    s.Db.DeviceNodes.Add(new DBDeviceNode
    {
      object_id = relay,
      source_kind = DeviceObjectId.CameraSource,
      source_id = cameraId,
      part_kind = DeviceObjectId.RelayPart,
      part_token = InputToken,
    });
    await s.Db.SaveChangesAsync();

    return new Camera(cameraId, node, input, relay);
  }

  private static async Task<string> SpaceAsync(Services s, string name) =>
    (await s.Spatial.UpsertSpaceAsync(MapSpace(name), default)).Id;

  private static Task PlaceAsync(
    Services s, string cameraId, string spaceId, bool reference = true) =>
    s.Spatial.UpsertPlacementAsync(Placement(cameraId, spaceId, reference), default);

  private static Space MapSpace(string name) => new()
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

  private static DevicePlacement Placement(string cameraId, string spaceId, bool reference) => new()
  {
    DeviceId = cameraId,
    SpaceId = spaceId,
    IsReference = reference,
    Lat = 0.5,
    Lon = 0.5,
    HeightM = 3,
    HeadingDeg = 90,
    HfovDeg = 60,
    RangeM = 30,
  };

  private static FigureGeoDTO Point(string id, double lat, double lon) => new()
  {
    id = id,
    geometry = new GeometryCircleDTO(new Geo2DCoordDTO { Lat = lat, Lon = lon }),
  };
}
