using Dapr.Client;
using Grpc.Core;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Npgsql;
using NpgsqlTypes;
using Vms.Cfg;
using VmsDb;

namespace VmsFs.Tests;

// Two nodes have independent ta_fs databases: a cleaner and an import runner on one node see and
// touch only its own rows. Creates two scratch databases of its own beside VMS_FS_TEST_DSN.
public sealed class NodeDatabaseIsolationPostgresTests
{
  private static readonly string? Dsn = Environment.GetEnvironmentVariable("VMS_FS_TEST_DSN");
  private const string ClipPrefix = "clip-";
  private static readonly string CameraId = Guid.NewGuid().ToString();
  private static readonly string StorageId = Guid.NewGuid().ToString();
  private const string StreamName = "main";
  private const string OtherStreamName = "sub";
  private static readonly TimeSpan Lease = TimeSpan.FromMinutes(1);

  [PostgresFact]
  public async Task CleanupAndJobClaimOnOneNodeDoNotSeeOrTouchAnotherNodesRows()
  {
    var baseBuilder = new NpgsqlConnectionStringBuilder(Dsn);
    var nameA = $"ta_fs_iso_a_{Guid.NewGuid():N}";
    var nameB = $"ta_fs_iso_b_{Guid.NewGuid():N}";
    await CreateDatabaseAsync(baseBuilder, nameA);
    await CreateDatabaseAsync(baseBuilder, nameB);
    try
    {
      var dsnA = DatabaseDsn(baseBuilder, nameA);
      var dsnB = DatabaseDsn(baseBuilder, nameB);
      await using var sourceA = await PrepareAsync(dsnA);
      await using var sourceB = await PrepareAsync(dsnB);
      var factoryA = Factory(sourceA);
      var factoryB = Factory(sourceB);
      var storageA = Storage(factoryA, sourceA);
      var storageB = Storage(factoryB, sourceB);
      var jobsA = new EdgeImportJobStore(sourceA);
      var jobsB = new EdgeImportJobStore(sourceB);

      var clipUid = Guid.NewGuid();
      var now = DateTime.UtcNow;
      await using (var db = await factoryA.CreateDbContextAsync())
      {
        db.Clips.Add(new DbClip
        {
          ClipUid = clipUid,
          FilePath = $"{ClipPrefix}{clipUid}.mp4",
          CameraId = CameraId,
          StreamName = "",
          StorageId = StorageId,
          StartTs = now.AddMinutes(-10),
          EndTs = now.AddMinutes(-9),
          SizeBytes = 0,
          Retained = false,
          Origin = "live",
        });
        await db.SaveChangesAsync();
      }
      await jobsA.EnqueueAsync(CameraId, StreamName, now.AddMinutes(-10), now.AddMinutes(-9), null, CancellationToken.None);

      // Node B's cleaner candidates and import claim see none of node A's rows.
      Assert.Empty(await storageB.GetUnretainedCandidatesAsync(60, null, 100, CancellationToken.None));
      Assert.Null(await jobsB.ClaimAsync([(CameraId, StreamName)], Lease, CancellationToken.None));
      Assert.False(await storageB.DeleteClipRecordAsync(clipUid, CancellationToken.None));

      // Node A still sees and removes its own clip and job.
      var candidates = await storageA.GetUnretainedCandidatesAsync(60, null, 100, CancellationToken.None);
      Assert.Equal([clipUid], candidates.Select(c => c.ClipUid));
      var claimed = await jobsA.ClaimAsync([(CameraId, StreamName)], Lease, CancellationToken.None);
      Assert.NotNull(claimed);
      Assert.True(await storageA.DeleteClipRecordAsync(clipUid, CancellationToken.None));
      Assert.Empty(await storageA.GetUnretainedCandidatesAsync(60, null, 100, CancellationToken.None));
    }
    finally
    {
      await DropDatabaseAsync(baseBuilder, nameA);
      await DropDatabaseAsync(baseBuilder, nameB);
    }
  }

  [PostgresFact]
  public async Task ThreeIndependentDatabasesKeepDuplicateUuidsAndEqualTimestampsSeparate()
  {
    var baseBuilder = new NpgsqlConnectionStringBuilder(Dsn);
    var names = new[]
    {
      $"ta_fs_iso3_a_{Guid.NewGuid():N}",
      $"ta_fs_iso3_b_{Guid.NewGuid():N}",
      $"ta_fs_iso3_c_{Guid.NewGuid():N}",
    };
    var sources = new List<NpgsqlDataSource>();
    try
    {
      var factories = new List<PooledDbContextFactory<ClipsDbContext>>();
      var storages = new List<ClipStorage>();
      foreach (var name in names)
      {
        await CreateDatabaseAsync(baseBuilder, name);
        var source = await PrepareAsync(DatabaseDsn(baseBuilder, name));
        sources.Add(source);
        var factory = Factory(source);
        factories.Add(factory);
        storages.Add(Storage(factory, source));
      }

      var clipUid = Guid.NewGuid();
      var cameraId = Guid.NewGuid().ToString();
      var storageId = Guid.NewGuid().ToString();
      var started = DateTime.UtcNow.AddMinutes(-10);
      for (var i = 0; i < factories.Count; i++)
      {
        await using var db = await factories[i].CreateDbContextAsync();
        db.Clips.Add(new DbClip
        {
          ClipUid = clipUid,
          FilePath = $"node-{i}.mp4",
          CameraId = cameraId,
          StreamName = "",
          StorageId = storageId,
          StartTs = started,
          EndTs = started.AddMinutes(1),
          SizeBytes = 0,
          Retained = false,
          Origin = "live",
        });
        await db.SaveChangesAsync();
      }

      // The same clip UUID and timestamp exist in all three databases; each answers with its own row.
      for (var i = 0; i < storages.Count; i++)
      {
        var candidates = await storages[i].GetUnretainedCandidatesAsync(60, null, 100, CancellationToken.None);
        var only = Assert.Single(candidates);
        Assert.Equal(clipUid, only.ClipUid);
        Assert.Equal($"node-{i}.mp4", only.FilePath);
      }

      Assert.True(await storages[0].DeleteClipRecordAsync(clipUid, CancellationToken.None));
      Assert.Empty(await storages[0].GetUnretainedCandidatesAsync(60, null, 100, CancellationToken.None));
      Assert.Single(await storages[1].GetUnretainedCandidatesAsync(60, null, 100, CancellationToken.None));
      Assert.Single(await storages[2].GetUnretainedCandidatesAsync(60, null, 100, CancellationToken.None));

      // Equal outage timestamps order deterministically by outage_uid; another database's rows
      // are not visible here.
      const string outageLow = "00000000-0000-0000-0000-000000000001";
      const string outageHigh = "00000000-0000-0000-0000-000000000002";
      var outageCamera = Guid.NewGuid().ToString();
      var otherOutageCamera = Guid.NewGuid().ToString();
      await InsertOutageAsync(sources[0], outageHigh, otherOutageCamera, started);
      await InsertOutageAsync(sources[0], outageLow, outageCamera, started);
      await InsertOutageAsync(sources[1], outageLow, outageCamera, started);

      var storeA = new SourceOutageStore(sources[0]);
      var storeB = new SourceOutageStore(sources[1]);
      var listA = await storeA.ListAsync(null, null, null, 10, CancellationToken.None);
      Assert.Equal([outageLow, outageHigh], listA.Select(o => o.OutageUid.ToString()));
      var listB = await storeB.ListAsync(null, null, null, 10, CancellationToken.None);
      Assert.Equal([outageLow], listB.Select(o => o.OutageUid.ToString()));
    }
    finally
    {
      foreach (var source in sources)
        await source.DisposeAsync();
      foreach (var name in names)
        await DropDatabaseAsync(baseBuilder, name);
    }
  }

  [PostgresFact]
  public async Task EdgeImportJobsForCamerasNoLongerScheduledAreCancelled()
  {
    var source = await PrepareAsync(Dsn!);
    await using var _ = source;
    var moved = Guid.NewGuid().ToString();
    var kept = Guid.NewGuid().ToString();
    var start = DateTime.UtcNow.AddHours(-1);
    var store = new EdgeImportJobStore(source);
    try
    {
      await store.EnqueueAsync(
        moved, StreamName, start, start.AddMinutes(1), null, CancellationToken.None);
      await store.EnqueueAsync(
        kept, StreamName, start, start.AddMinutes(1), null, CancellationToken.None);

      var cancelled = await store.CancelForStreamsNotInAsync(
        [(kept, StreamName)], "camera moved", CancellationToken.None);

      Assert.True(cancelled >= 1);
      Assert.Null(await store.ClaimAsync([(moved, StreamName)], Lease, CancellationToken.None));
      var claimed = await store.ClaimAsync([(kept, StreamName)], Lease, CancellationToken.None);
      Assert.NotNull(claimed);
      Assert.Equal(kept, claimed!.CameraId);
    }
    finally
    {
      await using var delete = source.CreateCommand(
        "DELETE FROM edge_import_jobs WHERE camera_id = ANY($1::uuid[]);");
      delete.Parameters.AddWithValue(new[] { Guid.Parse(moved), Guid.Parse(kept) });
      await delete.ExecuteNonQueryAsync();
    }
  }

  [PostgresFact]
  public async Task EdgeImportJobsForAStreamNoLongerSelectedAreNotClaimedAndAreCancelled()
  {
    var source = await PrepareAsync(Dsn!);
    await using var _ = source;
    var camera = Guid.NewGuid().ToString();
    var start = DateTime.UtcNow.AddHours(-1);
    var store = new EdgeImportJobStore(source);
    try
    {
      await store.EnqueueAsync(
        camera, StreamName, start, start.AddMinutes(1), null, CancellationToken.None);
      await store.EnqueueAsync(
        camera, OtherStreamName, start.AddMinutes(2), start.AddMinutes(3), null,
        CancellationToken.None);

      // The old stream's job is older, but only the currently selected pair may be claimed.
      var claimed = await store.ClaimAsync(
        [(camera, OtherStreamName)], Lease, CancellationToken.None);
      Assert.NotNull(claimed);
      Assert.Equal(OtherStreamName, claimed!.StreamName);

      var cancelled = await store.CancelForStreamsNotInAsync(
        [(camera, OtherStreamName)], "stream changed", CancellationToken.None);
      Assert.True(cancelled >= 1);
      Assert.Null(await store.ClaimAsync([(camera, StreamName)], Lease, CancellationToken.None));

      await using (var states = source.CreateCommand("""
        SELECT stream_name, state FROM edge_import_jobs WHERE camera_id = $1::uuid;
        """))
      {
        states.Parameters.AddWithValue(camera);
        var byStream = new Dictionary<string, string>();
        await using var reader = await states.ExecuteReaderAsync();
        while (await reader.ReadAsync())
          byStream[reader.GetString(0)] = reader.GetString(1);
        Assert.Equal("cancelled", byStream[StreamName]);
        Assert.Equal("running", byStream[OtherStreamName]);
      }
    }
    finally
    {
      await using var delete = source.CreateCommand(
        "DELETE FROM edge_import_jobs WHERE camera_id = $1::uuid;");
      delete.Parameters.AddWithValue(camera);
      await delete.ExecuteNonQueryAsync();
    }
  }

  [PostgresFact]
  public async Task OutageListFiltersAllowedCamerasBeforeTheLimit()
  {
    var source = await PrepareAsync(Dsn!);
    await using var _ = source;
    var visibleCamera = Guid.NewGuid().ToString();
    var hiddenCamera = Guid.NewGuid().ToString();
    var started = DateTime.UtcNow.AddMinutes(-10);
    try
    {
      await InsertOutageAsync(source, Guid.NewGuid().ToString(), hiddenCamera, started.AddMinutes(2));
      await InsertOutageAsync(source, Guid.NewGuid().ToString(), hiddenCamera, started.AddMinutes(1));
      await InsertOutageAsync(source, Guid.NewGuid().ToString(), visibleCamera, started);

      var store = new SourceOutageStore(source);
      var listed = await store.ListAsync(
        null, null, null, 1, CancellationToken.None, null, [visibleCamera]);

      var only = Assert.Single(listed);
      Assert.Equal(visibleCamera, only.CameraId);
    }
    finally
    {
      await using var delete = source.CreateCommand(
        "DELETE FROM source_outages WHERE camera_id = ANY($1::uuid[]);");
      delete.Parameters.AddWithValue(new[] { Guid.Parse(visibleCamera), Guid.Parse(hiddenCamera) });
      await delete.ExecuteNonQueryAsync();
    }
  }

  [PostgresFact]
  public async Task PendingOutagesFilterAllowedCamerasBeforeTheLimit()
  {
    var source = await PrepareAsync(Dsn!);
    await using var _ = source;
    var enabledCamera = Guid.NewGuid().ToString();
    var movedCamera = Guid.NewGuid().ToString();
    var now = DateTime.UtcNow;
    try
    {
      await InsertPendingOutageAsync(source, Guid.NewGuid().ToString(), movedCamera,
        now.AddHours(-3), now.AddHours(-3).AddMinutes(1));
      await InsertPendingOutageAsync(source, Guid.NewGuid().ToString(), movedCamera,
        now.AddHours(-2), now.AddHours(-2).AddMinutes(1));
      await InsertPendingOutageAsync(source, Guid.NewGuid().ToString(), enabledCamera,
        now.AddHours(-1), now.AddHours(-1).AddMinutes(1));

      var store = new SourceOutageStore(source);
      var pending = await store.ListPendingAsync(
        now, now.AddDays(-1), now.AddMinutes(-30), 1,
        [(enabledCamera, StreamName)], CancellationToken.None);

      var only = Assert.Single(pending);
      Assert.Equal(enabledCamera, only.CameraId);
    }
    finally
    {
      await using var delete = source.CreateCommand(
        "DELETE FROM source_outages WHERE camera_id = ANY($1::uuid[]);");
      delete.Parameters.AddWithValue(new[] { Guid.Parse(enabledCamera), Guid.Parse(movedCamera) });
      await delete.ExecuteNonQueryAsync();
    }
  }

  [PostgresFact]
  public async Task PendingOutagesFilterByStreamPairBeforeTheLimit()
  {
    var source = await PrepareAsync(Dsn!);
    await using var _ = source;
    var camera = Guid.NewGuid().ToString();
    var now = DateTime.UtcNow;
    try
    {
      await InsertPendingOutageAsync(source, Guid.NewGuid().ToString(), camera,
        now.AddHours(-3), now.AddHours(-3).AddMinutes(1), streamName: "sub");
      await InsertPendingOutageAsync(source, Guid.NewGuid().ToString(), camera,
        now.AddHours(-2), now.AddHours(-2).AddMinutes(1), streamName: "sub");
      await InsertPendingOutageAsync(source, Guid.NewGuid().ToString(), camera,
        now.AddHours(-1), now.AddHours(-1).AddMinutes(1), streamName: StreamName);

      var store = new SourceOutageStore(source);
      var pending = await store.ListPendingAsync(
        now, now.AddDays(-1), now.AddMinutes(-30), 1,
        [(camera, StreamName)], CancellationToken.None);

      var only = Assert.Single(pending);
      Assert.Equal(camera, only.CameraId);
      Assert.Equal(StreamName, only.StreamName);
    }
    finally
    {
      await using var delete = source.CreateCommand(
        "DELETE FROM source_outages WHERE camera_id = $1::uuid;");
      delete.Parameters.AddWithValue(camera);
      await delete.ExecuteNonQueryAsync();
    }
  }

  private static async Task InsertPendingOutageAsync(
    NpgsqlDataSource source, string outageUid, string cameraId, DateTime startedTs, DateTime endedTs,
    string streamName = StreamName)
  {
    await using var cmd = source.CreateCommand("""
      INSERT INTO source_outages (outage_uid, camera_id, stream_name, started_ts, ended_ts, cause)
      VALUES ($1::uuid, $2::uuid, $3, $4, $5, $6);
      """);
    cmd.Parameters.AddWithValue(outageUid);
    cmd.Parameters.AddWithValue(cameraId);
    cmd.Parameters.AddWithValue(streamName);
    cmd.Parameters.AddWithValue(startedTs);
    cmd.Parameters.AddWithValue(endedTs);
    cmd.Parameters.AddWithValue("link_lost");
    await cmd.ExecuteNonQueryAsync();
  }

  private static async Task InsertOutageAsync(
    NpgsqlDataSource source, string outageUid, string cameraId, DateTime startedTs)
  {
    await using var cmd = source.CreateCommand("""
      INSERT INTO source_outages (outage_uid, camera_id, stream_name, started_ts, cause)
      VALUES ($1::uuid, $2::uuid, $3, $4, $5);
      """);
    cmd.Parameters.AddWithValue(outageUid);
    cmd.Parameters.AddWithValue(cameraId);
    cmd.Parameters.AddWithValue("main");
    cmd.Parameters.AddWithValue(startedTs);
    cmd.Parameters.AddWithValue("link_lost");
    await cmd.ExecuteNonQueryAsync();
  }

  private static PooledDbContextFactory<ClipsDbContext> Factory(NpgsqlDataSource source)
  {
    var options = new DbContextOptionsBuilder<ClipsDbContext>().UseNpgsql(source).Options;
    return new PooledDbContextFactory<ClipsDbContext>(options);
  }

  private static ClipStorage Storage(PooledDbContextFactory<ClipsDbContext> factory, NpgsqlDataSource source) =>
    new(factory, source,
      new CameraConfigCache(
        new UnknownCameraCfg(),
        new PostgresCameraPolicySnapshotStore(source),
        NullLogger<CameraConfigCache>.Instance),
      null!, null!);

  private static async Task<NpgsqlDataSource> PrepareAsync(string dsn)
  {
    await using (var migrationSource = new NpgsqlDataSourceBuilder(dsn).Build())
    {
      await new VmsDbMigrator(migrationSource, "VmsFsTest", AppContext.BaseDirectory, "7743512879")
        .MigrateAsync();
    }
    return new NpgsqlDataSourceBuilder(dsn).Build();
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

  private sealed class UnknownCameraCfg() : CfgService.CfgServiceClient(
    DaprClient.CreateInvocationInvoker("no-such-cfg"))
  {
    public override AsyncUnaryCall<GetDeviceResponse> GetDeviceAsync(
      GetDeviceRequest request, CallOptions options)
    {
      var answer = new GetDeviceResponse { Found = false };
      return new AsyncUnaryCall<GetDeviceResponse>(
        Task.FromResult(answer), Task.FromResult(new Metadata()),
        () => Status.DefaultSuccess, () => [], () => { });
    }
  }
}
