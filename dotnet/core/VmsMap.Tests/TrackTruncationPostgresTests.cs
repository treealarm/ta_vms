using Microsoft.EntityFrameworkCore;
using Npgsql;
using VmsDb;
using VmsMap.Db;
using VmsMap.Domain;

namespace VmsMap.Tests;

/// <summary>
/// The box read cuts at its limit and says so: a window with more points than requested answers
/// with the near end of the order and `truncated`, so the map can tell an incomplete picture from
/// a complete one. Needs PostgreSQL; skipped unless VMS_MAP_TEST_DSN points at a scratch database.
/// </summary>
[Collection("postgis")]
public class TrackTruncationPostgresTests
{
  private static readonly string? Dsn = Environment.GetEnvironmentVariable("VMS_MAP_TEST_DSN");

  private const double Lat = 41.3;
  private const double Lon = 69.24;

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

  private static TrackPointDTO Point(string ownerId, DateTime at, double lat) => new()
  {
    id = ownerId,
    timestamp = at,
    figure = new GeoObjectDTO
    {
      location = new GeometryCircleDTO(new Geo2DCoordDTO { Lat = lat, Lon = Lon }),
    },
    extra_props = new List<ObjExtraPropertyDTO>(),
  };

  /// <summary>
  /// One node owning every point of the test, then points at 0 s, 1 s, 1 s and 2 s. The two points
  /// at 1 s differ in latitude, so the order they come back in can be read from the answer.
  /// </summary>
  private static async Task<Fixture?> SeedAsync()
  {
    var opened = await OpenAsync();
    if (opened is null)
      return null;

    var owner = CameraObjectId.For("camera-1");
    opened.Db.Markers.Add(new DBMarker { id = Utils.ConvertObjectIdToGuid(owner)!.Value, name = "hall" });
    await opened.Db.SaveChangesAsync();

    var zero = new DateTime(2026, 12, 6, 12, 0, 0, DateTimeKind.Utc);
    await opened.Tracks.InsertManyAsync(
    [
      Point(owner, zero, Lat),
      Point(owner, zero.AddSeconds(1), Lat + 0.0001),
      Point(owner, zero.AddSeconds(1), Lat + 0.0002),
      Point(owner, zero.AddSeconds(2), Lat),
    ]);

    return opened;
  }

  private static BoxTrackDTO Box(DateTime zero, int count) => new()
  {
    wn = [Lon - 1, Lat - 1],
    es = [Lon + 1, Lat + 1],
    time_start = zero.AddHours(-1),
    time_end = zero.AddHours(1),
    sort = -1,
    count = count,
  };

  private static readonly DateTime Zero = new(2026, 12, 6, 12, 0, 0, DateTimeKind.Utc);

  [Fact]
  public async Task ANewestFirstWindowCutsItsOldestPointAndSaysSo()
  {
    if (await SeedAsync() is not { } o)
      return;

    var page = await o.Tracks.GetTracksByBox(Box(Zero, count: 2));

    Assert.True(page.Truncated);
    Assert.Equal(2, page.Tracks.Count);
    Assert.Equal(Zero.AddSeconds(2), page.Tracks[0].timestamp);
    Assert.Equal(Zero.AddSeconds(1), page.Tracks[1].timestamp);
  }

  [Fact]
  public async Task AWindowThatFitsIsNotTruncated()
  {
    if (await SeedAsync() is not { } o)
      return;

    var page = await o.Tracks.GetTracksByBox(Box(Zero, count: 10));

    Assert.False(page.Truncated);
    Assert.Equal(4, page.Tracks.Count);
  }

  [Fact]
  public async Task PointsOfOneTimestampComeBackInTheSameOrderEveryTime()
  {
    if (await SeedAsync() is not { } o)
      return;

    var first = await o.Tracks.GetTracksByBox(Box(Zero, count: 2));
    var second = await o.Tracks.GetTracksByBox(Box(Zero, count: 2));

    // The tie is broken by the row id, not by whatever the database happens to return first, so
    // the cut boundary cannot move between two identical requests.
    Assert.Equal(
      first.Tracks.Select(Latitude).ToList(),
      second.Tracks.Select(Latitude).ToList());
  }

  [Fact]
  public async Task ARequestAboveTheLimitIsCappedAtTenThousand()
  {
    if (await SeedAsync() is not { } o)
      return;
    var owner = Utils.ConvertObjectIdToGuid(CameraObjectId.For("camera-1"))!;

    // More points than the cap, so a request that asks for a million can only answer 10 000: the
    // limit is a server ceiling, not a suggestion the caller may raise.
    const int extra = 10_002;
    await o.Db.Database.ExecuteSqlInterpolatedAsync($"""
      INSERT INTO track_points (id, object_id, timestamp, figure, extra_props)
      SELECT gen_random_uuid(), {owner}, {Zero},
             ST_SetSRID(ST_MakePoint({Lon}, {Lat}), 4326), '[]'::jsonb
      FROM generate_series(1, {extra}) i
      """);

    var page = await o.Tracks.GetTracksByBox(Box(Zero, count: 1_000_000));

    Assert.True(page.Truncated);
    Assert.Equal(10_000, page.Tracks.Count);
  }

  private static double Latitude(TrackPointDTO point) =>
    ((GeometryCircleDTO)point.figure!.location!).coord!.Lat;
}
