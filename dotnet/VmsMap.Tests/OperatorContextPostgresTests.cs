using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Grpc.Core;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using VmsMap.Adapter;
using VmsMap.Db;
using VmsMap.Domain;
using VmsMap.Domain.Context;
using VmsMap.Grpc;
using MapProto = Vms.Map;
using Vms.Map;

namespace VmsMap.Tests;

// What only PostgreSQL can prove about the operator's context: the scope CTE reaches a camera
// through its reference replica, the visible set is applied before the page is cut, a replica
// never duplicates a row, and the alarm page composes the same scope into one query. Enabled by
// VMS_MAP_TEST_DSN, like the other Postgres tests.
[Collection("postgis")]
public class OperatorContextPostgresTests
{
  private const string AliceName = "alice";
  private const string BobName = "bob";
  private const string AdminRole = "admin";
  private const string SpaceName = "space";
  private const string PictureSpaceName = "picture space";
  private const string OtherSpaceName = "other space";
  private const string FloorName = "floor";
  private const string AlphaName = "alpha";
  private const string BetaName = "beta";
  private const string InputName = "input";
  private const string InputToken = "1";
  private const string SensorKey = "sensor:1";
  private const string OtherSensorKey = "sensor:2";
  private const string PictureSensorKey = "sensor:picture";
  private const int PageSize = 1;

  private static readonly string? Dsn =
    Environment.GetEnvironmentVariable("VMS_MAP_TEST_DSN");

  private sealed record Services(
    NpgsqlDataSource DataSource,
    VmsMapDbContext Db,
    MapDb Map,
    SpatialDb Spatial,
    IRightsService Rights,
    ContextScopeQuery Scope,
    ContextStateQuery StateQuery,
    AlarmStore Alarms,
    VmsMap.Domain.Control.ControlObjectQuery Control,
    MapServiceImpl Grpc) : IAsyncDisposable
  {
    public async ValueTask DisposeAsync()
    {
      await Db.DisposeAsync();
      await DataSource.DisposeAsync();
    }
  }

  private static async Task<Services?> OpenAsync(bool fresh)
  {
    if (string.IsNullOrWhiteSpace(Dsn))
      return null;

    var connection = await MapPostgres.OpenAsync(fresh: fresh);
    if (connection is null)
      return null;

    var db = connection.Db;
    var map = new MapDb(db);
    var stateService = new StateService(db);
    var states = new StatesUpdateService(stateService, map, db);
    var levels = new LevelService(db);
    var trackService = new TrackService(db, levels);
    var geo = new GeoService(db, levels);
    var tracks = new TracksUpdateService(map, trackService, geo);
    var updates = new MapUpdateService(db, map, tracks, states);
    var rights = new RightsService(db);
    var spatial = MapPostgres.Spatial(db);
    var scope = new ContextScopeQuery(db);
    var stateQuery = new ContextStateQuery(db, rights, scope);
    var nodeArming = TestWiring.NodeArming(db, map);
    var alarms = TestWiring.Alarms(db, map, states);

    // The tests' world is open unless a test says otherwise; the alarm list and the state table
    // then see every node except the one a row names somebody else on.
    await rights.SetModeAsync(VmsMap.Domain.RightsMode.Open, default);

    var grpc = new MapServiceImpl(
      db, map, updates, geo, levels, trackService, states, stateService,
      null!, null!, null!, tracks,
      null!, null!, null!, rights, null!,
      null!, null!, spatial, null!,
      null!, TestWiring.Arming(db), nodeArming, null!,
      null!, alarms, null!,
      scope, stateQuery, null!, null!);

    return new Services(connection.DataSource, db, map, spatial, rights, scope, stateQuery,
      alarms, TestWiring.ControlObjects(db, map, rights), grpc);
  }

  [Fact]
  public async Task TheScopeReachesACameraThroughItsReferenceReplica()
  {
    var s = await OpenAsync(fresh: true);
    if (s is null)
      return;

    var space = await s.Spatial.UpsertSpaceAsync(MapSpace(SpaceName), default);
    await s.Spatial.UpsertPlacementAsync(
      Placement(TestCameras.One, space.Id, reference: true), default);
    var input = await AddPartAsync(s, TestCameras.One);
    var cameraNode = Guid.Parse(CameraObjectId.For(TestCameras.One));

    var page = await s.Grpc.GetContextStates(new MapProto.GetContextStatesRequest
    {
      Caller = AdminProto(),
      ObjectId = space.Id,
      IncludeDescendants = true,
      IncludeDevices = true,
    }, new TestContext());

    var ids = page.Items.Select(row => Guid.Parse(row.Id)).ToList();
    Assert.Contains(Guid.Parse(space.Id), ids);
    Assert.Contains(cameraNode, ids);
    Assert.Contains(input, ids);
    Assert.Equal(ids.Count, ids.Distinct().Count());

    // The picture that carries the reference placement is not a row of its own.
    var replica = await s.Db.Markers.AsNoTracking()
      .Where(m => m.owner_id == cameraNode)
      .Select(m => m.id)
      .SingleAsync();
    Assert.DoesNotContain(replica, ids);
  }

  [Fact]
  public async Task RightsAreAppliedBeforeTheLimitOnTheServer()
  {
    var s = await OpenAsync(fresh: true);
    if (s is null)
      return;

    var space = await s.Spatial.UpsertSpaceAsync(MapSpace(SpaceName), default);
    var alpha = await NodeAsync(s.Map, AlphaName, space.Id);
    await NodeAsync(s.Map, BetaName, space.Id);

    await s.Rights.SetModeAsync(VmsMap.Domain.RightsMode.Enforced, default);
    s.Db.Rights.Add(new DBRight
    {
      object_id = Guid.Parse(alpha),
      subject = AliceName,
      action = RightActions.View,
    });
    await s.Db.SaveChangesAsync();

    var page = await s.StateQuery.ListAsync(
      space.Id, includeDescendants: true, includeDevices: false, PageSize,
      afterName: null, afterId: null, new CallerContext(AliceName, [], false), default);

    Assert.Equal(alpha, Assert.Single(page.Rows).Id);
    Assert.False(page.HasMore);
  }

  [Fact]
  public async Task TheAlarmPageComposesTheScopeAndTheVisibilityInOneQuery()
  {
    var s = await OpenAsync(fresh: true);
    if (s is null)
      return;

    var space = await s.Spatial.UpsertSpaceAsync(MapSpace(SpaceName), default);
    var pictureSpace = await s.Spatial.UpsertSpaceAsync(MapSpace(PictureSpaceName), default);
    var otherSpace = await s.Spatial.UpsertSpaceAsync(MapSpace(OtherSpaceName), default);

    await s.Spatial.UpsertPlacementAsync(
      Placement(TestCameras.One, space.Id, reference: true), default);
    // A picture whose camera really stands elsewhere: it adds no device to that space.
    await s.Spatial.UpsertPlacementAsync(
      Placement(TestCameras.Two, pictureSpace.Id, reference: false), default);
    await s.Spatial.UpsertPlacementAsync(
      Placement(TestCameras.Two, otherSpace.Id, reference: true), default);

    var inside = Guid.Parse(CameraObjectId.For(TestCameras.One));
    var pictured = Guid.Parse(CameraObjectId.For(TestCameras.Two));
    await s.Alarms.RaiseAsync(new RaiseAlarmSpec(inside, AlarmSource.Sensor, SensorKey), default);
    await s.Alarms.RaiseAsync(new RaiseAlarmSpec(pictured, AlarmSource.Sensor, OtherSensorKey), default);

    var scoped = await s.Grpc.GetAlarms(new MapProto.GetAlarmsRequest
    {
      Caller = AdminProto(),
      ObjectId = space.Id,
      IncludeDescendants = true,
      IncludeDevices = true,
    }, new TestContext());

    Assert.Equal(inside.ToString(), Assert.Single(scoped.Open.Alarms).ObjectId);

    // The whole queue is unchanged without an object id.
    var whole = await s.Grpc.GetAlarms(
      new MapProto.GetAlarmsRequest { Caller = AdminProto() }, new TestContext());
    Assert.Equal(2, whole.Open.Alarms.Count);
  }

  [Fact]
  public async Task APictureSpaceHasNoAlarmOfTheCameraStandingElsewhere()
  {
    var s = await OpenAsync(fresh: true);
    if (s is null)
      return;

    var pictureSpace = await s.Spatial.UpsertSpaceAsync(MapSpace(PictureSpaceName), default);
    var otherSpace = await s.Spatial.UpsertSpaceAsync(MapSpace(OtherSpaceName), default);
    await s.Spatial.UpsertPlacementAsync(
      Placement(TestCameras.Two, pictureSpace.Id, reference: false), default);
    await s.Spatial.UpsertPlacementAsync(
      Placement(TestCameras.Two, otherSpace.Id, reference: true), default);

    var pictured = Guid.Parse(CameraObjectId.For(TestCameras.Two));
    await s.Alarms.RaiseAsync(new RaiseAlarmSpec(pictured, AlarmSource.Sensor, PictureSensorKey), default);

    var scoped = await s.Grpc.GetAlarms(new MapProto.GetAlarmsRequest
    {
      Caller = AdminProto(),
      ObjectId = pictureSpace.Id,
      IncludeDescendants = true,
      IncludeDevices = true,
    }, new TestContext());

    Assert.Empty(scoped.Open.Alarms);
  }

  [Fact]
  public async Task TheAlarmPageCutsTheVisibleRowsNotTheRawOnes()
  {
    var s = await OpenAsync(fresh: true);
    if (s is null)
      return;

    var space = await s.Spatial.UpsertSpaceAsync(MapSpace(SpaceName), default);
    await s.Spatial.UpsertPlacementAsync(
      Placement(TestCameras.One, space.Id, reference: true), default);
    await s.Spatial.UpsertPlacementAsync(
      Placement(TestCameras.Two, space.Id, reference: true), default);

    var visible = Guid.Parse(CameraObjectId.For(TestCameras.One));
    var hidden = Guid.Parse(CameraObjectId.For(TestCameras.Two));
    s.Db.Rights.Add(new DBRight
    {
      object_id = hidden,
      subject = BobName,
      action = RightActions.View,
    });
    await s.Db.SaveChangesAsync();

    await s.Alarms.RaiseAsync(new RaiseAlarmSpec(visible, AlarmSource.Sensor, SensorKey), default);
    await s.Alarms.RaiseAsync(new RaiseAlarmSpec(hidden, AlarmSource.Sensor, OtherSensorKey), default);

    var page = await s.Grpc.GetAlarms(new MapProto.GetAlarmsRequest
    {
      Caller = new MapProto.Caller { Username = AliceName },
      ObjectId = space.Id,
      IncludeDescendants = true,
      IncludeDevices = true,
      PageSize = PageSize,
    }, new TestContext());

    Assert.Equal(visible.ToString(), Assert.Single(page.Open.Alarms).ObjectId);
    Assert.False(page.Open.HasMore);
  }

  [Fact]
  public async Task TheControlListReachesACameraPlacedOnANestedPlan()
  {
    var s = await OpenAsync(fresh: true);
    if (s is null)
      return;

    var site = await s.Spatial.UpsertSpaceAsync(MapSpace(SpaceName), default);
    var floor = await s.Spatial.UpsertSpaceAsync(PlanSpace(FloorName, site.Id), default);
    var elsewhere = await s.Spatial.UpsertSpaceAsync(MapSpace(OtherSpaceName), default);

    // One camera stands on the nested floor through its reference placement; the other's
    // reference is elsewhere, and its picture on the site is not where it stands.
    await s.Spatial.UpsertPlacementAsync(
      Placement(TestCameras.One, floor.Id, reference: true), default);
    await s.Spatial.UpsertPlacementAsync(
      Placement(TestCameras.Two, elsewhere.Id, reference: true), default);
    await s.Spatial.UpsertPlacementAsync(
      Placement(TestCameras.Two, site.Id, reference: false), default);

    var page = await s.Control.ListAsync(
      site.Id, kinds: [], cameraId: null, pageSize: 0,
      afterName: null, afterId: null, new CallerContext(AliceName, [], false), default);

    var cameraIds = page.Rows.Select(row => row.SourceId).ToList();
    Assert.Contains(TestCameras.One, cameraIds);
    Assert.DoesNotContain(TestCameras.Two, cameraIds);
    Assert.Equal(cameraIds.Count, cameraIds.Distinct().Count());
  }

  // ── Fixtures ────────────────────────────────────────────────────────────────────────────────

  private static MapProto.Caller AdminProto() => new() { Roles = { AdminRole } };

  private static async Task<string> NodeAsync(MapDb map, string name, string parentId)
  {
    var node = new BaseMarkerDTO { name = name, parent_id = parentId };
    await map.UpdateHierarchyAsync([node]);
    return node.id!;
  }

  private static async Task<Guid> AddPartAsync(Services s, string cameraId)
  {
    var cameraNode = Guid.Parse(CameraObjectId.For(cameraId));
    var input = Guid.Parse(DeviceObjectId.For(
      DeviceObjectId.CameraSource, cameraId, DeviceObjectId.DigitalInputPart, InputToken));

    await s.Map.UpdateHierarchyAsync([
      new BaseMarkerDTO { id = input.ToString(), parent_id = cameraNode.ToString(), name = InputName },
    ]);

    s.Db.DeviceNodes.Add(new DBDeviceNode
    {
      object_id = input,
      source_kind = DeviceObjectId.CameraSource,
      source_id = cameraId,
      part_kind = DeviceObjectId.DigitalInputPart,
      part_token = InputToken,
    });
    await s.Db.SaveChangesAsync();

    return input;
  }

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

  private static CameraPlacement Placement(string cameraId, string spaceId, bool reference) => new()
  {
    CameraId = cameraId,
    SpaceId = spaceId,
    IsReference = reference,
    Lat = 0.5,
    Lon = 0.5,
    HeightM = 3,
    HeadingDeg = 90,
    HfovDeg = 60,
    RangeM = 30,
  };
}
