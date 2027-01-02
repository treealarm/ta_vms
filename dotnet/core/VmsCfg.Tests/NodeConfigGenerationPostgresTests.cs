using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Npgsql;
using VmsDb;

namespace VmsCfg.Tests;

/// <summary>
/// Every declaration write bumps the generation of every affected addressable node server_id in
/// the same transaction, including the old owner on a move and nodes reached through shared
/// dependencies (profiles, schedules, storage, MediaMTX, integrations, armed state). The device
/// config revision and device-config-version key remain separate invalidation mechanisms.
/// </summary>
[Collection("VmsCfgPostgres")]
public sealed class NodeConfigGenerationPostgresTests
{
  private static readonly string? Dsn = Environment.GetEnvironmentVariable("VMS_CFG_TEST_DSN");

  [Fact]
  public async Task CameraWritesMoveDisableAndDeleteBumpAffectedNodesInTheSameTransaction()
  {
    if (Dsn is null) return;
    await using var db = await Database.OpenAsync();
    var nodeA = Unique("node-a");
    var nodeB = Unique("node-b");
    var cameraId = await db.AddCameraAsync(nodeA);
    var before = await db.GenerationAsync(nodeA);

    await using (var connection = await db.Source.OpenConnectionAsync())
    {
      await using var transaction = await connection.BeginTransactionAsync();
      await using var command = new NpgsqlCommand(
        "UPDATE camera_setup SET server_id = $2 WHERE camera_id = $1::uuid;", connection, transaction);
      command.Parameters.AddWithValue(cameraId);
      command.Parameters.AddWithValue(nodeB);
      await command.ExecuteNonQueryAsync();
      await transaction.RollbackAsync();
    }
    Assert.Equal(before, await db.GenerationAsync(nodeA));
    Assert.Equal(0UL, await db.GenerationAsync(nodeB));

    await db.ExecAsync("UPDATE camera_setup SET server_id = $2 WHERE camera_id = $1::uuid;",
      cameraId, nodeB);
    var afterMoveA = await db.GenerationAsync(nodeA);
    var afterMoveB = await db.GenerationAsync(nodeB);
    Assert.True(afterMoveA > before);
    Assert.True(afterMoveB > 0);

    await db.ExecAsync("UPDATE device SET enabled = false WHERE id = $1::uuid;", cameraId);
    Assert.True(await db.GenerationAsync(nodeB) > afterMoveB);

    var beforeDelete = await db.GenerationAsync(nodeB);
    await db.ExecAsync("DELETE FROM device WHERE id = $1::uuid;", cameraId);
    Assert.True(await db.GenerationAsync(nodeB) > beforeDelete);
  }

  [Fact]
  public async Task SharedProfilesAndSchedulesBumpEveryUsingNodeThroughReverseReferences()
  {
    if (Dsn is null) return;
    await using var db = await Database.OpenAsync();
    var nodeA = Unique("node-a");
    var nodeB = Unique("node-b");
    var cameraA = await db.AddCameraAsync(nodeA);
    var cameraB = await db.AddCameraAsync(nodeB);
    var profileId = Guid.NewGuid().ToString();
    var scheduleId = Guid.NewGuid().ToString();
    await db.ExecAsync("""
      INSERT INTO recording_profile (id, name, mode, pre_record_seconds, post_record_seconds, segment_seconds)
      VALUES ($1::uuid, $2, 'continuous', 0, 0, 60);
      """, profileId, Unique("profile"));
    await db.ExecAsync("""
      INSERT INTO camera_stream (camera_id, stream_name, recording_profile_id)
      VALUES ($1::uuid, 'main', $2::uuid);
      """, cameraA, profileId);
    await db.ExecAsync("""
      INSERT INTO camera_stream (camera_id, stream_name, override_profile_id)
      VALUES ($1::uuid, 'main', $2::uuid);
      """, cameraB, profileId);
    await db.ExecAsync("""
      INSERT INTO recording_schedule (id, name, timezone) VALUES ($1::uuid, $2, 'UTC');
      """, scheduleId, Unique("schedule"));
    await db.ExecAsync(
      "INSERT INTO camera_schedule (camera_id, schedule_id) VALUES ($1::uuid, $2::uuid);",
      cameraA, scheduleId);
    await db.ExecAsync(
      "INSERT INTO camera_schedule (camera_id, schedule_id) VALUES ($1::uuid, $2::uuid);",
      cameraB, scheduleId);

    var beforeA = await db.GenerationAsync(nodeA);
    var beforeB = await db.GenerationAsync(nodeB);

    await db.ExecAsync("UPDATE recording_profile SET mode = 'prealarm' WHERE id = $1::uuid;", profileId);
    Assert.True(await db.GenerationAsync(nodeA) > beforeA);
    Assert.True(await db.GenerationAsync(nodeB) > beforeB);

    var afterProfileA = await db.GenerationAsync(nodeA);
    var afterProfileB = await db.GenerationAsync(nodeB);
    await db.ExecAsync("""
      INSERT INTO recording_schedule_window (schedule_id, kind, day_of_week, start_second, end_second)
      VALUES ($1::uuid, 'weekly', 1, 0, 3600);
      """, scheduleId);
    Assert.True(await db.GenerationAsync(nodeA) > afterProfileA);
    Assert.True(await db.GenerationAsync(nodeB) > afterProfileB);

    await db.ExecAsync("DELETE FROM device WHERE id = ANY($1::uuid[]);", new[] { Guid.Parse(cameraA), Guid.Parse(cameraB) });
    await db.ExecAsync("DELETE FROM recording_profile WHERE id = $1::uuid;", profileId);
    await db.ExecAsync("DELETE FROM recording_schedule WHERE id = $1::uuid;", scheduleId);
  }

  [Fact]
  public async Task StorageAndMediaMtxAssignmentsBumpTheirOwnerAndUsingNodes()
  {
    if (Dsn is null) return;
    await using var db = await Database.OpenAsync();
    var nodeA = Unique("node-a");
    var nodeB = Unique("node-b");
    var storageId = Guid.NewGuid().ToString();
    var cameraId = await db.AddCameraAsync(nodeA);

    var beforeStorage = await db.GenerationAsync(nodeA);
    await db.ExecAsync("""
      INSERT INTO storage (storage_id, root_path, reserved_bytes, disabled, owner_server_id)
      VALUES ($1::uuid, $2, 0, false, $3);
      """, storageId, "/data/" + Unique("root"), nodeA);
    Assert.True(await db.GenerationAsync(nodeA) > beforeStorage);

    var afterInsert = await db.GenerationAsync(nodeA);
    await db.ExecAsync(
      "UPDATE storage SET disabled = true WHERE storage_id = $1::uuid;", storageId);
    Assert.True(await db.GenerationAsync(nodeA) > afterInsert);

    var afterDisable = await db.GenerationAsync(nodeA);
    await db.ExecAsync(
      "INSERT INTO camera_storage (camera_id, storage_id, priority) VALUES ($1::uuid, $2::uuid, 0);",
      cameraId, storageId);
    Assert.True(await db.GenerationAsync(nodeA) > afterDisable);

    var mtxId = Guid.NewGuid().ToString();
    var beforeMtx = await db.GenerationAsync(nodeA);
    await db.ExecAsync("""
      INSERT INTO media_mtx_server (id, name, host, server_id)
      VALUES ($1::uuid, $2, 'media.example', $3);
      """, mtxId, Unique("mtx"), nodeA);
    Assert.True(await db.GenerationAsync(nodeA) > beforeMtx);

    var beforeCameraMtx = await db.GenerationAsync(nodeA);
    await db.ExecAsync(
      "UPDATE camera_setup SET media_mtx_server_id = $2::uuid WHERE camera_id = $1::uuid;",
      cameraId, mtxId);
    Assert.True(await db.GenerationAsync(nodeA) > beforeCameraMtx);

    var beforeMtxChange = await db.GenerationAsync(nodeA);
    await db.ExecAsync("UPDATE media_mtx_server SET host = 'media2.example' WHERE id = $1::uuid;", mtxId);
    Assert.True(await db.GenerationAsync(nodeA) > beforeMtxChange);
    Assert.Equal(0UL, await db.GenerationAsync(nodeB));

    // A node default is inherited by its cameras, so changing that server bumps the defaulting
    // node too even when no camera names it explicitly.
    var defaultMtxId = Guid.NewGuid().ToString();
    await db.ExecAsync("""
      INSERT INTO media_mtx_server (id, name, host) VALUES ($1::uuid, $2, 'default.example');
      """, defaultMtxId, Unique("mtx-default"));
    await db.ExecAsync("""
      INSERT INTO media_server_node (server_id, fs_id, onvif_id, logger_id, name)
      VALUES ($1, $1 || '-fs', $1 || '-onvif', $1 || '-logger', $1);
      """, nodeB);
    var beforeDefaultSet = await db.GenerationAsync(nodeB);
    await db.ExecAsync(
      "UPDATE media_server_node SET media_mtx_server_id = $2::uuid WHERE server_id = $1;",
      nodeB, defaultMtxId);
    var afterDefault = await db.GenerationAsync(nodeB);
    Assert.True(afterDefault > beforeDefaultSet);
    await db.ExecAsync(
      "UPDATE media_mtx_server SET host = 'default2.example' WHERE id = $1::uuid;", defaultMtxId);
    Assert.True(await db.GenerationAsync(nodeB) > afterDefault);
    await db.ExecAsync(
      "UPDATE media_server_node SET media_mtx_server_id = NULL WHERE server_id = $1;", nodeB);
    await db.ExecAsync("DELETE FROM media_mtx_server WHERE id = $1::uuid;", defaultMtxId);
    await db.ExecAsync("DELETE FROM media_server_node WHERE server_id = $1;", nodeB);

    await db.ExecAsync("DELETE FROM device WHERE id = $1::uuid;", cameraId);
    await db.ExecAsync("DELETE FROM storage WHERE storage_id = $1::uuid;", storageId);
    await db.ExecAsync("DELETE FROM media_mtx_server WHERE id = $1::uuid;", mtxId);
  }

  [Fact]
  public async Task IntegrationAndArmedChangesBumpNodeGenerationWhileHeartbeatsDoNot()
  {
    if (Dsn is null) return;
    await using var db = await Database.OpenAsync();
    var nodeA = Unique("node-a");
    var nodeB = Unique("node-b");
    var integration = "testint" + Guid.NewGuid().ToString("N")[..8];
    var cameraId = Guid.NewGuid().ToString();
    await db.ExecAsync("""
      INSERT INTO integration_manifest (integration_id, api_version, manifest)
      VALUES ($1, 1, '{}'::jsonb);
      """, integration);
    await db.ExecAsync("""
      INSERT INTO integration_instance (integration_id, app_id, display_name)
      VALUES ($1, $2, $2);
      """, integration, integration + "-1");
    await db.ExecAsync("""
      INSERT INTO device (id, kind, integration, name, enabled, generation, instance_app_id)
      VALUES ($1::uuid, 'camera', $2, 'camera', true, gen_random_uuid(), $3);
      """, cameraId, integration, integration + "-1");
    await db.ExecAsync(
      "INSERT INTO camera_setup (camera_id, server_id) VALUES ($1::uuid, $2);", cameraId, nodeA);

    var beforePlacement = await db.GenerationAsync(nodeA);
    await db.ExecAsync("""
      INSERT INTO integration_instance_placement (app_id, deployment_node)
      VALUES ($1, $2);
      """, integration + "-1", nodeA);
    Assert.True(await db.GenerationAsync(nodeA) > beforePlacement);

    var beforeMove = await db.GenerationAsync(nodeA);
    await db.ExecAsync("""
      UPDATE integration_instance_placement SET deployment_node = $2 WHERE app_id = $1;
      """, integration + "-1", nodeB);
    Assert.True(await db.GenerationAsync(nodeA) > beforeMove);
    Assert.True(await db.GenerationAsync(nodeB) > 0);

    var beforeConfig = await db.GenerationAsync(nodeA);
    await db.ExecAsync("""
      UPDATE integration_instance SET config = '{"endpoint":"x"}'::jsonb
      WHERE integration_id = $1 AND app_id = $2;
      """, integration, integration + "-1");
    Assert.True(await db.GenerationAsync(nodeA) > beforeConfig);

    var beforeHeartbeat = await db.GenerationAsync(nodeA);
    await db.ExecAsync("""
      UPDATE integration_instance SET version = '2.0.0', last_seen_at = now()
      WHERE integration_id = $1 AND app_id = $2;
      """, integration, integration + "-1");
    Assert.Equal(beforeHeartbeat, await db.GenerationAsync(nodeA));

    await db.ExecAsync(
      "INSERT INTO camera_states (camera_id, armed) VALUES ($1::uuid, true);", cameraId);
    var afterArmed = await db.GenerationAsync(nodeA);
    Assert.True(afterArmed > beforeHeartbeat);
    await db.ExecAsync(
      "UPDATE camera_states SET armed = false WHERE camera_id = $1::uuid;", cameraId);
    Assert.True(await db.GenerationAsync(nodeA) > afterArmed);

    await db.ExecAsync("DELETE FROM device WHERE id = $1::uuid;", cameraId);
    await db.ExecAsync("DELETE FROM integration_manifest WHERE integration_id = $1;", integration);
  }

  [Fact]
  public async Task EventSubscriptionWritesBumpEveryNodeThroughTheLocalReactionArtifact()
  {
    if (Dsn is null) return;
    await using var db = await Database.OpenAsync();
    var nodeA = Unique("node-a");
    var nodeB = Unique("node-b");
    await db.AddCameraAsync(nodeA);
    await db.AddCameraAsync(nodeB);
    await db.ExecAsync("""
      INSERT INTO media_server_node (server_id, fs_id, onvif_id, logger_id, name)
      VALUES ($1, $1 || '-fs', $1 || '-onvif', $1 || '-logger', $1),
             ($2, $2 || '-fs', $2 || '-onvif', $2 || '-logger', $2);
      """, nodeA, nodeB);
    var subscription = Guid.NewGuid().ToString();

    var beforeA = await db.GenerationAsync(nodeA);
    var beforeB = await db.GenerationAsync(nodeB);
    await db.ExecAsync("""
      INSERT INTO event_subscriptions
        (id, name, enabled, event_name, source_filter, armed_condition, cooldown_ms)
      VALUES ($1::uuid, 'door alarm', true, 'sensor', '{}'::jsonb, 'any', 0);
      """, subscription);
    Assert.True(await db.GenerationAsync(nodeA) > beforeA);
    Assert.True(await db.GenerationAsync(nodeB) > beforeB);

    var afterInsertA = await db.GenerationAsync(nodeA);
    var afterInsertB = await db.GenerationAsync(nodeB);
    await db.ExecAsync("""
      INSERT INTO subscription_actions (subscription_id, position, kind, params)
      VALUES ($1::uuid, 0, 'retain_recording', '{}'::jsonb);
      """, subscription);
    Assert.True(await db.GenerationAsync(nodeA) > afterInsertA);
    Assert.True(await db.GenerationAsync(nodeB) > afterInsertB);

    var afterActionA = await db.GenerationAsync(nodeA);
    await db.ExecAsync(
      "UPDATE event_subscriptions SET enabled = false WHERE id = $1::uuid;", subscription);
    Assert.True(await db.GenerationAsync(nodeA) > afterActionA);

    var beforeDeleteA = await db.GenerationAsync(nodeA);
    var beforeDeleteB = await db.GenerationAsync(nodeB);
    await db.ExecAsync("DELETE FROM event_subscriptions WHERE id = $1::uuid;", subscription);
    Assert.True(await db.GenerationAsync(nodeA) > beforeDeleteA);
    Assert.True(await db.GenerationAsync(nodeB) > beforeDeleteB);
  }

  [Fact]
  public async Task TheConfiguredGenerationReaderMatchesTheTransactionallyBumpedValue()
  {
    if (Dsn is null) return;
    await using var db = await Database.OpenAsync();
    var node = Unique("node-a");
    Assert.Equal(0UL, await db.Generations.GetGenerationAsync(node, CancellationToken.None));
    var camera = await db.AddCameraAsync(node);
    var direct = await db.GenerationAsync(node);
    Assert.True(direct > 0);
    Assert.Equal(
      direct, await db.Generations.GetGenerationAsync(node, CancellationToken.None));
    Assert.Equal(0UL, await db.Generations.GetGenerationAsync(Unique("other"), CancellationToken.None));
    await db.ExecAsync("DELETE FROM device WHERE id = $1::uuid;", camera);
  }

  private static string Unique(string prefix) => $"{prefix}-{Guid.NewGuid():N}";

  private sealed class Database : IAsyncDisposable
  {
    private Database(NpgsqlDataSource source, IDbContextFactory<VmsCfgDbContext> factory)
    {
      Source = source;
      Factory = factory;
      Generations = new NodeConfigGenerationStorage(factory);
    }

    public NpgsqlDataSource Source { get; }
    public IDbContextFactory<VmsCfgDbContext> Factory { get; }
    public NodeConfigGenerationStorage Generations { get; }

    public static async Task<Database> OpenAsync()
    {
      await using (var migrationSource = new NpgsqlDataSourceBuilder(Dsn!).Build())
      {
        await new VmsDbMigrator(
          migrationSource, "VmsCfgTest", AppContext.BaseDirectory,
          "hashtext('ta_vms_schema_migrations')").MigrateAsync();
      }
      var source = new NpgsqlDataSourceBuilder(Dsn!).Build();
      var options = new DbContextOptionsBuilder<VmsCfgDbContext>().UseNpgsql(source).Options;
      return new Database(source, new PooledDbContextFactory<VmsCfgDbContext>(options));
    }

    public async Task<string> AddCameraAsync(string serverId)
    {
      var cameraId = Guid.NewGuid().ToString();
      await ExecAsync("""
        INSERT INTO device (id, kind, integration, name, enabled, generation)
        VALUES ($1::uuid, 'camera', 'onvif', '', true, gen_random_uuid());
        """, cameraId);
      await ExecAsync(
        "INSERT INTO camera_setup (camera_id, server_id) VALUES ($1::uuid, $2);", cameraId, serverId);
      return cameraId;
    }

    public async Task<ulong> GenerationAsync(string serverId)
    {
      await using var command = Source.CreateCommand(
        "SELECT count(*) FROM node_config_generation WHERE server_id = $1;");
      command.Parameters.AddWithValue(serverId);
      var value = await command.ExecuteScalarAsync();
      return value is long generation && generation > 0 ? (ulong)generation : 0UL;
    }

    public async Task ExecAsync(string sql, params object[] values)
    {
      await using var command = Source.CreateCommand(sql);
      for (var i = 0; i < values.Length; i++)
        command.Parameters.AddWithValue(values[i]);
      await command.ExecuteNonQueryAsync();
    }

    public async ValueTask DisposeAsync() => await Source.DisposeAsync();
  }
}
