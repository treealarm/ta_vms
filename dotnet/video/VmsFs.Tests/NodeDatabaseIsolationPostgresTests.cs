using Dapr.Client;
using Grpc.Core;
using Microsoft.EntityFrameworkCore;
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
      Assert.Empty(await storageB.GetUnretainedCandidatesAsync(60, 100, CancellationToken.None));
      Assert.Null(await jobsB.ClaimAsync([CameraId], Lease, CancellationToken.None));
      Assert.False(await storageB.DeleteClipRecordAsync(clipUid, CancellationToken.None));

      // Node A still sees and removes its own clip and job.
      var candidates = await storageA.GetUnretainedCandidatesAsync(60, 100, CancellationToken.None);
      Assert.Equal([clipUid], candidates.Select(c => c.ClipUid));
      var claimed = await jobsA.ClaimAsync([CameraId], Lease, CancellationToken.None);
      Assert.NotNull(claimed);
      Assert.True(await storageA.DeleteClipRecordAsync(clipUid, CancellationToken.None));
      Assert.Empty(await storageA.GetUnretainedCandidatesAsync(60, 100, CancellationToken.None));
    }
    finally
    {
      await DropDatabaseAsync(baseBuilder, nameA);
      await DropDatabaseAsync(baseBuilder, nameB);
    }
  }

  private static PooledDbContextFactory<ClipsDbContext> Factory(NpgsqlDataSource source)
  {
    var options = new DbContextOptionsBuilder<ClipsDbContext>().UseNpgsql(source).Options;
    return new PooledDbContextFactory<ClipsDbContext>(options);
  }

  private static ClipStorage Storage(PooledDbContextFactory<ClipsDbContext> factory, NpgsqlDataSource source) =>
    new(factory, source, new CameraConfigCache(new UnknownCameraCfg()), null!, null!);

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
