using Dapr.Client;
using Google.Protobuf.WellKnownTypes;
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
    var storage = new CameraStorage(db.Source, db.Factory, null!, null!, NullLogger<CameraStorage>.Instance, profile);
    return new NodeRegistry(db.Factory, storage, NullLogger<NodeRegistry>.Instance, profile);
  }

  private static IntegrationRegistry Integrations(TempDatabase db) =>
    new(db.Source, db.Factory, NullLogger<IntegrationRegistry>.Instance);

  private static async Task<IntegrationRegistry> StartupAfterMigrationAsync(
    TempDatabase db, DeploymentProfile profile)
  {
    // The startup sequence of VmsCfg/Program.cs after migrations: one-time import, enrollment
    // state, builtin manifest and the node projection.
    await SeedAsync(db, profile);
    var registry = Registry(db, profile);
    await registry.CloseLegacyEnrollmentForNewSiteAsync(CancellationToken.None);
    var integrations = Integrations(db);
    if (!profile.NodeProfile)
    {
      await integrations.EnsureBuiltinAsync(CancellationToken.None);
      await integrations.SyncOnvifInstancesAsync(CancellationToken.None);
    }
    return integrations;
  }

  private static async Task<bool> PairsImportedAsync(TempDatabase db)
  {
    await using var cmd = db.Source.CreateCommand("SELECT pairs_imported FROM deployment WHERE id = 1;");
    return (bool)(await cmd.ExecuteScalarAsync())!;
  }

  private static async Task SetNodeActiveAsync(TempDatabase db, string serverId, bool active)
  {
    await using var cmd = db.Source.CreateCommand(
      "UPDATE media_server_node SET active = $2 WHERE server_id = $1;");
    cmd.Parameters.AddWithValue(serverId);
    cmd.Parameters.AddWithValue(active);
    await cmd.ExecuteNonQueryAsync();
  }

  private static async Task<Guid> InsertCameraAsync(TempDatabase db, string serverId)
  {
    var cameraId = Guid.NewGuid();
    await using (var device = db.Source.CreateCommand("""
      INSERT INTO device (id, kind, integration, name, enabled, generation)
      VALUES ($1::uuid, 'camera', 'onvif', 'camera', true, gen_random_uuid());
      """))
    {
      device.Parameters.AddWithValue(cameraId.ToString());
      await device.ExecuteNonQueryAsync();
    }
    await using (var setup = db.Source.CreateCommand(
      "INSERT INTO camera_setup (camera_id, server_id) VALUES ($1::uuid, $2);"))
    {
      setup.Parameters.AddWithValue(cameraId.ToString());
      setup.Parameters.AddWithValue(serverId);
      await setup.ExecuteNonQueryAsync();
    }
    return cameraId;
  }

  private static async Task<string?> DeviceInstanceAsync(TempDatabase db, Guid cameraId)
  {
    await using var cmd = db.Source.CreateCommand("SELECT instance_app_id FROM device WHERE id = $1::uuid;");
    cmd.Parameters.AddWithValue(cameraId.ToString());
    return await cmd.ExecuteScalarAsync() as string;
  }

  private static async Task<List<DbIntegrationInstance>> OnvifInstancesAsync(TempDatabase db)
  {
    await using var cmd = db.Source.CreateCommand("""
      SELECT app_id, display_name, desired_state, managed_by
      FROM integration_instance WHERE integration_id = 'onvif' ORDER BY app_id;
      """);
    var rows = new List<DbIntegrationInstance>();
    await using var reader = await cmd.ExecuteReaderAsync();
    while (await reader.ReadAsync())
    {
      rows.Add(new DbIntegrationInstance
      {
        IntegrationId = "onvif",
        AppId = reader.GetString(0),
        DisplayName = reader.GetString(1),
        DesiredState = reader.GetString(2),
        ManagedBy = reader.GetString(3),
      });
    }
    return rows;
  }

  private static async Task<List<(string AppId, string Node)>> PlacementsAsync(TempDatabase db)
  {
    await using var cmd = db.Source.CreateCommand(
      "SELECT app_id, deployment_node FROM integration_instance_placement ORDER BY app_id;");
    var rows = new List<(string, string)>();
    await using var reader = await cmd.ExecuteReaderAsync();
    while (await reader.ReadAsync())
      rows.Add((reader.GetString(0), reader.GetString(1)));
    return rows;
  }

  private static CfgServiceImpl CfgClient(TempDatabase db, NodeRegistry nodes, IntegrationRegistry integrations, DeploymentProfile profile)
  {
    var settings = new VmsCfgBusSettings("orderpubsub", "statestore");
    var dapr = new DaprClientBuilder().UseHttpEndpoint("http://127.0.0.1:1").Build();
    var storage = new CameraStorage(db.Source, db.Factory, null!, null!, NullLogger<CameraStorage>.Instance, profile);
    var scheduleDb = new ScheduleDb(db.Factory);
    return new CfgServiceImpl(
      storage,
      nodes,
      new CameraDeviceSettingsStorage(db.Factory),
      new AlarmDefinitionStorage(db.Factory),
      new EventSubscriptionStorage(db.Factory),
      scheduleDb,
      new ScheduleCache(scheduleDb, dapr, NullLogger<ScheduleCache>.Instance),
      dapr,
      settings,
      null!,
      null!,
      null!,
      null!,
      null!,
      integrations,
      null!,
      NullLogger<CfgServiceImpl>.Instance);
  }

  private sealed class TestServerCallContext : ServerCallContext
  {
    public static TestServerCallContext Default { get; } = new();

    protected override string MethodCore => "test";
    protected override string HostCore => "localhost";
    protected override string PeerCore => "ipv4:127.0.0.1:1";
    protected override DateTime DeadlineCore => DateTime.UtcNow.AddMinutes(1);
    protected override Metadata RequestHeadersCore => [];
    protected override CancellationToken CancellationTokenCore => CancellationToken.None;
    protected override Metadata ResponseTrailersCore => [];
    protected override Status StatusCore { get; set; }
    protected override WriteOptions? WriteOptionsCore { get; set; }
    protected override AuthContext AuthContextCore => null!;

    protected override ContextPropagationToken CreatePropagationTokenCore(ContextPropagationOptions? options) =>
      throw new NotSupportedException();

    protected override Task WriteResponseHeadersAsyncCore(Metadata responseHeaders) => Task.CompletedTask;
  }

  [PostgresFact]
  public async Task An_empty_new_site_starts_without_fabricating_rows_and_keeps_one_generated_site_id()
  {
    PostgresFactAttribute.RequireDsn();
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

      var integrations = await StartupAfterMigrationAsync(db, profile);
      var registry = Registry(db, profile);
      Assert.True(await PairsImportedAsync(db));

      // An empty first import sealed the one-time import: changing MEDIA_SERVER_PAIRS and starting
      // again (or restoring a Site whose deployment row carries the marker) imports nothing.
      Environment.SetEnvironmentVariable("MEDIA_SERVER_PAIRS", "vms:vmsfs:vmsonvif:vmslogger");
      await SeedAsync(db, profile);
      await integrations.SyncOnvifInstancesAsync(CancellationToken.None);
      Assert.True(await PairsImportedAsync(db));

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

  [PostgresFact]
  public async Task An_empty_node_starts_twice_without_fabricating_rows_or_certifying_a_parent()
  {
    PostgresFactAttribute.RequireDsn();
    var saved = SnapshotEnv();
    await using var db = await TempDatabase.CreateAsync();
    try
    {
      Environment.SetEnvironmentVariable("TAVMS_ROLE", "node");
      Environment.SetEnvironmentVariable("TAVMS_INSTALLATION_PROFILE", "standalone");
      Environment.SetEnvironmentVariable("MEDIA_SERVER_PAIRS", "vms:vmsfs:vmsonvif:vmslogger");
      Environment.SetEnvironmentVariable("VMS_MTX_HOST", "10.0.0.5");
      Environment.SetEnvironmentVariable("VMS_STORAGE_BASE_PATH", "/tmp/fake-storage");
      Environment.SetEnvironmentVariable("TAVMS_DISTRIBUTED_DIR", "/tmp/fake-dist");
      var profile = DeploymentProfile.FromEnvironment();
      Assert.True(profile.NodeProfile);
      Assert.False(profile.NewSiteProfile);
      Assert.Equal(["node"], profile.Roles);

      await StartupAfterMigrationAsync(db, profile);
      Environment.SetEnvironmentVariable("MEDIA_SERVER_PAIRS", "");
      Assert.Empty(NodeRegistry.ConfiguredPairs(profile));
      await StartupAfterMigrationAsync(db, profile);

      await using (var cmd = db.Source.CreateCommand("""
        SELECT
          (SELECT count(*) FROM media_server_node)::int,
          (SELECT count(*) FROM media_mtx_server)::int,
          (SELECT count(*) FROM storage)::int,
          (SELECT count(*) FROM device)::int,
          (SELECT count(*) FROM camera_setup)::int,
          (SELECT count(*) FROM integration_instance)::int,
          (SELECT count(*) FROM integration_manifest)::int,
          (SELECT pairs_imported FROM deployment WHERE id = 1),
          (SELECT enrollment_open FROM deployment WHERE id = 1),
          (SELECT site_id::text FROM deployment WHERE id = 1);
        """))
      await using (var reader = await cmd.ExecuteReaderAsync())
      {
        Assert.True(await reader.ReadAsync());
        Assert.Equal(0, reader.GetInt32(0));
        Assert.Equal(0, reader.GetInt32(1));
        Assert.Equal(0, reader.GetInt32(2));
        Assert.Equal(0, reader.GetInt32(3));
        Assert.Equal(0, reader.GetInt32(4));
        Assert.Equal(0, reader.GetInt32(5));
        Assert.Equal(0, reader.GetInt32(6));
        Assert.False(reader.GetBoolean(7));
        Assert.False(reader.GetBoolean(8));
        // Migration 0013 gave the local ta_cfg a random UUID; it remains a local row and is not
        // reported as the parent authority's identity.
        Assert.True(Guid.TryParse(reader.GetString(9), out _));
      }

      var registry = Registry(db, profile);
      var deployment = await registry.GetDeploymentAsync(CancellationToken.None);
      Assert.Equal(["node"], deployment.Roles);
      Assert.False(deployment.LegacyJoin);
      Assert.False(deployment.EnrollmentOpen);
      Assert.Equal(string.Empty, deployment.SiteId);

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

  [PostgresFact]
  public async Task Configured_pairs_are_imported_once_without_admission_and_legacy_seed_is_preserved()
  {
    PostgresFactAttribute.RequireDsn();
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

  [PostgresFact]
  public async Task An_inactive_imported_node_is_listed_but_not_projected_or_assigned()
  {
    PostgresFactAttribute.RequireDsn();
    var saved = SnapshotEnv();
    await using var db = await TempDatabase.CreateAsync();
    try
    {
      Environment.SetEnvironmentVariable("TAVMS_ROLE", "site");
      Environment.SetEnvironmentVariable("TAVMS_INSTALLATION_PROFILE", "site");
      Environment.SetEnvironmentVariable("MEDIA_SERVER_PAIRS", "vms:vmsfs:vmsonvif:vmslogger");
      Environment.SetEnvironmentVariable("VMS_MTX_HOST", "");
      Environment.SetEnvironmentVariable("VMS_STORAGE_BASE_PATH", "");
      var profile = DeploymentProfile.FromEnvironment();
      var integrations = await StartupAfterMigrationAsync(db, profile);
      var nodes = Registry(db, profile);
      var cfg = CfgClient(db, nodes, integrations, profile);
      var cameraId = await InsertCameraAsync(db, "vms");
      await integrations.SyncOnvifInstancesAsync(CancellationToken.None);

      var listedNodes = await cfg.ListNodes(new Empty(), TestServerCallContext.Default);
      var node = Assert.Single(listedNodes.Nodes);
      Assert.Equal("vms", node.ServerId);
      Assert.False(node.Active);

      var listedServers = await cfg.ListMediaServers(
        new ListMediaServersRequest(), TestServerCallContext.Default);
      Assert.Empty(listedServers.Servers);

      Assert.Empty(await OnvifInstancesAsync(db));
      Assert.Empty(await PlacementsAsync(db));
      Assert.Null(await DeviceInstanceAsync(db, cameraId));

      var route = await integrations.ResolveRouteAsync("onvif", cameraId.ToString(), CancellationToken.None);
      Assert.False(route.Available);
      Assert.Equal(string.Empty, route.AppId);
      Assert.True(await PairsImportedAsync(db));
    }
    finally
    {
      RestoreEnv(saved);
    }
  }

  [PostgresFact]
  public async Task Mixed_nodes_project_only_the_active_assignment_and_follow_status_changes()
  {
    PostgresFactAttribute.RequireDsn();
    var saved = SnapshotEnv();
    await using var db = await TempDatabase.CreateAsync();
    try
    {
      Environment.SetEnvironmentVariable("TAVMS_ROLE", "site");
      Environment.SetEnvironmentVariable("TAVMS_INSTALLATION_PROFILE", "site");
      Environment.SetEnvironmentVariable(
        "MEDIA_SERVER_PAIRS",
        "imported:fs-imported:onvif-imported:logger-imported,test-node:fs-test:onvif-test:logger-test::analytics-test");
      Environment.SetEnvironmentVariable("VMS_MTX_HOST", "");
      Environment.SetEnvironmentVariable("VMS_STORAGE_BASE_PATH", "");
      var profile = DeploymentProfile.FromEnvironment();
      var integrations = await StartupAfterMigrationAsync(db, profile);
      var nodes = Registry(db, profile);
      var cfg = CfgClient(db, nodes, integrations, profile);

      // Admit one of the two imported rows; the other stays registered without admission.
      await using (var admit = db.Source.CreateCommand(
        "UPDATE media_server_node SET active = true WHERE server_id = 'test-node';"))
        await admit.ExecuteNonQueryAsync();

      var activeCamera = await InsertCameraAsync(db, "test-node");
      var inactiveCamera = await InsertCameraAsync(db, "imported");
      await integrations.SyncOnvifInstancesAsync(CancellationToken.None);
      await integrations.SyncOnvifInstancesAsync(CancellationToken.None);

      var listedNodes = await cfg.ListNodes(new Empty(), TestServerCallContext.Default);
      Assert.Equal(2, listedNodes.Nodes.Count);
      var listedTestNode = listedNodes.Nodes.Single(n => n.ServerId == "test-node");
      Assert.True(listedTestNode.Active);
      Assert.Equal("analytics-test", listedTestNode.AnalyticsId);
      Assert.False(listedNodes.Nodes.Single(n => n.ServerId == "imported").Active);

      var listedServers = await cfg.ListMediaServers(
        new ListMediaServersRequest(), TestServerCallContext.Default);
      var activeServer = Assert.Single(listedServers.Servers);
      Assert.Equal("test-node", activeServer.ServerId);
      Assert.Equal("analytics-test", activeServer.AnalyticsId);
      // The state store is unreachable in this test: the node status is unknown, never offline.
      Assert.Equal("unknown", activeServer.Status);

      var instance = Assert.Single(await OnvifInstancesAsync(db));
      Assert.Equal("onvif-test", instance.AppId);
      Assert.Equal("test-node", instance.DisplayName);
      Assert.Equal(DbIntegrationInstance.DesiredRunning, instance.DesiredState);
      var placement = Assert.Single(await PlacementsAsync(db));
      Assert.Equal(("onvif-test", "test-node"), placement);
      Assert.Equal("onvif-test", await DeviceInstanceAsync(db, activeCamera));
      Assert.Null(await DeviceInstanceAsync(db, inactiveCamera));

      // The assigned camera resolves to the active node's instance.
      var route = await integrations.ResolveRouteAsync("onvif", activeCamera.ToString(), CancellationToken.None);
      Assert.Equal("onvif-test", route.AppId);

      // Status change: the node loses its active assignment. The row with devices stays as their
      // historical link, stopped and unplaced; the historical camera assignment is not erased.
      await SetNodeActiveAsync(db, "test-node", false);
      var lateCamera = await InsertCameraAsync(db, "test-node");
      await integrations.SyncOnvifInstancesAsync(CancellationToken.None);

      Assert.Empty((await cfg.ListMediaServers(
        new ListMediaServersRequest(), TestServerCallContext.Default)).Servers);
      instance = Assert.Single(await OnvifInstancesAsync(db));
      Assert.Equal(DbIntegrationInstance.DesiredStopped, instance.DesiredState);
      Assert.Equal(DbIntegrationInstance.ManagedBuiltin, instance.ManagedBy);
      Assert.Empty(await PlacementsAsync(db));
      Assert.Equal("onvif-test", await DeviceInstanceAsync(db, activeCamera));
      Assert.Null(await DeviceInstanceAsync(db, inactiveCamera));
      Assert.Null(await DeviceInstanceAsync(db, lateCamera));
      route = await integrations.ResolveRouteAsync("onvif", activeCamera.ToString(), CancellationToken.None);
      Assert.Equal("onvif-test", route.AppId);
      Assert.False(route.Available);

      // Back to active: the same row runs again, placement returns and the unassigned camera on the
      // active node is backfilled; repeated syncs keep the same counts.
      await SetNodeActiveAsync(db, "test-node", true);
      await integrations.SyncOnvifInstancesAsync(CancellationToken.None);
      await integrations.SyncOnvifInstancesAsync(CancellationToken.None);
      instance = Assert.Single(await OnvifInstancesAsync(db));
      Assert.Equal(DbIntegrationInstance.DesiredRunning, instance.DesiredState);
      Assert.Equal(("onvif-test", "test-node"), Assert.Single(await PlacementsAsync(db)));
      Assert.Equal("onvif-test", await DeviceInstanceAsync(db, lateCamera));
    }
    finally
    {
      RestoreEnv(saved);
    }
  }

  [PostgresFact]
  public async Task Registration_does_not_assign_devices_to_an_inactive_nodes_builtin_instance()
  {
    PostgresFactAttribute.RequireDsn();
    var saved = SnapshotEnv();
    await using var db = await TempDatabase.CreateAsync();
    try
    {
      Environment.SetEnvironmentVariable("TAVMS_ROLE", "site");
      Environment.SetEnvironmentVariable("TAVMS_INSTALLATION_PROFILE", "site");
      Environment.SetEnvironmentVariable("MEDIA_SERVER_PAIRS", "test-node:fs-test:onvif-test:logger-test");
      Environment.SetEnvironmentVariable("VMS_MTX_HOST", "");
      Environment.SetEnvironmentVariable("VMS_STORAGE_BASE_PATH", "");
      var profile = DeploymentProfile.FromEnvironment();
      var integrations = await StartupAfterMigrationAsync(db, profile);
      await SetNodeActiveAsync(db, "test-node", true);

      // An unassigned camera on the node, then the node becomes inactive. Registration of the
      // still-running adapter must not hand the camera to the inactive builtin instance.
      var cameraId = await InsertCameraAsync(db, "test-node");
      await integrations.SyncOnvifInstancesAsync(CancellationToken.None);
      await SetNodeActiveAsync(db, "test-node", false);
      await using (var clear = db.Source.CreateCommand(
        "UPDATE device SET instance_app_id = NULL WHERE id = $1::uuid;"))
      {
        clear.Parameters.AddWithValue(cameraId.ToString());
        await clear.ExecuteNonQueryAsync();
      }

      await integrations.RegisterAsync(new RegisterIntegrationRequest
      {
        IntegrationId = "onvif",
        AppId = "onvif-test",
        ApiVersion = 1,
        Version = "1.0.0",
        ManifestJson = CameraManifest,
      }, "onvif-test", CancellationToken.None);

      Assert.Null(await DeviceInstanceAsync(db, cameraId));

      // The same registration with the node active does assign it.
      await SetNodeActiveAsync(db, "test-node", true);
      await integrations.RegisterAsync(new RegisterIntegrationRequest
      {
        IntegrationId = "onvif",
        AppId = "onvif-test",
        ApiVersion = 1,
        Version = "1.0.0",
        ManifestJson = CameraManifest,
      }, "onvif-test", CancellationToken.None);
      Assert.Equal("onvif-test", await DeviceInstanceAsync(db, cameraId));
    }
    finally
    {
      RestoreEnv(saved);
    }
  }

  private static readonly string CameraManifest = """
    {
      "integration": { "id": "onvif", "api_version": 1, "title_key": "integration.onvif" },
      "kinds": [{
        "kind": "camera",
        "title_key": "deviceKind.cameraRegistered",
        "icon": "camera",
        "container": "server",
        "config_storage": "typed",
        "config_schema_version": 1,
        "connection_loss_state": "DISCONNECTED",
        "identity": { "rule": "caller" },
        "config": [],
        "features": ["video_stream"],
        "states": [{ "code": "NO_VIDEO", "class": "warning" }]
      }]
    }
    """;

  [PostgresFact]
  public async Task Legacy_profile_keeps_seeding_configured_pairs_at_every_start()
  {
    PostgresFactAttribute.RequireDsn();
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

  [PostgresFact]
  public async Task Standalone_seed_proposes_the_created_mediamtx_as_node_default_once()
  {
    PostgresFactAttribute.RequireDsn();
    var saved = SnapshotEnv();
    await using var db = await TempDatabase.CreateAsync();
    try
    {
      Environment.SetEnvironmentVariable("TAVMS_ROLE", "core");
      Environment.SetEnvironmentVariable("TAVMS_INSTALLATION_PROFILE", "");
      Environment.SetEnvironmentVariable("MEDIA_SERVER_PAIRS", "vms:vmsfs:vmsonvif:vmslogger");
      Environment.SetEnvironmentVariable("VMS_MTX_HOST", "127.0.0.1");
      Environment.SetEnvironmentVariable("VMS_STORAGE_BASE_PATH", "");
      Environment.SetEnvironmentVariable("TAVMS_DISTRIBUTED_DIR", "/tmp/dist");
      var profile = DeploymentProfile.FromEnvironment();

      await SeedAsync(db, profile);
      var registry = Registry(db, profile);
      var node = Assert.Single(await registry.ListAsync(CancellationToken.None));
      Assert.False(string.IsNullOrWhiteSpace(node.MediaMtxServerId));
      var defaultMtxId = node.MediaMtxServerId;

      int serverCount;
      string? defaultName;
      await using (var cmd = db.Source.CreateCommand("""
        SELECT (SELECT count(*) FROM media_mtx_server)::int,
               (SELECT name FROM media_mtx_server WHERE id = $1::uuid);
        """))
      {
        cmd.Parameters.AddWithValue(defaultMtxId);
        await using var reader = await cmd.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        serverCount = reader.GetInt32(0);
        defaultName = reader.GetString(1);
      }
      Assert.Equal(1, serverCount);
      Assert.Equal("Default", defaultName);

      // Clearing the proposed default is an explicit administrator choice; the next seed must not
      // infer it again from the catalog.
      await using (var clear = db.Source.CreateCommand(
        "UPDATE media_server_node SET media_mtx_server_id = NULL WHERE server_id = $1;"))
      {
        clear.Parameters.AddWithValue(node.ServerId);
        await clear.ExecuteNonQueryAsync();
      }
      await SeedAsync(db, profile);
      Assert.Null((await Registry(db, profile).ListAsync(CancellationToken.None))
        .Single(n => n.ServerId == node.ServerId).MediaMtxServerId);
    }
    finally
    {
      RestoreEnv(saved);
    }
  }

}
