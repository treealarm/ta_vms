using Microsoft.EntityFrameworkCore;

namespace VmsAnalytics;

// Ring-style cleanup for detection rows and their crop files on the storage volumes: everything
// older than ANALYTICS_CROP_RETENTION_DAYS goes, and if the crops still exceed
// ANALYTICS_CROP_MAX_BYTES the oldest are deleted until under the cap. Both variables are
// genuinely optional tunables (defaults documented below) — not required env vars.
//
// Scoped to the rows written by this node (server_id = OWN_SERVER_ID): the files live on this
// node's disk, and another node's rows must not be deleted here.
public sealed class CropJanitor : BackgroundService
{
  private static readonly TimeSpan SweepInterval = TimeSpan.FromMinutes(10);

  private readonly IDbContextFactory<AnalyticsDbContext> _dbFactory;
  private readonly IStorageRootResolver _storageResolver;
  private readonly ICropFileCleanup _cropFiles;
  private readonly ILogger<CropJanitor> _logger;
  private readonly int _retentionDays;
  private readonly long _maxBytes;
  private readonly string _ownServerId;

  public CropJanitor(
    IDbContextFactory<AnalyticsDbContext> dbFactory,
    IStorageRootResolver storageResolver,
    AnalyticsNode node,
    ILogger<CropJanitor> logger)
    : this(
      dbFactory,
      storageResolver,
      logger,
      node,
      // Default 7 days when unset.
      OptionalInt("ANALYTICS_CROP_RETENTION_DAYS", 7),
      // Default 1 GiB when unset.
      OptionalLong("ANALYTICS_CROP_MAX_BYTES", 1024L * 1024 * 1024),
      new CropFileCleanup())
  {
  }

  internal CropJanitor(
    IDbContextFactory<AnalyticsDbContext> dbFactory,
    IStorageRootResolver storageResolver,
    ILogger<CropJanitor> logger,
    AnalyticsNode node,
    int retentionDays,
    long maxBytes,
    ICropFileCleanup? cropFiles = null)
  {
    _dbFactory = dbFactory;
    _storageResolver = storageResolver;
    _cropFiles = cropFiles ?? new CropFileCleanup();
    _logger = logger;
    _retentionDays = retentionDays;
    _maxBytes = maxBytes;
    _ownServerId = node.OwnServerId;
  }

  protected override async Task ExecuteAsync(CancellationToken stoppingToken)
  {
    while (!stoppingToken.IsCancellationRequested)
    {
      try
      {
        await SweepAsync(stoppingToken);
      }
      catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
      {
        break;
      }
      catch (Exception ex)
      {
        _logger.LogWarning(ex, "CropJanitor sweep failed");
      }
      await Task.Delay(SweepInterval, stoppingToken);
    }
  }

  internal async Task SweepAsync(CancellationToken ct)
  {
    await using var db = await _dbFactory.CreateDbContextAsync(ct);

    var deletedFiles = 0;
    long freedBytes = 0;

    // 1. Age limit: rows (and their crop files) older than the retention window. A row whose
    // crop file can't currently be resolved (VmsCfg down, storage list unavailable) or whose file
    // could not be deleted is kept for the next sweep — deleting it now would orphan the file on
    // disk with nothing left to reference (and thus clean) it.
    var cutoff = DateTime.UtcNow.AddDays(-_retentionDays);
    var expired = await db.Detections
      .Where(d => d.ServerId == _ownServerId && d.DetectedAt < cutoff)
      .ToListAsync(ct);
    var roots = new Dictionary<string, string?>(StringComparer.Ordinal);
    var removable = new List<long>();
    foreach (var row in expired)
    {
      var outcome = await _cropFiles.TryDeleteAsync(
        row.Id, row.StorageId, row.CropPath,
        _storageResolver, _logger, "CropJanitor", ct, roots);
      if (!outcome.Success)
        continue;

      freedBytes += outcome.FreedBytes;
      if (outcome.Deleted) deletedFiles++;
      removable.Add(row.Id);
    }
    await DetectionRowCleanup.DeleteAsync(db, removable, _logger, "CropJanitor", ct);

    // 2. Size ring: sum crop file sizes newest-first; everything past the cap is deleted
    // oldest-first (only the crop file — the detection row keeps its metadata). A failed delete
    // leaves the row's storage fields intact so the next sweep can retry the same path.
    var withCrops = await db.Detections
      .Where(d => d.ServerId == _ownServerId && d.CropPath != null)
      .OrderByDescending(d => d.DetectedAt)
      .ToListAsync(ct);

    long total = 0;
    roots.Clear();
    foreach (var row in withCrops)
    {
      var root = await _cropFiles.ResolveRootAsync(
        row.Id, row.StorageId, _storageResolver, _logger, "CropJanitor", ct, roots);
      if (root is null)
        continue;

      var path = Path.Combine(root, row.CropPath!);
      total += _cropFiles.SizeOrZero(path);
      if (total <= _maxBytes)
        continue;

      var outcome = _cropFiles.DeletePath(row.Id, path, _logger, "CropJanitor");
      if (!outcome.Success)
        continue;

      freedBytes += outcome.FreedBytes;
      if (outcome.Deleted) deletedFiles++;
      row.StorageId = null;
      row.CropPath = null;
    }
    try
    {
      await db.SaveChangesAsync(ct);
    }
    catch (DbUpdateConcurrencyException ex)
    {
      _logger.LogWarning(
        ex, "CropJanitor: detection rows changed concurrently; the rest is retried next sweep");
      db.ChangeTracker.Clear();
    }

    if (deletedFiles > 0)
      _logger.LogInformation("CropJanitor: deleted {Files} crop files, freed {Mb:F1} MB (expired rows: {Rows})",
        deletedFiles, freedBytes / 1024.0 / 1024.0, expired.Count);
  }

  private static int OptionalInt(string name, int fallback) =>
    int.TryParse(Environment.GetEnvironmentVariable(name), out var v) ? v : fallback;

  private static long OptionalLong(string name, long fallback) =>
    long.TryParse(Environment.GetEnvironmentVariable(name), out var v) ? v : fallback;
}
