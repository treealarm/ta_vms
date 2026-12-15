using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Vms.Map;
using VmsDb;
using VmsMap.Clients;
using VmsMap.Db;
using VmsMap.Domain;
using VmsMap.PubSub;

namespace VmsMap.Tests;

// The shared placement table on PostgreSQL: a manifest-driven device gets a replica, a placement
// row and no camera geometry, its alarm row reaches the new picture at once, and the partial unique
// index still admits one reference per device. Enabled by VMS_MAP_TEST_DSN, as the other Postgres
// tests are.
[Collection("postgis")]
public class DevicePlacementPostgresTests
{
  private const string PanelId = "33333333-3333-3333-3333-333333333333";
  private const string PanelKind = "fire_panel";
  private const string PanelName = "fire panel";
  private const string Integration = "bacnet";
  private const string ServerId = "srv";
  private const string MainMapName = "main map";
  private const string FloorName = "floor";

  private static readonly string? Dsn = Environment.GetEnvironmentVariable("VMS_MAP_TEST_DSN");

  private sealed class KnownCameraCatalog : ICameraCatalog
  {
    public Task<CameraInfo?> GetAsync(string cameraId, CancellationToken ct) =>
      Task.FromResult<CameraInfo?>(new CameraInfo(cameraId, "camera " + cameraId, ServerId));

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
    NpgsqlDataSource DataSource, VmsMapDbContext Db, SpatialDb Spatial, RecordingNotifier Notifier)
    : IAsyncDisposable
  {
    public async ValueTask DisposeAsync()
    {
      await Db.DisposeAsync();
      await DataSource.DisposeAsync();
    }
  }

  private static TestDeviceCatalog Devices()
  {
    var devices = new TestDeviceCatalog();
    devices.Summaries[PanelId] = new DeviceSummaryInfo(
      PanelId, PanelKind, Integration, PanelName, true, null, 1, string.Empty);
    devices.Summaries[TestCameras.One] = new DeviceSummaryInfo(
      TestCameras.One, DeviceObjectId.CameraSource, "onvif", "camera", true, null, 1, ServerId);
    return devices;
  }

  private static async Task<Services?> OpenAsync()
  {
    if (string.IsNullOrWhiteSpace(Dsn))
      return null;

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
      dataSource, db,
      new SpatialDb(
        db, map, updates, geo, new KnownCameraCatalog(), Devices(), notifier,
        TestWiring.CameraArming(db, map)),
      notifier);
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

  private static DevicePlacement PanelPlacement(string spaceId, bool reference = false) => new()
  {
    DeviceId = PanelId,
    SpaceId = spaceId,
    IsReference = reference,
    Lat = 0.5,
    Lon = 0.5,
  };

  private static DevicePlacement CameraPlacement(
    string spaceId, bool withGeometry, bool reference = true)
  {
    var placement = new DevicePlacement
    {
      DeviceId = TestCameras.One,
      SpaceId = spaceId,
      IsReference = reference,
      Lat = 0.5,
      Lon = 0.5,
    };
    if (withGeometry)
    {
      placement.HeightM = 3;
      placement.HeadingDeg = 90;
      placement.HfovDeg = 60;
      placement.RangeM = 30;
    }
    return placement;
  }

  private static Guid CanonicalId() =>
    Guid.Parse(DeviceObjectId.For(PanelKind, PanelId, DeviceObjectId.DevicePart, string.Empty));

  [Fact]
  public async Task APanelIsPlacedAsAReplicaWithAPlacementAndNoCameraGeometry()
  {
    await using var s = await OpenAsync();
    if (s is null)
      return;

    var map = await s.Spatial.UpsertSpaceAsync(MapSpace(MainMapName), CancellationToken.None);
    var plan = await s.Spatial.UpsertSpaceAsync(PlanSpace(FloorName, map.Id), CancellationToken.None);

    await s.Spatial.UpsertPlacementAsync(PanelPlacement(map.Id), CancellationToken.None);

    var canonical = CanonicalId();
    var row = await s.Db.DevicePlacements.SingleAsync(p => p.device_id == PanelId);
    Assert.True(row.is_reference); // the first placement of a device becomes its reference

    var replica = await s.Db.Markers.SingleAsync(m => m.id == row.object_id);
    Assert.Equal(canonical, replica.owner_id);
    Assert.Equal(Guid.Parse(map.Id), replica.parent_id!.Value);
    Assert.True(await s.Db.GeoObjects.AnyAsync(g => g.id == row.object_id));

    // The canonical node stands at the root: a manifest-driven device has no container.
    var canonicalMarker = await s.Db.Markers.SingleAsync(m => m.id == canonical);
    Assert.Null(canonicalMarker.parent_id);
    Assert.False(await s.Db.CameraGeometries.AnyAsync(g => g.object_id == row.object_id));

    var placements = await s.Spatial.ListPlacementsAsync(CancellationToken.None);
    var listed = Assert.Single(placements);
    Assert.Equal(PanelKind, listed.Kind);
    Assert.Equal(row.object_id.ToString(), listed.NodeId);
    Assert.Equal(canonical.ToString(), listed.DeviceNodeId);
    Assert.False(listed.HasHeightM);

    // A second space is a picture of the same panel, not a second reference.
    await s.Spatial.UpsertPlacementAsync(PanelPlacement(plan.Id), CancellationToken.None);
    var rows = await s.Db.DevicePlacements.Where(p => p.device_id == PanelId).ToListAsync();
    Assert.Equal(2, rows.Count);
    Assert.Single(rows, p => p.is_reference);
    Assert.Equal(2, (await s.Spatial.ListPlacementsAsync(CancellationToken.None)).Count);
  }

  [Fact]
  public async Task ACameraPlacementStillCarriesItsGeometry()
  {
    await using var s = await OpenAsync();
    if (s is null)
      return;

    var map = await s.Spatial.UpsertSpaceAsync(MapSpace(MainMapName), CancellationToken.None);
    await s.Spatial.UpsertPlacementAsync(CameraPlacement(map.Id, withGeometry: true), CancellationToken.None);

    var row = await s.Db.DevicePlacements.SingleAsync(p => p.device_id == TestCameras.One);
    var geometry = await s.Db.CameraGeometries.SingleAsync(g => g.object_id == row.object_id);
    Assert.Equal(3, geometry.height_m);
    Assert.Equal(90, geometry.heading_deg);
    Assert.Equal(60, geometry.hfov_deg);
    Assert.Equal(30, geometry.range_m);

    var listed = Assert.Single(await s.Spatial.ListPlacementsAsync(CancellationToken.None));
    Assert.True(listed.HasHeightM);
    Assert.Equal(90, listed.HeadingDeg);
  }

  [Fact]
  public async Task ACameraPlacementNeedsItsGeometry()
  {
    await using var s = await OpenAsync();
    if (s is null)
      return;

    var map = await s.Spatial.UpsertSpaceAsync(MapSpace(MainMapName), CancellationToken.None);

    await Assert.ThrowsAsync<SpatialConfigException>(
      () => s.Spatial.UpsertPlacementAsync(
        CameraPlacement(map.Id, withGeometry: false), CancellationToken.None));
  }

  [Fact]
  public async Task ANonCameraDeviceHasNoCameraGeometry()
  {
    await using var s = await OpenAsync();
    if (s is null)
      return;

    var map = await s.Spatial.UpsertSpaceAsync(MapSpace(MainMapName), CancellationToken.None);
    var placement = PanelPlacement(map.Id);
    placement.HeightM = 3;

    await Assert.ThrowsAsync<SpatialConfigException>(
      () => s.Spatial.UpsertPlacementAsync(placement, CancellationToken.None));
  }

  [Fact]
  public async Task APanelPlacementCarriesTheDevicesAlarmAtOnce()
  {
    await using var s = await OpenAsync();
    if (s is null)
      return;

    var map = await s.Spatial.UpsertSpaceAsync(MapSpace(MainMapName), CancellationToken.None);
    var plan = await s.Spatial.UpsertSpaceAsync(PlanSpace(FloorName, map.Id), CancellationToken.None);
    await s.Spatial.UpsertPlacementAsync(PanelPlacement(map.Id), CancellationToken.None);

    // The panel raised an alarm before the second picture was placed.
    s.Db.AlarmStates.Add(new DBAlarmState { id = CanonicalId(), alarm = false, children_alarms = 1 });
    await s.Db.SaveChangesAsync();

    await s.Spatial.UpsertPlacementAsync(PanelPlacement(plan.Id), CancellationToken.None);

    var picture = await s.Db.DevicePlacements
      .SingleAsync(p => p.device_id == PanelId && !p.is_reference);
    var mirrored = await s.Db.AlarmStates.AsNoTracking()
      .SingleAsync(a => a.id == picture.object_id);
    Assert.False(mirrored.alarm);
    Assert.Equal(1, mirrored.children_alarms);
  }

  [Fact]
  public async Task RemovingAPanelPlacementTakesItsReplicaAndLeavesTheDevice()
  {
    await using var s = await OpenAsync();
    if (s is null)
      return;

    var map = await s.Spatial.UpsertSpaceAsync(MapSpace(MainMapName), CancellationToken.None);
    await s.Spatial.UpsertPlacementAsync(PanelPlacement(map.Id), CancellationToken.None);

    var row = await s.Db.DevicePlacements.SingleAsync(p => p.device_id == PanelId);
    Assert.True(await s.Spatial.RemovePlacementAsync(PanelId, Guid.Parse(map.Id), CancellationToken.None));

    Assert.False(await s.Db.Markers.AnyAsync(m => m.id == row.object_id));
    Assert.False(await s.Db.DevicePlacements.AnyAsync(p => p.device_id == PanelId));
    Assert.True(await s.Db.Markers.AnyAsync(m => m.id == CanonicalId()));
  }
}
