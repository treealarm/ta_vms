using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Vms.Cfg;
using VmsDb;

namespace VmsFs.Tests;

// The camera policy snapshot table and its PostgreSQL store: the node keeps the last known
// per-stream policy so cleanup does not depend on VmsCfg staying reachable or on the camera still
// being configured.
public sealed class CameraPolicyPostgresTests
{
  private static readonly string? Dsn = Environment.GetEnvironmentVariable("VMS_FS_TEST_DSN");
  private const string MainStream = "main";
  private const string SubStream = "sub";
  private const int SingleCall = 1;

  [PostgresFact]
  public async Task SaveKeepsVanishedStreamsAndRemovedStateUntilReactivated()
  {
    await using var source = await CreateSourceAsync();
    var store = new PostgresCameraPolicySnapshotStore(source);
    var cameraId = Guid.NewGuid().ToString();
    const int mainPre = 10, mainPost = 20, subPre = 30, subPost = 40;
    const int updatedMainPre = 11, updatedMainPost = 22;
    const int updatedSubPre = 33, updatedSubPost = 44;

    await store.SaveAsync(cameraId, [
      new CameraStreamPolicy(MainStream, mainPre, mainPost, RecordingMode.RecordingContinuous),
      new CameraStreamPolicy(SubStream, subPre, subPost, RecordingMode.RecordingOff),
    ], default);

    // The sub stream vanished from the configuration: its row stays with the archive's policy,
    // while main takes the new values.
    await store.SaveAsync(cameraId, [
      new CameraStreamPolicy(MainStream, updatedMainPre, updatedMainPost, RecordingMode.RecordingContinuous),
    ], default);
    var active = await store.GetAsync(cameraId, default);
    Assert.NotNull(active);
    Assert.Equal(CameraPolicyState.Active, active.State);
    Assert.Equal(2, active.Streams.Count);
    Assert.Equal(updatedMainPre, active.Streams.Single(s => s.StreamName == MainStream).PreRecordSeconds);
    Assert.Equal(subPre, active.Streams.Single(s => s.StreamName == SubStream).PreRecordSeconds);

    await store.MarkRemovedAsync(cameraId, default);
    var removed = await store.GetAsync(cameraId, default);
    Assert.NotNull(removed);
    Assert.Equal(CameraPolicyState.Removed, removed.State);
    Assert.Equal(2, removed.Streams.Count);
    Assert.Equal(updatedMainPost, removed.Streams.Single(s => s.StreamName == MainStream).PostRecordSeconds);

    await store.SaveAsync(cameraId, [
      new CameraStreamPolicy(SubStream, updatedSubPre, updatedSubPost, RecordingMode.RecordingPrealarm),
    ], default);
    var reactivated = await store.GetAsync(cameraId, default);
    Assert.NotNull(reactivated);
    Assert.Equal(CameraPolicyState.Active, reactivated.State);
    Assert.Equal(updatedSubPre, reactivated.Streams.Single(s => s.StreamName == SubStream).PreRecordSeconds);
    Assert.Equal(updatedMainPre, reactivated.Streams.Single(s => s.StreamName == MainStream).PreRecordSeconds);
  }

  [PostgresFact]
  public async Task SaveIsAtomicWhenTheWriteFailsHalfway()
  {
    await using var source = await CreateSourceAsync();
    var store = new PostgresCameraPolicySnapshotStore(source);
    var cameraId = Guid.NewGuid().ToString();
    const int mainPre = 10, mainPost = 20, subPre = 30, subPost = 40;

    await store.SaveAsync(cameraId, [
      new CameraStreamPolicy(MainStream, mainPre, mainPost, RecordingMode.RecordingContinuous),
      new CameraStreamPolicy(SubStream, subPre, subPost, RecordingMode.RecordingOff),
    ], default);
    await store.MarkRemovedAsync(cameraId, default);

    // Two rows for the same stream make the statement fail inside the transaction; neither the
    // upsert nor the state update may leave a partial result.
    await Assert.ThrowsAnyAsync<PostgresException>(() => store.SaveAsync(cameraId, [
      new CameraStreamPolicy(MainStream, 1, 2, RecordingMode.RecordingContinuous),
      new CameraStreamPolicy(MainStream, 3, 4, RecordingMode.RecordingPrealarm),
    ], default));

    var snapshot = await store.GetAsync(cameraId, default);
    Assert.NotNull(snapshot);
    Assert.Equal(CameraPolicyState.Removed, snapshot.State);
    Assert.Equal(mainPre, snapshot.Streams.Single(s => s.StreamName == MainStream).PreRecordSeconds);
    Assert.Equal(subPost, snapshot.Streams.Single(s => s.StreamName == SubStream).PostRecordSeconds);
  }

  [PostgresFact]
  public async Task SaveRollsBackUpsertWhenTheStateActivationFails()
  {
    var baseBuilder = new NpgsqlConnectionStringBuilder(Dsn);
    var database = $"ta_fs_policy_atomic_{Guid.NewGuid():N}";
    await CreateDatabaseAsync(baseBuilder, database);
    try
    {
      var scratchDsn = DatabaseDsn(baseBuilder, database);
      await using (var migrationSource = new NpgsqlDataSourceBuilder(scratchDsn).Build())
      {
        await new VmsDbMigrator(migrationSource, "VmsFsTest", AppContext.BaseDirectory, "7743512879")
          .MigrateAsync();
      }

      await using var source = new NpgsqlDataSourceBuilder(scratchDsn).Build();
      var store = new PostgresCameraPolicySnapshotStore(source);
      var cameraId = Guid.NewGuid().ToString();
      const int mainPre = 10, mainPost = 20, subPre = 30, subPost = 40;
      const int newMainPre = 11, newMainPost = 22;
      await store.SaveAsync(cameraId, [
        new CameraStreamPolicy(MainStream, mainPre, mainPost, RecordingMode.RecordingContinuous),
        new CameraStreamPolicy(SubStream, subPre, subPost, RecordingMode.RecordingOff),
      ], default);
      await store.MarkRemovedAsync(cameraId, default);

      // The upsert has already updated main's row when the second statement reactivates the
      // vanished stream and fails; the whole transaction must roll back.
      await using (var function = source.CreateCommand("""
        CREATE FUNCTION fail_sub_activation() RETURNS trigger AS $$
        BEGIN
          IF OLD.stream_name = 'sub' AND NEW.state = 'active' THEN
            RAISE EXCEPTION 'simulated activation failure';
          END IF;
          RETURN NEW;
        END;
        $$ LANGUAGE plpgsql;
        """))
      {
        await function.ExecuteNonQueryAsync();
      }
      await using (var trigger = source.CreateCommand("""
        CREATE TRIGGER fail_sub_activation_trigger
          BEFORE UPDATE ON camera_policy_snapshots
          FOR EACH ROW EXECUTE FUNCTION fail_sub_activation();
        """))
      {
        await trigger.ExecuteNonQueryAsync();
      }

      await Assert.ThrowsAnyAsync<PostgresException>(() => store.SaveAsync(cameraId, [
        new CameraStreamPolicy(MainStream, newMainPre, newMainPost, RecordingMode.RecordingContinuous),
      ], default));

      var snapshot = await store.GetAsync(cameraId, default);
      Assert.NotNull(snapshot);
      Assert.Equal(CameraPolicyState.Removed, snapshot.State);
      var main = snapshot.Streams.Single(s => s.StreamName == MainStream);
      Assert.Equal(mainPre, main.PreRecordSeconds);
      Assert.Equal(mainPost, main.PostRecordSeconds);
      var sub = snapshot.Streams.Single(s => s.StreamName == SubStream);
      Assert.Equal(subPre, sub.PreRecordSeconds);
      Assert.Equal(subPost, sub.PostRecordSeconds);
    }
    finally
    {
      await DropDatabaseAsync(baseBuilder, database);
    }
  }

  [PostgresFact]
  public async Task RemovedCameraKeepsSnapshotAndItsUnretainedClipsAreStillCleanedByLastPolicy()
  {
    await using var source = await CreateSourceAsync();
    var store = new PostgresCameraPolicySnapshotStore(source);
    var cfg = new FakeCfgClient();
    var cameraId = Guid.NewGuid().ToString();
    const int pre = 0, post = 10;
    cfg.Handler = _ => TestCameras.FoundCamera(
      TestCameras.Stream(MainStream, RecordingMode.RecordingContinuous, pre, post));
    var cache = new CameraConfigCache(cfg, store, NullLogger<CameraConfigCache>.Instance);
    await cache.GetAsync(cameraId, default, MainStream);

    cfg.Handler = _ => new GetDeviceResponse { Found = false };
    cache.Invalidate(cameraId);

    var endTs = DateTime.UtcNow.AddMinutes(-5);
    var candidate = new ClipCleanupCandidate(
      Guid.NewGuid(), "clip.mp4", cameraId, MainStream, "storage-1", endTs, endTs.AddSeconds(-10));
    var backend = new CacheBackedCleanerBackend(cache, candidate, (_, _) => Task.FromResult(false));
    var cleaner = new ClipCleaner(backend, NullLogger<ClipCleaner>.Instance);

    await cleaner.CleanupAsync(CancellationToken.None);

    Assert.Equal([candidate.ClipUid], backend.RemovedClipUids);
    var snapshot = await store.GetAsync(cameraId, default);
    Assert.NotNull(snapshot);
    Assert.Equal(CameraPolicyState.Removed, snapshot.State);
    Assert.Equal(pre, snapshot.Streams.Single().PreRecordSeconds);
    Assert.Equal(post, snapshot.Streams.Single().PostRecordSeconds);
  }

  [PostgresFact]
  public async Task UnavailableVmsCfgAfterRestartReadsSnapshotWithoutRepeatedGrpcCalls()
  {
    await using var source = await CreateSourceAsync();
    var store = new PostgresCameraPolicySnapshotStore(source);
    var cameraId = Guid.NewGuid().ToString();
    const int pre = 12, post = 34;
    const int lookups = 3;
    await store.SaveAsync(cameraId, [
      new CameraStreamPolicy(MainStream, pre, post, RecordingMode.RecordingPrealarm),
    ], default);

    // A fresh cache is what a restarted VmsFs has: nothing in memory, VmsCfg unreachable.
    var cfg = new FakeCfgClient { Failure = new InvalidOperationException("vmscfg unavailable") };
    var cache = new CameraConfigCache(cfg, store, NullLogger<CameraConfigCache>.Instance);

    CameraConfig? resolved = null;
    for (var i = 0; i < lookups; i++)
      resolved = await cache.GetAsync(cameraId, default, MainStream);

    Assert.Equal(new CameraConfig(RecordingMode.RecordingPrealarm, pre, post), resolved);
    Assert.Equal(SingleCall, cfg.Calls);
    var snapshot = await store.GetAsync(cameraId, default);
    Assert.NotNull(snapshot);
    Assert.Equal(CameraPolicyState.Active, snapshot.State);
  }

  [PostgresFact]
  public async Task MigrationBackfillsExistingRetentionEventsWithTheFallbackWindow()
  {
    var baseBuilder = new NpgsqlConnectionStringBuilder(Dsn);
    var database = $"ta_fs_policy_mig_{Guid.NewGuid():N}";
    await CreateDatabaseAsync(baseBuilder, database);
    var tempRoot = Directory.CreateTempSubdirectory("ta-vms-policy-mig-");
    try
    {
      const string baseline = "0000_init.sql";
      const string deliveries = "0001_retain_event_deliveries.sql";
      var scratchDsn = DatabaseDsn(baseBuilder, database);
      var migrationsDir = Path.Combine(tempRoot.FullName, "Grpc", "migrations");
      Directory.CreateDirectory(migrationsDir);
      var realMigrations = Path.Combine(AppContext.BaseDirectory, "Grpc", "migrations");
      File.Copy(Path.Combine(realMigrations, baseline), Path.Combine(migrationsDir, baseline));
      File.Copy(Path.Combine(realMigrations, deliveries), Path.Combine(migrationsDir, deliveries));

      await using (var source = new NpgsqlDataSourceBuilder(scratchDsn).Build())
      {
        await new VmsDbMigrator(source, "VmsFsTest", tempRoot.FullName, "7743512879").MigrateAsync();
      }

      var eventUuid = Guid.NewGuid();
      var cameraId = Guid.NewGuid().ToString();
      await using (var source = new NpgsqlDataSourceBuilder(scratchDsn).Build())
      {
        await using (var conn = await source.OpenConnectionAsync())
        await using (var insert = new NpgsqlCommand("""
          INSERT INTO retention_events(event_uuid, event_id, camera_id, alarm_start_ts, alarm_end_ts)
          VALUES($1, $2, $3::uuid, now(), now() + interval '30 seconds');
          """, conn))
        {
          insert.Parameters.AddWithValue(eventUuid);
          insert.Parameters.AddWithValue("migration");
          insert.Parameters.AddWithValue(cameraId);
          await insert.ExecuteNonQueryAsync();
        }
      }

      await using (var migrationSource = new NpgsqlDataSourceBuilder(scratchDsn).Build())
      {
        await new VmsDbMigrator(migrationSource, "VmsFsTest", AppContext.BaseDirectory, "7743512879")
          .MigrateAsync();
      }

      await using (var source = new NpgsqlDataSourceBuilder(scratchDsn).Build())
      {
        await using (var select = source.CreateCommand(
          "SELECT pre_record_seconds, post_record_seconds FROM retention_events WHERE event_uuid = $1"))
        {
          select.Parameters.AddWithValue(eventUuid);
          await using var reader = await select.ExecuteReaderAsync();
          Assert.True(await reader.ReadAsync());
          Assert.Equal(30, reader.GetInt32(0));
          Assert.Equal(30, reader.GetInt32(1));
        }

        await using (var defaults = source.CreateCommand("""
          SELECT count(*) FROM information_schema.columns
          WHERE table_name = 'retention_events'
            AND column_name IN ('pre_record_seconds', 'post_record_seconds')
            AND column_default IS NULL;
          """))
        {
          Assert.Equal(2L, (long)(await defaults.ExecuteScalarAsync())!);
        }
      }
    }
    finally
    {
      await DropDatabaseAsync(baseBuilder, database);
      try { tempRoot.Delete(recursive: true); } catch { }
    }
  }

  private static async Task<NpgsqlDataSource> CreateSourceAsync()
  {
    await using (var migrationSource = new NpgsqlDataSourceBuilder(Dsn!).Build())
    {
      await new VmsDbMigrator(migrationSource, "VmsFsTest", AppContext.BaseDirectory, "7743512879")
        .MigrateAsync();
    }
    return new NpgsqlDataSourceBuilder(Dsn!).Build();
  }

  private static string DatabaseDsn(NpgsqlConnectionStringBuilder baseBuilder, string database) =>
    new NpgsqlConnectionStringBuilder(baseBuilder.ConnectionString)
    {
      Database = database,
      Pooling = false,
    }.ConnectionString;

  private static async Task CreateDatabaseAsync(NpgsqlConnectionStringBuilder baseBuilder, string database)
  {
    await using var conn = new NpgsqlConnection(DatabaseDsn(baseBuilder, "postgres"));
    await conn.OpenAsync();
    await using var cmd = new NpgsqlCommand($"CREATE DATABASE \"{database}\";", conn);
    await cmd.ExecuteNonQueryAsync();
  }

  private static async Task DropDatabaseAsync(NpgsqlConnectionStringBuilder baseBuilder, string database)
  {
    await using var conn = new NpgsqlConnection(DatabaseDsn(baseBuilder, "postgres"));
    await conn.OpenAsync();
    await using var cmd = new NpgsqlCommand($"DROP DATABASE IF EXISTS \"{database}\" WITH (FORCE);", conn);
    await cmd.ExecuteNonQueryAsync();
  }
}
