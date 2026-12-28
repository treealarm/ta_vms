using Dapr.Client;
using Grpc.Core;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Vms.Cfg;
using VmsDb;

namespace VmsCfg.Tests;

[Collection("VmsCfgPostgres")]
public sealed class SiteIdentityPostgresTests
{
  private static readonly string? Dsn = Environment.GetEnvironmentVariable("VMS_CFG_TEST_DSN");
  private static readonly string[] EnvNames =
  [
    "TAVMS_ROLE", "TAVMS_INSTALLATION_PROFILE", "MEDIA_SERVER_PAIRS",
    "VMS_MTX_HOST", "VMS_STORAGE_BASE_PATH", "TAVMS_DISTRIBUTED_DIR",
  ];

  private sealed class TempDatabase : IAsyncDisposable
  {
    public string Name { get; }
    public string ConnectionString { get; }
    public NpgsqlDataSource Source { get; }
    public IDbContextFactory<VmsCfgDbContext> Factory { get; }

    private TempDatabase(string name, string connectionString, NpgsqlDataSource source,
      IDbContextFactory<VmsCfgDbContext> factory)
    {
      Name = name;
      ConnectionString = connectionString;
      Source = source;
      Factory = factory;
    }

    public static async Task<TempDatabase> CreateAsync()
    {
      var baseBuilder = new NpgsqlConnectionStringBuilder(Dsn);
      var name = "ta_site_test_" + Guid.NewGuid().ToString("N")[..12];
      var adminBuilder = new NpgsqlConnectionStringBuilder(baseBuilder.ConnectionString)
      {
        Database = "postgres", Pooling = false,
      };
      await using (var admin = new NpgsqlConnection(adminBuilder.ConnectionString))
      {
        await admin.OpenAsync();
        await using var create = new NpgsqlCommand($"CREATE DATABASE {name};", admin);
        await create.ExecuteNonQueryAsync();
      }
      var builder = new NpgsqlConnectionStringBuilder(baseBuilder.ConnectionString)
      {
        Database = name, Pooling = false,
      };
      await using (var migrationSource = new NpgsqlDataSourceBuilder(builder.ConnectionString).Build())
      {
        await new VmsDbMigrator(migrationSource, "VmsCfgTest", AppContext.BaseDirectory,
          "hashtext('ta_vms_schema_migrations')").MigrateAsync();
      }
      var source = new NpgsqlDataSourceBuilder(builder.ConnectionString).Build();
      var options = new DbContextOptionsBuilder<VmsCfgDbContext>().UseNpgsql(source).Options;
      var factory = new PooledDbContextFactory<VmsCfgDbContext>(options);
      return new TempDatabase(name, builder.ConnectionString, source, factory);
    }

    public async ValueTask DisposeAsync()
    {
      await Source.DisposeAsync();
      var builder = new NpgsqlConnectionStringBuilder(ConnectionString) { Database = "postgres", Pooling = false };
      await using var admin = new NpgsqlConnection(builder.ConnectionString);
      await admin.OpenAsync();
      await using var terminate = new NpgsqlCommand(
        "SELECT pg_terminate_backend(pid) FROM pg_stat_activity WHERE datname = $1 AND pid <> pg_backend_pid();", admin);
      terminate.Parameters.AddWithValue(Name);
      await terminate.ExecuteNonQueryAsync();
      await using var drop = new NpgsqlCommand($"DROP DATABASE IF EXISTS {Name};", admin);
      await drop.ExecuteNonQueryAsync();
    }
  }

  private static Dictionary<string, string?> SnapshotEnv() =>
    EnvNames.ToDictionary(n => n, Environment.GetEnvironmentVariable, StringComparer.Ordinal);

  private static void RestoreEnv(Dictionary<string, string?> snapshot)
  {
    foreach (var (name, value) in snapshot)
      Environment.SetEnvironmentVariable(name, value);
  }

  private static async Task SeedAsync(TempDatabase db, DeploymentProfile profile)
  {
    var migrator = new DbMigrator(
      db.Source, null!, db.Factory,
      new DaprClientBuilder().UseHttpEndpoint("http://127.0.0.1:1").Build(), profile);
    await using var connection = await db.Source.OpenConnectionAsync();
    await migrator.SeedAsync(connection, CancellationToken.None);
  }

  private static NodeRegistry Registry(TempDatabase db, DeploymentProfile profile)
  {
    var storage = new CameraStorage(db.Source, db.Factory, null!, null!, NullLogger<CameraStorage>.Instance);
    return new NodeRegistry(db.Factory, storage, NullLogger<NodeRegistry>.Instance, profile);
  }

  [Fact]
  public async Task An_empty_new_site_starts_without_fabricating_rows_and_keeps_one_generated_site_id()
  {
    if (string.IsNullOrWhiteSpace(Dsn)) return;
    var saved = SnapshotEnv();
    await using var db = await TempDatabase.CreateAsync();
    try
    {
      Environment.SetEnvironmentVariable("TAVMS_ROLE", "site");
      Environment.SetEnvironmentVariable("TAVMS_INSTALLATION_PROFILE", "site");
      Environment.SetEnvironmentVariable("MEDIA_SERVER_PAIRS", "");
      Environment.SetEnvironmentVariable("VMS_MTX_HOST", "10.0.0.5");
      Environment.SetEnvironmentVariable("VMS_STORAGE_BASE_PATH", "/tmp/fake-storage");
      Environment.SetEnvironmentVariable("TAVMS_DISTRIBUTED_DIR", "/tmp/fake-dist");
      var profile = DeploymentProfile.FromEnvironment();
      Assert.True(profile.NewSiteProfile);

      await SeedAsync(db, profile);
      var registry = Registry(db, profile);
      await registry.CloseLegacyEnrollmentForNewSiteAsync(CancellationToken.None);

      await using (var cmd = db.Source.CreateCommand("""
        SELECT
          (SELECT count(*) FROM media_server_node)::int,
          (SELECT count(*) FROM media_mtx_server)::int,
          (SELECT count(*) FROM storage)::int,
          (SELECT site_id::text FROM deployment WHERE id = 1),
          (SELECT enrollment_open FROM deployment WHERE id = 1);
        """))
      await using (var reader = await cmd.ExecuteReaderAsync())
      {
        Assert.True(await reader.ReadAsync());
        Assert.Equal(0, reader.GetInt32(0));
        Assert.Equal(0, reader.GetInt32(1));
        Assert.Equal(0, reader.GetInt32(2));
        var siteId = reader.GetString(3);
        Assert.True(Guid.TryParse(siteId, out _));
        Assert.False(reader.GetBoolean(4));
      }

      var deployment = await registry.GetDeploymentAsync(CancellationToken.None);
      Assert.Equal(["site"], deployment.Roles);
      Assert.False(deployment.LegacyJoin);
      Assert.False(deployment.EnrollmentOpen);
      Assert.True(Guid.TryParse(deployment.SiteId, out _));
      // A second start returns the same generated identity, never a new one.
      var restarted = await Registry(db, profile).GetDeploymentAsync(CancellationToken.None);
      Assert.Equal(deployment.SiteId, restarted.SiteId);

      var setEnrollment = await Assert.ThrowsAsync<RpcException>(() =>
        registry.SetEnrollmentOpenAsync(true, CancellationToken.None));
      Assert.Equal(StatusCode.FailedPrecondition, setEnrollment.StatusCode);
      var enroll = await Assert.ThrowsAsync<RpcException>(() =>
        registry.EnrollAsync("node-1", "192.168.1.10", true, true, CancellationToken.None));
      Assert.Equal(StatusCode.FailedPrecondition, enroll.StatusCode);
      var token = await Assert.ThrowsAsync<RpcException>(() =>
        registry.IssueAppTokenAsync("vms", CancellationToken.None));
      Assert.Equal(StatusCode.FailedPrecondition, token.StatusCode);
    }
    finally
    {
      RestoreEnv(saved);
    }
  }

  [Fact]
  public async Task Configured_pairs_are_imported_once_without_admission_and_legacy_seed_is_preserved()
  {
    if (string.IsNullOrWhiteSpace(Dsn)) return;
    var saved = SnapshotEnv();
    await using var db = await TempDatabase.CreateAsync();
    try
    {
      Environment.SetEnvironmentVariable("TAVMS_ROLE", "site");
      Environment.SetEnvironmentVariable("TAVMS_INSTALLATION_PROFILE", "standalone");
      Environment.SetEnvironmentVariable("MEDIA_SERVER_PAIRS", "vms:vmsfs:vmsonvif:vmslogger:roitrc:vmsanalytics");
      Environment.SetEnvironmentVariable("VMS_MTX_HOST", "");
      Environment.SetEnvironmentVariable("VMS_STORAGE_BASE_PATH", "");
      var profile = DeploymentProfile.FromEnvironment();
      Assert.True(profile.NewSiteProfile);
      Assert.Equal(["site", "node"], profile.Roles);

      await SeedAsync(db, profile);
      var registry = Registry(db, profile);
      var imported = await registry.ListAsync(CancellationToken.None);
      var row = Assert.Single(imported);
      Assert.Equal("vms", row.ServerId);
      Assert.False(row.Active);
      Assert.False(row.Configured);
      Assert.Empty(await registry.ListActiveAsync(CancellationToken.None));
      Assert.False(await registry.IsKnownServerAsync("vms", CancellationToken.None));

      // A later start with changed env does not rewrite the imported registry.
      Environment.SetEnvironmentVariable("MEDIA_SERVER_PAIRS", "vms-2:vmsfs-2:vmsonvif-2:vmslogger-2");
      await SeedAsync(db, profile);
      var after = Assert.Single(await registry.ListAsync(CancellationToken.None));
      Assert.Equal("vms", after.ServerId);

      // A test pair admitted explicitly is the only active selection; inactive rows stay listed.
      await using (var admit = db.Source.CreateCommand("""
        INSERT INTO media_server_node (server_id, fs_id, onvif_id, logger_id, name, active)
        VALUES ('test-node', 'fs-test', 'onvif-test', 'logger-test', 'test-node', true);
        """))
        await admit.ExecuteNonQueryAsync();
      Assert.Equal(["test-node"], (await registry.ListActiveAsync(CancellationToken.None)).Select(n => n.ServerId));
      Assert.True(await registry.IsKnownServerAsync("test-node", CancellationToken.None));
      Assert.False(await registry.IsKnownServerAsync("vms", CancellationToken.None));
      Assert.Equal(2, (await registry.ListAsync(CancellationToken.None)).Count);

      var deployment = await registry.GetDeploymentAsync(CancellationToken.None);
      Assert.Equal(["site", "node"], deployment.Roles);
      Assert.False(deployment.LegacyJoin);
    }
    finally
    {
      RestoreEnv(saved);
    }
  }

  [Fact]
  public async Task Legacy_profile_keeps_seeding_configured_pairs_at_every_start()
  {
    if (string.IsNullOrWhiteSpace(Dsn)) return;
    var saved = SnapshotEnv();
    await using var db = await TempDatabase.CreateAsync();
    try
    {
      Environment.SetEnvironmentVariable("TAVMS_ROLE", "core");
      Environment.SetEnvironmentVariable("TAVMS_INSTALLATION_PROFILE", "");
      Environment.SetEnvironmentVariable("MEDIA_SERVER_PAIRS", "vms:vmsfs:vmsonvif:vmslogger:roitrc:vmsanalytics");
      Environment.SetEnvironmentVariable("VMS_MTX_HOST", "127.0.0.1");
      Environment.SetEnvironmentVariable("VMS_STORAGE_BASE_PATH", "");
      Environment.SetEnvironmentVariable("TAVMS_DISTRIBUTED_DIR", "/tmp/dist");
      var profile = DeploymentProfile.FromEnvironment();
      Assert.False(profile.NewSiteProfile);
      Assert.True(profile.LegacyJoinAvailable);

      await SeedAsync(db, profile);
      var registry = Registry(db, profile);
      var row = Assert.Single(await registry.ListAsync(CancellationToken.None));
      Assert.Equal("vms", row.ServerId);
      Assert.True(row.Configured);
      Assert.True(row.Active);
      Assert.Contains("vms", (await registry.ListActiveAsync(CancellationToken.None)).Select(n => n.ServerId));

      Environment.SetEnvironmentVariable("MEDIA_SERVER_PAIRS", "vms-2:vmsfs-2:vmsonvif-2:vmslogger-2");
      await SeedAsync(db, profile);
      var rows = await registry.ListAsync(CancellationToken.None);
      Assert.Equal(2, rows.Count);
      Assert.False(rows.Single(r => r.ServerId == "vms").Configured);
      Assert.True(rows.Single(r => r.ServerId == "vms-2").Configured);
    }
    finally
    {
      RestoreEnv(saved);
    }
  }
}
