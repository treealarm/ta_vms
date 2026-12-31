using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Vms.Cfg;
using VmsDb;
using VmsFs;
using FsOperationStatus = Vms.Fs.OperationStatus;

namespace VmsFs.Tests;

/// <summary>
/// A restored Node copy (read_only admission) with an expired unretained clip, low disk space, a
/// queued edge import and an ingest outbox record: neither writers nor cleaners touch anything
/// until the startup scan has completed and the local VmsCfg reports both admitted write access
/// and a valid applied configuration copy. An unavailable local RPC holds the same way. Once both
/// confirmations are present, ingestion and both cleanups resume.
/// </summary>
public sealed class NodeWriteAdmissionPostgresTests
{
  private static readonly string? Dsn = Environment.GetEnvironmentVariable("VMS_FS_TEST_DSN");
  private const string StreamName = "main";
  private const string ReadOnlyState = "read_only";
  private const string AdmittedState = "admitted";
  private const string AppliedStatus = "applied";
  private const string CorruptStatus = "corrupt";
  private const string CorruptDetail = "active configuration copy generation 1 is corrupt: hash mismatch";
  private const string ConfirmationDetail = "operator confirmation required";
  private const string ExpiredClipPrefix = "clip-expired-";
  private const string RetainedClipPrefix = "clip-retained-";
  private const string IngestClipPath = "import-segment.mp4";
  private const string OutboxLine = "{\"clip\":{\"file_path\":\"import-segment.mp4\"}}\n";
  private const string ClipExtension = ".mp4";
  private const string ClipCountByUidSql = "SELECT count(*) FROM clips WHERE clip_uid IN ($1, $2);";

  [PostgresFact]
  public async Task Restored_node_holds_cleaners_and_ingest_until_scan_and_admission_then_resumes()
  {
    await using var source = new NpgsqlDataSourceBuilder(Dsn!).Build();
    await using (var migrationSource = new NpgsqlDataSourceBuilder(Dsn!).Build())
    {
      await new VmsDbMigrator(migrationSource, "VmsFsTest", AppContext.BaseDirectory, "7743512879")
        .MigrateAsync();
    }
    var options = new DbContextOptionsBuilder<ClipsDbContext>().UseNpgsql(source).Options;
    var factory = new PooledDbContextFactory<ClipsDbContext>(options);
    var temp = Directory.CreateTempSubdirectory("ta-vms-write-admission-");
    var root = temp.FullName;
    var storageId = Guid.NewGuid().ToString();
    var expiredCameraId = Guid.NewGuid().ToString();
    var retainedCameraId = Guid.NewGuid().ToString();
    var ingestCameraId = Guid.NewGuid().ToString();
    var edgeCameraId = Guid.NewGuid().ToString();
    var expiredUid = Guid.NewGuid();
    var retainedUid = Guid.NewGuid();
    var expiredFile = $"{ExpiredClipPrefix}{expiredUid:N}{ClipExtension}";
    var retainedFile = $"{RetainedClipPrefix}{retainedUid:N}{ClipExtension}";
    var outboxPath = Path.Combine(root, StorageReconciliation.OutboxFileName);
    var now = DateTime.UtcNow;
    var closedBefore = now.AddHours(-2);
    try
    {
      await File.WriteAllTextAsync(Path.Combine(root, expiredFile), "expired");
      await File.WriteAllTextAsync(Path.Combine(root, retainedFile), "retained");
      await File.WriteAllTextAsync(outboxPath, OutboxLine);
      await using (var db = await factory.CreateDbContextAsync())
      {
        db.Clips.AddRange(
          NewClip(expiredUid, storageId, expiredCameraId, expiredFile, closedBefore, closedBefore.AddMinutes(1), retained: false),
          NewClip(retainedUid, storageId, retainedCameraId, retainedFile, closedBefore, closedBefore.AddMinutes(1), retained: true));
        await db.SaveChangesAsync();
      }
      var jobs = new EdgeImportJobStore(source);
      var edgeStart = now.AddHours(-3);
      await jobs.EnqueueAsync(
        edgeCameraId, StreamName, edgeStart, edgeStart.AddMinutes(1), null, CancellationToken.None);

      var cfg = new NodeWriteAdmissionTests.SwitchableCfg
      {
        AdmissionState = ReadOnlyState,
        AdmissionDetail = ConfirmationDetail,
        ApplyStatus = AppliedStatus,
      };
      var gate = new LocalNodeWriteGate(cfg, NullLogger.Instance, enabled: true);
      var storage = new Storage
      {
        StorageId = storageId,
        RootPath = root,
        ReservedBytes = ulong.MaxValue,
        Disabled = false,
      };
      var reconciliation = new StorageReconciliation(
        _ => Task.FromResult<IReadOnlyList<Storage>>([storage]),
        factory,
        NullLogger<StorageReconciliation>.Instance,
        gate,
        root);
      var activityLog = new FsActivityLog();
      var clips = new ClipStorage(factory, source, null!, null!, activityLog);
      var remover = new ClipRemover(clips, activityLog, NullLogger<ClipRemover>.Instance);
      var clipBackend = new ClipCleanerBackend(clips, remover, root, expiredCameraId, storageId);
      var clipCleaner = new ClipCleaner(clipBackend, NullLogger<ClipCleaner>.Instance, reconciliation);
      var spaceBackend = new SpaceCleanerBackend(clips, remover, storage);
      var spaceCleaner = new StorageSpaceCleaner(spaceBackend, NullLogger<StorageSpaceCleaner>.Instance, reconciliation);
      var fsService = new FsServiceImpl(
        clips, null!, null!, null!, activityLog, null!, null!, null!, null!, null!, null!, null!, null!,
        writeGate: gate);
      var scheduler = new EdgeImportScheduler(
        null!, jobs, null!, null!, NullLogger<EdgeImportScheduler>.Instance, gate);
      var ingestRequest = new Vms.Fs.IngestClipRequest
      {
        Clip = new Vms.Fs.Recording
        {
          CameraId = ingestCameraId,
          StreamName = StreamName,
          FilePath = IngestClipPath,
          StartTs = Timestamp.FromDateTime(now),
        },
        ForceRetained = true,
      };

      // The scan completes, but the restored Node is still read_only: both cleanups and ingestion
      // are held and the outbox/rows/files stay untouched.
      var report = await reconciliation.RunOnceAsync(CancellationToken.None);
      Assert.True(reconciliation.HasCompletedScan);
      Assert.True(report.HasAnomalies);
      Assert.False(await reconciliation.CanStartCleanupAsync(CancellationToken.None));
      await clipCleaner.CleanupAsync(CancellationToken.None);
      await spaceCleaner.CleanupAsync(CancellationToken.None);
      var blockedIngest = await fsService.IngestClip(ingestRequest, new TestCallContext());
      Assert.Equal(FsOperationStatus.Types.Status.RetryableFailure, blockedIngest.Status);
      Assert.Equal(0, clipBackend.CandidateCalls);
      Assert.Equal(0, spaceBackend.StorageCalls);
      await AssertArchiveUntouchedAsync(factory, source, expiredUid, retainedUid, expiredFile, retainedFile, root, outboxPath);
      await AssertEdgeJobQueuedAsync(source, edgeCameraId);
      Assert.True(await gate.CheckAsync(CancellationToken.None) is not null);

      // An unavailable local RPC is not an approval either.
      cfg.FailAdmission = true;
      Assert.False(await reconciliation.CanStartCleanupAsync(CancellationToken.None));
      await clipCleaner.CleanupAsync(CancellationToken.None);
      await spaceCleaner.CleanupAsync(CancellationToken.None);
      var unavailableIngest = await fsService.IngestClip(ingestRequest, new TestCallContext());
      Assert.Equal(FsOperationStatus.Types.Status.RetryableFailure, unavailableIngest.Status);
      await AssertArchiveUntouchedAsync(factory, source, expiredUid, retainedUid, expiredFile, retainedFile, root, outboxPath);
      await scheduler.SweepAsync(CancellationToken.None);
      await AssertEdgeJobQueuedAsync(source, edgeCameraId);

      // Admitted write access with a corrupt configuration copy is still a refusal.
      cfg.FailAdmission = false;
      cfg.AdmissionState = AdmittedState;
      cfg.AdmissionDetail = string.Empty;
      cfg.ApplyStatus = CorruptStatus;
      cfg.ApplyDetail = CorruptDetail;
      Assert.False(await reconciliation.CanStartCleanupAsync(CancellationToken.None));
      var corruptIngest = await fsService.IngestClip(ingestRequest, new TestCallContext());
      Assert.Equal(FsOperationStatus.Types.Status.RetryableFailure, corruptIngest.Status);
      await AssertArchiveUntouchedAsync(factory, source, expiredUid, retainedUid, expiredFile, retainedFile, root, outboxPath);

      // Both confirmations present: cleanups, ingestion and edge import resume.
      cfg.ApplyStatus = AppliedStatus;
      cfg.ApplyDetail = string.Empty;
      Assert.True(await reconciliation.CanStartCleanupAsync(CancellationToken.None));
      var resumedIngest = await fsService.IngestClip(ingestRequest, new TestCallContext());
      Assert.Equal(FsOperationStatus.Types.Status.Success, resumedIngest.Status);
      Assert.False(string.IsNullOrWhiteSpace(resumedIngest.ClipUid));
      Assert.Equal(1L, await CountAsync(source,
        "SELECT count(*) FROM clips WHERE file_path = $1;", IngestClipPath));
      await clipCleaner.CleanupAsync(CancellationToken.None);
      await spaceCleaner.CleanupAsync(CancellationToken.None);
      Assert.False(File.Exists(Path.Combine(root, expiredFile)));
      Assert.False(File.Exists(Path.Combine(root, retainedFile)));
      Assert.Equal(0L, await CountAsync(source,
        ClipCountByUidSql, expiredUid, retainedUid));
      Assert.True(clipBackend.CandidateCalls > 0);
      Assert.True(spaceBackend.StorageCalls > 0);
      var claimable = await jobs.ClaimAsync(
        [(edgeCameraId, StreamName)], TimeSpan.FromMinutes(1), CancellationToken.None);
      Assert.NotNull(claimable);
      Assert.Equal(edgeCameraId, claimable!.CameraId);
    }
    finally
    {
      await using (var cleanup = source.CreateCommand("""
        DELETE FROM clips WHERE camera_id = ANY($1::uuid[]);
        DELETE FROM edge_import_jobs WHERE camera_id = $2::uuid;
        """))
      {
        cleanup.Parameters.AddWithValue(new[]
        {
          Guid.Parse(expiredCameraId), Guid.Parse(retainedCameraId), Guid.Parse(ingestCameraId),
        });
        cleanup.Parameters.AddWithValue(Guid.Parse(edgeCameraId));
        try { await cleanup.ExecuteNonQueryAsync(); } catch { }
      }
      try { temp.Delete(recursive: true); } catch { }
    }
  }

  private static async Task AssertArchiveUntouchedAsync(
    IDbContextFactory<ClipsDbContext> factory,
    NpgsqlDataSource source,
    Guid expiredUid,
    Guid retainedUid,
    string expiredFile,
    string retainedFile,
    string root,
    string outboxPath)
  {
    Assert.True(File.Exists(Path.Combine(root, expiredFile)));
    Assert.True(File.Exists(Path.Combine(root, retainedFile)));
    Assert.Equal(OutboxLine, await File.ReadAllTextAsync(outboxPath));
    Assert.Equal(2L, await CountAsync(source,
      ClipCountByUidSql, expiredUid, retainedUid));
    await using var db = await factory.CreateDbContextAsync();
    Assert.Equal(2, await db.Clips.CountAsync(c => c.ClipUid == expiredUid || c.ClipUid == retainedUid));
  }

  private static async Task AssertEdgeJobQueuedAsync(NpgsqlDataSource source, string cameraId)
  {
    Assert.Equal("queued", await ScalarAsync<string>(source,
      "SELECT state FROM edge_import_jobs WHERE camera_id = $1::uuid;", Guid.Parse(cameraId)));
    Assert.Equal(0, await ScalarAsync<int>(source,
      "SELECT attempts FROM edge_import_jobs WHERE camera_id = $1::uuid;", Guid.Parse(cameraId)));
  }

  private static DbClip NewClip(
    Guid clipUid, string storageId, string cameraId, string filePath,
    DateTime start, DateTime end, bool retained) => new()
    {
      ClipUid = clipUid,
      FilePath = filePath,
      CameraId = cameraId,
      StreamName = StreamName,
      StorageId = storageId,
      StartTs = start,
      EndTs = end,
      SizeBytes = 0,
      Retained = retained,
      Origin = "live",
    };

  private static async Task<T> ScalarAsync<T>(NpgsqlDataSource source, string sql, params object[] args)
  {
    await using var cmd = source.CreateCommand(sql);
    foreach (var arg in args)
      cmd.Parameters.AddWithValue(arg);
    return (T)(await cmd.ExecuteScalarAsync())!;
  }

  private static Task<long> CountAsync(NpgsqlDataSource source, string sql, params object[] args) =>
    ScalarAsync<long>(source, sql, args);

  private sealed class ClipCleanerBackend(
    ClipStorage storage,
    ClipRemover remover,
    string rootPath,
    string cameraId,
    string storageId) : IClipCleanerBackend
  {
    public int CandidateCalls { get; private set; }

    public async Task<IReadOnlyList<ClipCleanupCandidate>> GetCandidatesAsync(
      int minOlderThanSeconds, ClipCleanupCursor? after, int batchSize, CancellationToken ct)
    {
      CandidateCalls++;
      return (await storage.GetUnretainedCandidatesAsync(minOlderThanSeconds, after, batchSize, ct))
        .Where(c => string.Equals(c.StorageId, storageId, StringComparison.Ordinal))
        .Select(c => new ClipCleanupCandidate(
          c.ClipUid, c.FilePath, c.CameraId, c.StreamName, c.StorageId, c.EndTs, c.StartTs))
        .ToList();
    }

    public Task<CameraConfig?> GetCameraConfigAsync(
      string camera, string streamName, CancellationToken ct) =>
      Task.FromResult<CameraConfig?>(camera == cameraId
        ? new CameraConfig(RecordingMode.RecordingContinuous, PreRecordSeconds: 0, PostRecordSeconds: 10)
        : null);

    public Task<IAsyncDisposable?> TryLockCameraAsync(string camera, CancellationToken ct) =>
      storage.TryAcquireCameraCleanupLockAsync(camera, ct);

    public Task<bool> HasActiveRetentionWindowAsync(string camera, CancellationToken ct) =>
      storage.HasActiveRetentionWindowAsync(camera, ct);

    public Task<bool> IsClipUnretainedAsync(Guid clipUid, CancellationToken ct) =>
      storage.IsClipUnretainedAsync(clipUid, ct);

    public string? GetStorageRootPath(string storage) =>
      string.Equals(storage, storageId, StringComparison.Ordinal) ? rootPath : null;

    public Task<bool> TryRemoveAsync(ClipCleanupCandidate clip, string basePath, CancellationToken ct) =>
      remover.TryRemoveAsync(
        clip.ClipUid, clip.CameraId, basePath, clip.FilePath, clip.EndTs, retained: false, ct,
        unretainedOnly: true);
  }

  private sealed class SpaceCleanerBackend(
    ClipStorage clips,
    ClipRemover remover,
    Storage storage) : ISpaceCleanerBackend
  {
    public int StorageCalls { get; private set; }

    public Task<IReadOnlyList<Storage>> GetStoragesAsync(CancellationToken ct)
    {
      StorageCalls++;
      return Task.FromResult<IReadOnlyList<Storage>>([storage]);
    }

    public bool TryGetFreeBytes(string rootPath, out ulong freeBytes)
    {
      freeBytes = 0;
      return true;
    }

    public Task<IAsyncDisposable?> TryLockStorageAsync(string storageId, CancellationToken ct) =>
      clips.TryAcquireStorageCleanupLockAsync(storageId, ct);

    public Task<List<ClipEvictionCandidate>> GetCandidatesAsync(
      string storageId, DateTime closedBefore, ClipEvictionCursor? after, int batchSize,
      CancellationToken ct) =>
      clips.GetSpaceEvictionCandidatesAsync(storageId, closedBefore, after, batchSize, ct);

    public Task<IAsyncDisposable?> TryLockCameraAsync(string cameraId, CancellationToken ct) =>
      clips.TryAcquireCameraCleanupLockAsync(cameraId, ct);

    public Task<bool> HasActiveRetentionWindowAsync(string cameraId, CancellationToken ct) =>
      clips.HasActiveRetentionWindowAsync(cameraId, ct);

    public Task<bool> RemoveClipAsync(
      Storage storageInfo, ClipEvictionCandidate clip, CancellationToken ct) =>
      remover.TryRemoveAsync(
        clip.ClipUid, clip.CameraId, storageInfo.RootPath, clip.FilePath, clip.EndTs,
        clip.Retained, ct);
  }

  private sealed class TestCallContext : ServerCallContext
  {
    protected override string MethodCore => "test";
    protected override string HostCore => "localhost";
    protected override string PeerCore => "peer";
    protected override DateTime DeadlineCore => DateTime.UtcNow.AddMinutes(1);
    protected override Metadata RequestHeadersCore => [];
    protected override CancellationToken CancellationTokenCore => CancellationToken.None;
    protected override Metadata ResponseTrailersCore => [];
    protected override Status StatusCore { get; set; }
    protected override WriteOptions? WriteOptionsCore { get; set; }
    protected override AuthContext AuthContextCore => null!;

    protected override ContextPropagationToken CreatePropagationTokenCore(
      ContextPropagationOptions? options) => throw new NotSupportedException();

    protected override Task WriteResponseHeadersAsyncCore(Metadata responseHeaders) =>
      Task.CompletedTask;
  }
}
