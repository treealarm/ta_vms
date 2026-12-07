using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Vms.Map;

namespace VmsMap.Tests;

// The device reports where it stands while an administrator promotes another picture to be the
// reference. The move must read the reference under the camera's placement lock, the same key the
// placement write takes, so the two cannot act on two different rows. The test forces the
// interleaving and then proves that the placement write is queued on that exact advisory key.
[Collection("postgis")]
public class PlacementRacePostgresTests
{
  private const string MapName = "main map";
  private const string PlanName = "floor";
  private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

  private static Space MapSpace() => new()
  {
    Name = MapName,
    Kind = SpaceKind.Map,
    RealCoordinates = true,
    View = new GeoBounds
    {
      SouthWest = new Coordinate { Lat = 0, Lon = 0 },
      NorthEast = new Coordinate { Lat = 1, Lon = 1 },
    },
  };

  private static Space PlanSpace(string parentId) => new()
  {
    Name = PlanName,
    ParentId = parentId,
    Kind = SpaceKind.Plan,
    RealCoordinates = true,
    View = new GeoBounds
    {
      SouthWest = new Coordinate { Lat = 0, Lon = 0 },
      NorthEast = new Coordinate { Lat = 1, Lon = 1 },
    },
  };

  private static CameraPlacement Placement(
    string cameraId, string spaceId, bool reference, double lat, double lon) => new()
  {
    CameraId = cameraId,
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
  public async Task ADeviceReportedMoveWaitsForThePlacementsOwnLock()
  {
    await using var race = await MapRace.OpenAsync(fresh: true);
    if (race is null)
      return;

    var first = MapPostgres.Spatial(race.First);
    var second = MapPostgres.Spatial(race.Second);

    var map = await first.UpsertSpaceAsync(MapSpace(), CancellationToken.None);
    var plan = await first.UpsertSpaceAsync(PlanSpace(map.Id), CancellationToken.None);
    await first.UpsertPlacementAsync(
      Placement(TestCameras.One, map.Id, reference: true, 0.5, 0.5), CancellationToken.None);

    race.StopAfter("reference-read", sql =>
      sql.Contains("FROM camera_placement", StringComparison.OrdinalIgnoreCase));

    var move = Task.Run(() => first.MoveReferencePointAsync(
      TestCameras.One, 0.61, 0.71, null, CancellationToken.None));
    await race.ReachedAsync("reference-read");

    // The administrator promotes another picture while the device move has read the old reference.
    var promotion = Task.Run(() => second.UpsertPlacementAsync(
      Placement(TestCameras.One, plan.Id, reference: true, 0.2, 0.3), CancellationToken.None));

    Assert.True(
      await race.WaitForAdvisoryWaiterAsync($"ta_map_camera_placement:{TestCameras.One}", Timeout),
      "the placement write did not wait on the camera's placement lock");

    race.Release("reference-read");
    Assert.True(await move.WaitAsync(Timeout));
    await promotion.WaitAsync(Timeout);

    // One reference regardless of the order, and the move reported the point of the camera it saw.
    var references = await race.First.CameraPlacements.AsNoTracking()
      .CountAsync(p => p.camera_id == TestCameras.One && p.is_reference);
    Assert.Equal(1, references);
  }
}
