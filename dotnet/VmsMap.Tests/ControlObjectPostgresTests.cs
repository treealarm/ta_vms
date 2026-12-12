using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Vms.Map;
using VmsMap.Clients;
using VmsMap.Db;
using VmsMap.Domain;
using VmsMap.Domain.Control;

namespace VmsMap.Tests;

// The space filter of the operator's control list on PostgreSQL. A camera is brought into a space
// by its reference placement; another kind by any geographic replica of it. The in-memory tests
// cover the same rule through LINQ, this one proves the SQL the service actually runs. Enabled by
// VMS_MAP_TEST_DSN, as the other Postgres tests are.
[Collection("postgis")]
public class ControlObjectPostgresTests
{
  private const string PanelId = "55555555-5555-4555-8555-555555555555";
  private const string PanelKind = "fire_panel";
  private const string PanelName = "fire panel";
  private const string Integration = "bacnet";
  private const string ServerId = "srv";
  private const string MainMapName = "main map";
  private const string FirstFloorName = "first floor";
  private const string SecondFloorName = "second floor";
  private const string AdminRole = "admin";
  private const string DeviceKind = "device";

  private sealed record Services(
    MapPostgres.Connection Connection,
    SpatialDb Spatial,
    ControlObjectQuery Query) : IAsyncDisposable
  {
    public VmsMapDbContext Db => Connection.Db;

    public ValueTask DisposeAsync() => Connection.DisposeAsync();
  }

  private static async Task<Services?> OpenAsync()
  {
    var connection = await MapPostgres.OpenAsync(fresh: true);
    if (connection is null)
      return null;

    var db = connection.Db;
    var devices = new TestDeviceCatalog();
    devices.Summaries[PanelId] = new DeviceSummaryInfo(
      PanelId, PanelKind, Integration, PanelName, true, null, 1, string.Empty);
    devices.Summaries[TestCameras.One] = new DeviceSummaryInfo(
      TestCameras.One, DeviceObjectId.CameraSource, "onvif", "camera", true, null, 1, ServerId);

    return new Services(
      connection, MapPostgres.Spatial(db, devices), TestWiring.ControlObjects(db));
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

  private static DevicePlacement PanelPlacement(string spaceId) => new()
  {
    DeviceId = PanelId,
    SpaceId = spaceId,
    Lat = 0.5,
    Lon = 0.5,
  };

  private static DevicePlacement CameraPlacement(string spaceId, bool reference) => new()
  {
    DeviceId = TestCameras.One,
    SpaceId = spaceId,
    IsReference = reference,
    Lat = 0.5,
    Lon = 0.5,
    HeightM = 3,
    HeadingDeg = 90,
    HfovDeg = 60,
    RangeM = 30,
  };

  private static CallerContext Admin() => new(AdminRole, [AdminRole], Unrestricted: false);

  private static Task<ControlObjectPage> List(Services s, string spaceId) =>
    s.Query.ListAsync(spaceId, [], null, 50, null, null, Admin(), default);

  private static async Task<(Space Site, Space First, Space Second)> TwoFloorsAsync(
    Services s)
  {
    var site = await s.Spatial.UpsertSpaceAsync(MapSpace(MainMapName), default);
    var first = await s.Spatial.UpsertSpaceAsync(
      PlanSpace(FirstFloorName, site.Id), default);
    var second = await s.Spatial.UpsertSpaceAsync(
      PlanSpace(SecondFloorName, site.Id), default);
    return (site, first, second);
  }

  [Fact]
  public async Task APanelIsListedInEverySpaceItIsPicturedIn()
  {
    await using var s = await OpenAsync();
    if (s is null)
      return;

    var (_, first, second) = await TwoFloorsAsync(s);

    // The first placement becomes the reference; the second is another picture of the panel.
    await s.Spatial.UpsertPlacementAsync(PanelPlacement(first.Id), default);
    await s.Spatial.UpsertPlacementAsync(PanelPlacement(second.Id), default);

    foreach (var space in new[] { first, second })
    {
      var row = Assert.Single(
        (await List(s, space.Id)).Rows, r => r.SourceId == PanelId);
      Assert.Equal(DeviceKind, row.Kind);
      Assert.Equal(PanelKind, row.SourceKind);
      // The row names the space it was listed through, not the reference on the other floor.
      Assert.Equal(space.Id, row.SpaceId);
      Assert.Equal(space.Name, row.SpaceName);
    }

    // Reading the second picture directly answers its own space too.
    var picture = await s.Db.DevicePlacements
      .SingleAsync(p => p.device_id == PanelId && !p.is_reference);
    var found = await s.Query.FindAsync(
      Utils.ConvertGuidToObjectId(picture.object_id), Admin(), default);
    Assert.Equal(second.Id, found!.SpaceId);
  }

  [Fact]
  public async Task ACameraIsListedOnlyWhereItsReferenceStands()
  {
    await using var s = await OpenAsync();
    if (s is null)
      return;

    var (_, first, second) = await TwoFloorsAsync(s);
    await s.Spatial.UpsertPlacementAsync(CameraPlacement(first.Id, reference: true), default);
    await s.Spatial.UpsertPlacementAsync(CameraPlacement(second.Id, reference: false), default);

    Assert.Contains(
      (await List(s, first.Id)).Rows,
      r => r.SourceKind == DeviceObjectId.CameraSource && r.SourceId == TestCameras.One);
    Assert.DoesNotContain(
      (await List(s, second.Id)).Rows,
      r => r.SourceKind == DeviceObjectId.CameraSource && r.SourceId == TestCameras.One);
  }
}
