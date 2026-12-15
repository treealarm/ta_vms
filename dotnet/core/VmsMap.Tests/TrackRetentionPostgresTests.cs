using Microsoft.EntityFrameworkCore;
using NetTopologySuite.Geometries;
using Npgsql;
using VmsDb;
using VmsMap.Db;
using VmsMap.Domain;

namespace VmsMap.Tests;

/// <summary>
/// History is kept for a month and no longer. The pass reads the rows to delete a batch at a time
/// and must keep everything fresher than the window, whatever the batch size. Needs PostgreSQL;
/// skipped unless VMS_MAP_TEST_DSN points at a scratch database.
/// </summary>
[Collection("postgis")]
public class TrackRetentionPostgresTests
{
  private static readonly string? Dsn = Environment.GetEnvironmentVariable("VMS_MAP_TEST_DSN");

  private static readonly DateTime Now = new(2026, 12, 6, 12, 0, 0, DateTimeKind.Utc);

  private sealed record Fixture(NpgsqlDataSource Source, VmsMapDbContext Db);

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

    return new Fixture(dataSource, db);
  }

  private static DBTrackPoint Point(DateTime at) => new()
  {
    id = Utils.NewGuid(),
    timestamp = at,
    figure = new GeometryFactory(new PrecisionModel(), 4326)
      .CreatePoint(new Coordinate(69.24, 41.3)),
  };

  private static async Task<Fixture?> SeedAsync()
  {
    var opened = await OpenAsync();
    if (opened is null)
      return null;

    opened.Db.Tracks.AddRange(
      Point(Now - TrackRetentionService.Retention - TimeSpan.FromDays(11)),
      Point(Now - TrackRetentionService.Retention - TimeSpan.FromDays(10)),
      Point(Now - TrackRetentionService.Retention - TimeSpan.FromDays(9)),
      // Exactly at the window's edge is still inside it: the cutoff is strict.
      Point(Now - TrackRetentionService.Retention),
      Point(Now - TimeSpan.FromDays(29)));
    await opened.Db.SaveChangesAsync();
    return opened;
  }

  [Fact]
  public async Task ThePassDeletesExpiredPointsInBatchesAndKeepsTheRest()
  {
    if (await SeedAsync() is not { } o)
      return;
    const int batchSize = 2;

    var deleted = await TrackRetentionService.DeleteExpiredAsync(
      o.Db, Now - TrackRetentionService.Retention, batchSize, CancellationToken.None);

    // Three expired points, in two batches: the pass has to go round more than once.
    Assert.Equal(3, deleted);
    var left = await o.Db.Tracks.AsNoTracking().ToListAsync();
    Assert.Equal(2, left.Count);
    Assert.All(left, point =>
      Assert.True(point.timestamp >= Now - TrackRetentionService.Retention));
  }

  [Fact]
  public async Task APassWithNothingExpiredDeletesNothing()
  {
    var o = await OpenAsync();
    if (o is null)
      return;

    o.Db.Tracks.Add(Point(Now - TimeSpan.FromDays(1)));
    await o.Db.SaveChangesAsync();

    var deleted = await TrackRetentionService.DeleteExpiredAsync(
      o.Db, Now - TrackRetentionService.Retention, TrackRetentionService.BatchSize,
      CancellationToken.None);

    Assert.Equal(0, deleted);
    Assert.Equal(1, await o.Db.Tracks.CountAsync());
  }
}
