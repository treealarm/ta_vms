using Microsoft.EntityFrameworkCore;

namespace VmsAnalytics;

/// <summary>
/// Removes stale object sessions and abandoned partial detection deliveries in bounded batches.
/// A partial delivery older than a day whose crop file (or temporary sibling) cannot be removed
/// keeps its row for the next pass, so no orphaned file is left behind by cleanup itself.
/// </summary>
public sealed class AnalyticsOperationCleanup : BackgroundService
{
  internal const int BatchSize = 5000;
  private const string Caller = "AnalyticsOperationCleanup";
  private static readonly TimeSpan SweepInterval = TimeSpan.FromMinutes(1);
  private static readonly TimeSpan AbandonedDeliveryAge = TimeSpan.FromHours(24);

  private readonly IDbContextFactory<AnalyticsDbContext> _dbFactory;
  private readonly ObjectSessionPolicy _policy;
  private readonly IStorageRootResolver _storageResolver;
  private readonly ICropFileCleanup _cropFiles;
  private readonly ILogger<AnalyticsOperationCleanup> _logger;
  private readonly Func<DateTime> _utcNow;
  private readonly string _ownServerId;

  public AnalyticsOperationCleanup(
    IDbContextFactory<AnalyticsDbContext> dbFactory,
    ObjectSessionPolicy policy,
    IStorageRootResolver storageResolver,
    ICropFileCleanup cropFiles,
    AnalyticsNode node,
    ILogger<AnalyticsOperationCleanup> logger)
    : this(dbFactory, policy, storageResolver, cropFiles, node, logger, () => DateTime.UtcNow)
  {
  }

  internal AnalyticsOperationCleanup(
    IDbContextFactory<AnalyticsDbContext> dbFactory,
    ObjectSessionPolicy policy,
    IStorageRootResolver storageResolver,
    ICropFileCleanup cropFiles,
    AnalyticsNode node,
    ILogger<AnalyticsOperationCleanup> logger,
    Func<DateTime> utcNow)
  {
    _dbFactory = dbFactory;
    _policy = policy;
    _storageResolver = storageResolver;
    _cropFiles = cropFiles;
    _logger = logger;
    _utcNow = utcNow;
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
        _logger.LogWarning(ex, "AnalyticsOperationCleanup sweep failed");
      }

      try
      {
        await Task.Delay(SweepInterval, stoppingToken);
      }
      catch (OperationCanceledException)
      {
        break;
      }
    }
  }

  internal async Task SweepAsync(CancellationToken ct)
  {
    var now = await CurrentTimeAsync(ct);
    var sessionCutoff = now - (_policy.StaleWindow + _policy.Gap);
    await DeleteStaleSessionsAsync(sessionCutoff, ct);
    await DeleteAbandonedDeliveriesAsync(now - AbandonedDeliveryAge, ct);
  }

  private async Task<DateTime> CurrentTimeAsync(CancellationToken ct)
  {
    await using var db = await _dbFactory.CreateDbContextAsync(ct);
    if (!db.Database.IsRelational())
      return DetectionDeliveryKey.CanonicalUtc(_utcNow());

    var dbNow = await db.Database
      .SqlQueryRaw<DateTime>("SELECT now() AS \"Value\"")
      .SingleAsync(ct);
    return DetectionDeliveryKey.CanonicalUtc(dbNow);
  }

  private async Task DeleteStaleSessionsAsync(DateTime cutoff, CancellationToken ct)
  {
    while (!ct.IsCancellationRequested)
    {
      await using var db = await _dbFactory.CreateDbContextAsync(ct);
      var rows = await db.ObjectSessions
        .Where(s => s.LastSeen < cutoff)
        .OrderBy(s => s.LastSeen)
        .Take(BatchSize)
        .ToListAsync(ct);
      if (rows.Count == 0)
        break;

      db.ObjectSessions.RemoveRange(rows);
      await db.SaveChangesAsync(ct);
      if (rows.Count < BatchSize)
        break;
    }
  }

  private async Task DeleteAbandonedDeliveriesAsync(DateTime cutoff, CancellationToken ct)
  {
    while (!ct.IsCancellationRequested)
    {
      await using var db = await _dbFactory.CreateDbContextAsync(ct);
      // Only deliveries initialized by this node: their crop files are on this node's disk.
      var rows = await db.DetectionDeliveries
        .Where(d => d.DetectionId == null && d.DetectedAt < cutoff && d.ServerId == _ownServerId)
        .OrderBy(d => d.DetectedAt)
        .Take(BatchSize)
        .ToListAsync(ct);
      if (rows.Count == 0)
        break;

      var roots = new Dictionary<string, string?>(StringComparer.Ordinal);
      var removable = new List<DbDetectionDelivery>(rows.Count);
      foreach (var row in rows)
      {
        if (await CanRemoveFilesAsync(row, roots, ct))
          removable.Add(row);
      }

      if (removable.Count > 0)
      {
        db.DetectionDeliveries.RemoveRange(removable);
        await db.SaveChangesAsync(ct);
      }

      if (rows.Count < BatchSize || removable.Count == 0)
        break;
    }
  }

  private async Task<bool> CanRemoveFilesAsync(
    DbDetectionDelivery row,
    Dictionary<string, string?> roots,
    CancellationToken ct)
  {
    if (row.CropPath is null)
      return true;

    var rowId = row.DetectionId ?? 0;
    var root = await _cropFiles.ResolveRootAsync(
      rowId, row.StorageId, _storageResolver, _logger, Caller, ct, roots);
    if (root is null)
      return false;

    var finalPath = Path.Combine(root, row.CropPath);
    var tmpOutcome = _cropFiles.DeletePath(rowId, finalPath + ".tmp", _logger, Caller);
    if (!tmpOutcome.Success)
      return false;

    var finalOutcome = _cropFiles.DeletePath(rowId, finalPath, _logger, Caller);
    return finalOutcome.Success;
  }
}
