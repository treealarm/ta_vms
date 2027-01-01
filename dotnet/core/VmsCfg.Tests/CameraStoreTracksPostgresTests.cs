using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Vms.Cfg;
using VmsDb;

namespace VmsCfg.Tests;

/// <summary>
/// The one setting the track feature asks the administrator for. Absent means "no opinion": a new
/// camera records, an existing one keeps what it had, and only an explicit false turns it off.
/// Needs PostgreSQL; runs only when VMS_CFG_TEST_DSN points at a scratch database.
/// </summary>
public class CameraStoreTracksPostgresTests
{
  private static readonly string? Dsn = Environment.GetEnvironmentVariable("VMS_CFG_TEST_DSN");

  private static async Task<(NpgsqlDataSource Source, CameraStorage Storage)?> OpenAsync()
  {
    if (string.IsNullOrWhiteSpace(Dsn))
      return null;

    await using (var migrationSource = new NpgsqlDataSourceBuilder(Dsn).Build())
    {
      await new VmsDbMigrator(
        migrationSource, "VmsCfgTest", AppContext.BaseDirectory, "hashtext('ta_vms_schema_migrations')")
        .MigrateAsync();
    }

    var source = new NpgsqlDataSourceBuilder(Dsn).Build();
    var options = new DbContextOptionsBuilder<VmsCfgDbContext>().UseNpgsql(source).Options;
    var storage = new CameraStorage(
      source, new PooledDbContextFactory<VmsCfgDbContext>(options), null!, null!,
      NullLogger<CameraStorage>.Instance, DeploymentProfile.FromRole("site", null));

    return (source, storage);
  }

  private static CameraSetup Camera(string cameraId, string? name = null, bool? storeTracks = null)
  {
    var setup = new CameraSetup
    {
      CameraId = cameraId,
      ServerId = "srv1",
      Name = name ?? "Hall",
    };
    if (storeTracks.HasValue)
      setup.StoreTracks = storeTracks.Value;
    return setup;
  }

  // Read the row itself rather than GetCameraAsync: that path also refreshes the schedule and
  // stream-stats caches, which need Dapr, and neither is part of this contract.
  private static async Task<(string Name, bool StoreTracks)> ReadAsync(
    NpgsqlDataSource source, string cameraId)
  {
    await using var command = source.CreateCommand(
      "SELECT name, store_tracks FROM camera_setup WHERE camera_id = $1::uuid;");
    command.Parameters.AddWithValue(cameraId);
    await using var reader = await command.ExecuteReaderAsync();
    Assert.True(await reader.ReadAsync());
    return (reader.GetString(0), reader.GetBoolean(1));
  }

  [Fact]
  public async Task AbsentOnCreateRecordsAndAbsentOnUpdateKeepsTheStoredChoice()
  {
    var opened = await OpenAsync();
    if (opened is not { } o)
      return;

    await using var source = o.Source;
    var cameraId = Guid.NewGuid().ToString();

    await o.Storage.SetupCameraAsync(Camera(cameraId), default);
    Assert.True((await ReadAsync(source, cameraId)).StoreTracks);

    // An explicit false is the administrator's decision.
    await o.Storage.SetupCameraAsync(Camera(cameraId, storeTracks: false), default);
    Assert.False((await ReadAsync(source, cameraId)).StoreTracks);

    // A caller that does not know the field saves the same camera again: the choice survives.
    await o.Storage.SetupCameraAsync(Camera(cameraId, name: "Renamed"), default);
    var row = await ReadAsync(source, cameraId);
    Assert.Equal("Renamed", row.Name);
    Assert.False(row.StoreTracks);

    await o.Storage.SetupCameraAsync(Camera(cameraId, storeTracks: true), default);
    Assert.True((await ReadAsync(source, cameraId)).StoreTracks);
  }
}
