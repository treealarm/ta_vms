using Grpc.Core;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Vms.Cfg;

namespace VmsFs;

public sealed record StorageVolumeState(
  string StorageId, string RootPath, bool Exists, bool Writable, string Error);

public sealed record MissingClipFile(Guid ClipUid, string FilePath, string? StorageId);

public sealed record UnindexedStorageFile(string StorageId, string FilePath, long SizeBytes);

public sealed record UnclosedSegment(Guid ClipUid, string FilePath, DateTime StartTs);

/// <summary>The video_srv -> VmsFs ingest retry tails found at the Node storage base at startup.</summary>
public sealed record OutboxTail(
  string BasePath, string OutboxPath, int PendingRecords, long Bytes, int PermanentFailures);

public sealed record StorageReconciliationReport(
  DateTime CompletedAtUtc,
  IReadOnlyList<StorageVolumeState> Volumes,
  IReadOnlyList<MissingClipFile> MissingFiles,
  IReadOnlyList<UnindexedStorageFile> UnindexedFiles,
  IReadOnlyList<UnclosedSegment> UnclosedSegments,
  IReadOnlyList<OutboxTail> OutboxTails)
{
  public bool HasMissingVolumes => Volumes.Any(v => !v.Exists);

  public bool HasAnomalies =>
    HasMissingVolumes || MissingFiles.Count > 0 || UnindexedFiles.Count > 0 ||
    UnclosedSegments.Count > 0 || OutboxTails.Any(t => t.PendingRecords > 0 || t.PermanentFailures > 0);
}

/// <summary>
/// Startup check of the archive against the disks (plan 47d §3): unindexed clip files,
/// unclosed segments left by a killed writer, missing volumes/files and the ingest outbox tail.
/// Cleaners must not delete anything until this scan has completed; an anomaly is reported to the
/// operator instead of being silently deleted or invented into the index. Also used by restore
/// verification, which runs with stopped writers before any cleanup is allowed.
/// </summary>
public sealed class StorageReconciliation : IHostedService
{
  public const string OutboxFileName = ".fs_ingest_outbox.jsonl";
  public const string PermanentFailuresFileName = ".fs_ingest_permanent_failures.jsonl";
  private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(5);
  private static readonly TimeSpan CleanupBlockedWarnInterval = TimeSpan.FromMinutes(1);

  private readonly Func<CancellationToken, Task<IReadOnlyList<Storage>>> _storageProvider;
  private readonly IDbContextFactory<ClipsDbContext> _dbFactory;
  private readonly ILogger<StorageReconciliation> _logger;
  private readonly INodeWriteGate? _writeGate;
  private readonly string? _storageBasePath;
  private readonly CancellationTokenSource _cts = new();
  private volatile StorageReconciliationReport? _report;
  private int _warnedBlocked;
  private readonly Lock _blockedWarnGate = new();
  private DateTime _lastBlockedWarnAt = DateTime.MinValue;

  public StorageReconciliation(
    StorageListCache storageListCache,
    IDbContextFactory<ClipsDbContext> dbFactory,
    ILogger<StorageReconciliation> logger,
    INodeWriteGate? writeGate = null)
    : this(ct => storageListCache.GetAsync(ct), dbFactory, logger, writeGate,
      Environment.GetEnvironmentVariable("VMS_STORAGE_BASE_PATH"))
  {
  }

  internal StorageReconciliation(
    Func<CancellationToken, Task<IReadOnlyList<Storage>>> storageProvider,
    IDbContextFactory<ClipsDbContext> dbFactory,
    ILogger<StorageReconciliation> logger,
    INodeWriteGate? writeGate = null,
    string? storageBasePath = null)
  {
    _storageProvider = storageProvider;
    _dbFactory = dbFactory;
    _logger = logger;
    _writeGate = writeGate;
    _storageBasePath = string.IsNullOrWhiteSpace(storageBasePath) ? null : storageBasePath;
  }

  /// <summary>True only after a complete startup scan succeeded; cleanup is blocked before that.</summary>
  public bool HasCompletedScan => _report is not null;

  public StorageReconciliationReport? Report => _report;

  /// <summary>
  /// Cleaning is allowed only after the startup scan completed and the Node's local VmsCfg
  /// confirmed both an admitted write admission and a valid applied configuration copy. A refused
  /// or unavailable check holds the pass; the next cleanup interval retries it.
  /// </summary>
  public async Task<bool> CanStartCleanupAsync(CancellationToken ct)
  {
    if (_report is null)
    {
      if (Interlocked.Exchange(ref _warnedBlocked, 1) == 0)
        _logger.LogWarning(
          "VmsFs: archive cleanup is held until the startup storage reconciliation completes");
      return false;
    }
    if (_writeGate is null)
      return true;
    var blocked = await _writeGate.CheckAsync(ct);
    if (blocked is null)
      return true;
    WarnBlocked(blocked);
    return false;
  }

  private void WarnBlocked(string reason)
  {
    lock (_blockedWarnGate)
    {
      var now = DateTime.UtcNow;
      if (now - _lastBlockedWarnAt >= CleanupBlockedWarnInterval)
      {
        _lastBlockedWarnAt = now;
        _logger.LogWarning("VmsFs: archive cleanup is held: {Reason}", reason);
      }
    }
  }

  public Task StartAsync(CancellationToken cancellationToken)
  {
    _ = Task.Run(() => RunStartupAsync(_cts.Token), CancellationToken.None);
    return Task.CompletedTask;
  }

  public Task StopAsync(CancellationToken cancellationToken)
  {
    _cts.Cancel();
    return Task.CompletedTask;
  }

  private async Task RunStartupAsync(CancellationToken ct)
  {
    while (!ct.IsCancellationRequested)
    {
      try
      {
        await RunOnceAsync(ct);
        return;
      }
      catch (OperationCanceledException) when (ct.IsCancellationRequested)
      {
        return;
      }
      catch (Exception ex) when (ex is RpcException or NpgsqlException or IOException or UnauthorizedAccessException or InvalidOperationException)
      {
        _logger.LogWarning(
          "VmsFs: startup storage reconciliation will retry: {Error}", ex.Message);
      }
      try
      {
        await Task.Delay(RetryDelay, ct);
      }
      catch (OperationCanceledException)
      {
        return;
      }
    }
  }

  internal async Task<StorageReconciliationReport> RunOnceAsync(CancellationToken ct)
  {
    var storages = await _storageProvider(ct);
    await using var db = await _dbFactory.CreateDbContextAsync(ct);
    var clips = await db.Clips.AsNoTracking()
      .Select(c => new { c.ClipUid, c.FilePath, c.StorageId, c.StartTs, c.EndTs })
      .ToListAsync(ct);

    var outboxTails = new List<OutboxTail>();
    if (_storageBasePath is null)
    {
      _logger.LogWarning(
        "VmsFs: VMS_STORAGE_BASE_PATH is not configured; ingest retry tails were not inspected");
    }
    else
    {
      var basePath = Path.GetFullPath(_storageBasePath);
      if (!Directory.Exists(basePath))
      {
        _logger.LogWarning(
          "VmsFs: storage base '{BasePath}' is unavailable; ingest retry tails were not inspected",
          basePath);
      }
      else
      {
        var outbox = Path.Combine(basePath, OutboxFileName);
        var permanent = Path.Combine(basePath, PermanentFailuresFileName);
        if (File.Exists(outbox) || File.Exists(permanent))
        {
          var pending = CountNonEmptyLines(outbox, out var bytes);
          var permanentCount = CountNonEmptyLines(permanent, out _);
          var tail = new OutboxTail(basePath, outbox, pending, bytes, permanentCount);
          outboxTails.Add(tail);
          if (tail.PendingRecords > 0)
            _logger.LogWarning(
              "VmsFs: storage base '{BasePath}' has {Count} pending ingest retry record(s) in '{File}'",
              basePath, tail.PendingRecords, outbox);
        }
      }
    }

    var volumes = new List<StorageVolumeState>();
    var unindexed = new List<UnindexedStorageFile>();
    var roots = new Dictionary<string, Storage>(StringComparer.Ordinal);
    foreach (var storage in storages.OrderBy(s => s.StorageId, StringComparer.Ordinal))
    {
      var root = storage.RootPath ?? string.Empty;
      var exists = root.Length > 0 && Directory.Exists(root);
      var writable = exists && WritableDirectoryBrowser.CanWrite(root);
      var error = root.Length == 0 ? "storage has no root path"
        : !exists ? "storage root path is missing or not mounted"
        : !writable ? "storage root path is not writable"
        : string.Empty;
      volumes.Add(new StorageVolumeState(storage.StorageId, root, exists, writable, error));
      if (exists)
        roots[storage.StorageId] = storage;
      else if (root.Length > 0)
        _logger.LogWarning(
          "VmsFs: storage '{StorageId}' root '{Root}' is unavailable ({Error})",
          storage.StorageId, root, error);
    }

    var indexed = clips
      .Where(c => !string.IsNullOrEmpty(c.StorageId))
      .Select(c => (StorageId: c.StorageId!, Relative: NormalizeRelative(c.FilePath)))
      .ToHashSet();
    foreach (var (storageId, storage) in roots)
    {
      var root = Path.GetFullPath(storage.RootPath);
      foreach (var file in EnumerateClipFiles(root))
      {
        var relative = NormalizeRelative(Path.GetRelativePath(root, file));
        if (indexed.Contains((storageId, relative))) continue;
        long size;
        try { size = new FileInfo(file).Length; }
        catch (IOException) { size = -1; }
        catch (UnauthorizedAccessException) { size = -1; }
        unindexed.Add(new UnindexedStorageFile(storageId, relative, size));
      }
    }

    var missing = new List<MissingClipFile>();
    var unclosed = new List<UnclosedSegment>();
    foreach (var clip in clips.OrderBy(c => c.StartTs).ThenBy(c => c.ClipUid))
    {
      if (clip.EndTs is null)
        unclosed.Add(new UnclosedSegment(clip.ClipUid, clip.FilePath, clip.StartTs));
      if (string.IsNullOrEmpty(clip.StorageId))
      {
        missing.Add(new MissingClipFile(clip.ClipUid, clip.FilePath, clip.StorageId));
        continue;
      }
      if (!roots.TryGetValue(clip.StorageId, out var storage))
      {
        // The volume is already reported as missing/unavailable; a file cannot be inspected
        // without its root, and listing every clip on an offline disk would bury the cause.
        continue;
      }
      var full = Path.Combine(Path.GetFullPath(storage.RootPath),
        NormalizeRelative(clip.FilePath).Replace('/', Path.DirectorySeparatorChar));
      if (!File.Exists(full))
        missing.Add(new MissingClipFile(clip.ClipUid, clip.FilePath, clip.StorageId));
    }

    var report = new StorageReconciliationReport(
      DateTime.UtcNow, volumes, missing, unindexed, unclosed, outboxTails);
    _report = report;
    if (report.HasAnomalies)
    {
      _logger.LogWarning(
        "VmsFs: startup storage reconciliation finished with anomalies: " +
        "missingVolumes={MissingVolumes}, missingFiles={MissingFiles}, " +
        "unindexedFiles={UnindexedFiles}, unclosedSegments={UnclosedSegments}, outboxPending={OutboxPending}",
        volumes.Count(v => !v.Exists), missing.Count, unindexed.Count, unclosed.Count,
        outboxTails.Sum(t => t.PendingRecords));
    }
    else
    {
      _logger.LogInformation(
        "VmsFs: startup storage reconciliation completed: volumes={Volumes}, clips={Clips}",
        volumes.Count, clips.Count);
    }
    return report;
  }

  private static IEnumerable<string> EnumerateClipFiles(string root)
  {
    if (!Directory.Exists(root)) yield break;
    var options = new EnumerationOptions
    {
      RecurseSubdirectories = true,
      IgnoreInaccessible = true,
      AttributesToSkip = FileAttributes.System,
    };
    foreach (var file in Directory.EnumerateFiles(root, "*", options)
               .OrderBy(f => f, StringComparer.Ordinal))
    {
      if (string.Equals(Path.GetExtension(file), ".mp4", StringComparison.OrdinalIgnoreCase))
        yield return file;
    }
  }

  private static int CountNonEmptyLines(string path, out long bytes)
  {
    bytes = 0;
    if (!File.Exists(path)) return 0;
    try
    {
      var info = new FileInfo(path);
      bytes = info.Length;
      var count = 0;
      using var reader = new StreamReader(path);
      while (reader.ReadLine() is { } line)
      {
        if (!string.IsNullOrWhiteSpace(line)) count++;
      }
      return count;
    }
    catch (IOException)
    {
      return 0;
    }
    catch (UnauthorizedAccessException)
    {
      return 0;
    }
  }

  private static string NormalizeRelative(string path) =>
    path.Replace('\\', '/').TrimStart('/');
}
