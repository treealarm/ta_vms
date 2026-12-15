using Microsoft.EntityFrameworkCore;
using Npgsql;
using VmsDb;
using VmsMap.Db;
using VmsMap.Domain;

namespace VmsMap.Tests;

/// <summary>
/// A detection names its camera, not a tree node: the map resolves the camera id to the camera's
/// canonical node, and that node is the point's owner — the anchor of its rights and the name the
/// tooltip shows. Needs PostgreSQL; skipped unless VMS_MAP_TEST_DSN points at a scratch database.
/// </summary>
[Collection("postgis")]
public class TrackCameraOwnerPostgresTests
{
  private static readonly string? Dsn = Environment.GetEnvironmentVariable("VMS_MAP_TEST_DSN");

  private sealed record Fixture(NpgsqlDataSource Source, VmsMapDbContext Db, TrackService Tracks);

  private static async Task<Fixture?> OpenAsync()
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

    return new Fixture(dataSource, db, new TrackService(db, new LevelService(db)));
  }

  private static TrackPointDTO Point(string? cameraId = null, string? ownerId = null) => new()
  {
    camera_id = cameraId,
    id = ownerId,
    timestamp = DateTime.UtcNow,
    figure = new GeoObjectDTO
    {
      location = new GeometryCircleDTO(new Geo2DCoordDTO { Lat = 41.3, Lon = 69.24 }),
    },
    extra_props = new List<ObjExtraPropertyDTO>(),
  };

  [Fact]
  public async Task ACameraIdBecomesTheCameraNodeOwnerAndAPointWithoutOneIsDropped()
  {
    var opened = await OpenAsync();
    if (opened is not { } o)
      return;

    var cameraNode = CameraObjectId.For("camera-1");
    var cameraNodeId = Utils.ConvertObjectIdToGuid(cameraNode)!.Value;
    o.Db.Markers.Add(new DBMarker { id = cameraNodeId, name = "Hall" });
    await o.Db.SaveChangesAsync();

    var inserted = await o.Tracks.InsertManyAsync(
    [
      Point(cameraId: "camera-1"),
      // No such camera on the map: its points are dropped, not written under nothing.
      Point(cameraId: "camera-without-a-node"),
      // The old path: a point that already names its owner is written as it came.
      Point(ownerId: cameraNode),
    ]);

    Assert.Equal(2, inserted.Count);

    var rows = await o.Db.Tracks.AsNoTracking().ToListAsync();
    Assert.Equal(2, rows.Count);
    Assert.All(rows, row => Assert.Equal(cameraNodeId, row.object_id));
  }
}
