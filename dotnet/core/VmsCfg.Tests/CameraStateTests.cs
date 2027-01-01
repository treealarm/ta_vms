using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Vms.Cfg;
using VmsDb;

namespace VmsCfg.Tests;

// The effective flag the map writes is a row in camera_states; proving what a write does needs
// PostgreSQL and runs only when VMS_CFG_TEST_DSN points at a scratch database.
public class CameraStatePostgresTests
{
  private static readonly string? Dsn = Environment.GetEnvironmentVariable("VMS_CFG_TEST_DSN");

  private static async Task<(NpgsqlDataSource Source, CameraStorage Storage, string CameraId)?>
    OpenAsync()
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
    // The camera state methods touch neither cache: only the database and the log are theirs.
    var storage = new CameraStorage(
      source, new PooledDbContextFactory<VmsCfgDbContext>(options), null!, null!,
      NullLogger<CameraStorage>.Instance, DeploymentProfile.FromRole("site", null));

    var cameraId = Guid.NewGuid().ToString();
    await CameraFixtures.InsertCameraAsync(source, cameraId, "srv1", "Hall");

    return (source, storage, cameraId);
  }

  [Fact]
  public async Task ACameraThatNeverHadAStateRowIsNotArmed()
  {
    var opened = await OpenAsync();
    if (opened is not { } o)
      return;

    await using var source = o.Source;
    Assert.False(await o.Storage.GetCameraArmedAsync(o.CameraId, default));
  }

  [Fact]
  public async Task TheDerivedWriteCreatesTheRowAndThenStaysQuiet()
  {
    var opened = await OpenAsync();
    if (opened is not { } o)
      return;

    await using var source = o.Source;

    Assert.True(await o.Storage.SetCameraEffectiveArmedAsync(o.CameraId, true, default));
    Assert.True(await o.Storage.GetCameraArmedAsync(o.CameraId, default));

    Assert.False(await o.Storage.SetCameraEffectiveArmedAsync(o.CameraId, true, default));
    Assert.True(await o.Storage.SetCameraEffectiveArmedAsync(o.CameraId, false, default));
    Assert.False(await o.Storage.GetCameraArmedAsync(o.CameraId, default));
  }

  [Fact]
  public async Task TheBulkReadAnswersOnlyCamerasWithARow()
  {
    var opened = await OpenAsync();
    if (opened is not { } o)
      return;

    await using var source = o.Source;
    var missingCameraId = Guid.NewGuid().ToString();
    await o.Storage.SetCameraEffectiveArmedAsync(o.CameraId, true, default);

    var states = await o.Storage.GetCameraArmedManyAsync(
      [o.CameraId, missingCameraId, "not-a-uuid"], default);

    var state = Assert.Single(states);
    Assert.Equal(o.CameraId, state.Key);
    Assert.True(state.Value);
  }
}
