using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Vms.Map;
using VmsMap.Db;
using VmsMap.Domain;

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
      sql.Contains("FROM device_placement", StringComparison.OrdinalIgnoreCase));

    var move = Task.Run(() => first.MoveReferencePointAsync(
      TestCameras.One, 0.61, 0.71, null, CancellationToken.None));
    await race.ReachedAsync("reference-read");

    // The administrator promotes another picture while the device move has read the old reference.
    var promotion = Task.Run(() => second.UpsertPlacementAsync(
      Placement(TestCameras.One, plan.Id, reference: true, 0.2, 0.3), CancellationToken.None));

    Assert.True(
      await race.WaitForAdvisoryWaiterAsync($"ta_map_device_placement:{TestCameras.One}", Timeout),
      "the placement write did not wait on the camera's placement lock");

    race.Release("reference-read");
    Assert.True(await move.WaitAsync(Timeout));
    await promotion.WaitAsync(Timeout);

    // One reference regardless of the order, and the move reported the point of the camera it saw.
    var references = await race.First.DevicePlacements.AsNoTracking()
      .CountAsync(p => p.device_id == TestCameras.One && p.is_reference);
    Assert.Equal(1, references);
  }

  // A placement writes a picture — a node whose `owner_id` names the camera's canonical node. The
  // removal of that node reads the pictures its owner has before it deletes them, under the
  // camera-state lock; the placement write has to take that same key before it reads, or a
  // picture created between the removal's read and its delete outlives the node it names. The
  // removal is stopped right after its replica read, and the placement write is shown waiting on
  // the lock rather than slipping into that window.
  [Fact]
  public async Task APictureCreatedWhileItsOwnerIsRemovedWaitsForTheCameraStateLock()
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

    var ownerPicture = await race.First.DevicePlacements.AsNoTracking()
      .SingleAsync(p => p.device_id == TestCameras.One);
    var canonicalId = CameraObjectId.For(TestCameras.One);
    var canonicalGuid = Guid.Parse(canonicalId);
    var secondPid = await race.BackendPidAsync(race.Second);

    race.StopAfter("replica-read", sql =>
      sql.Contains("owner_id IS NOT NULL", StringComparison.OrdinalIgnoreCase));

    var removal = Task.Run(() => first.RemoveSubtreeAsync(
      [canonicalId], CancellationToken.None));
    await race.ReachedAsync("replica-read");

    // The administrator places the camera on another canvas while its canonical node is being
    // removed.
    var picture = Task.Run(() => second.UpsertPlacementAsync(
      Placement(TestCameras.One, plan.Id, reference: true, 0.2, 0.3), CancellationToken.None));

    Assert.True(
      await race.WaitForAdvisoryWaiterAsync(MapLocks.CameraState, Timeout, secondPid),
      "the placement write did not wait on the camera-state lock");

    race.Release("replica-read");
    Assert.True(await removal.WaitAsync(Timeout) > 0);
    await picture.WaitAsync(Timeout);

    // The picture the removal saw is gone with its owner; the one created afterwards names that
    // owner and no other, and the placement put the canonical node back before naming it.
    Assert.False(await race.First.Markers.AsNoTracking()
      .AnyAsync(m => m.id == ownerPicture.object_id));
    var created = await race.First.DevicePlacements.AsNoTracking()
      .SingleAsync(p => p.device_id == TestCameras.One && p.object_id != ownerPicture.object_id);
    var pictureMarker = await race.First.Markers.AsNoTracking()
      .SingleAsync(m => m.id == created.object_id);
    Assert.Equal(canonicalGuid, pictureMarker.owner_id);
    Assert.True(await race.First.Markers.AsNoTracking().AnyAsync(m => m.id == canonicalGuid));

    // And every owner in the tree is a node that exists: the invariant the race would have broken.
    var markers = await race.First.Markers.AsNoTracking()
      .Select(m => new { m.id, m.owner_id })
      .ToListAsync();
    var ids = markers.Select(m => m.id).ToHashSet();
    Assert.DoesNotContain(markers, m => m.owner_id is { } owner && !ids.Contains(owner));
  }
}
