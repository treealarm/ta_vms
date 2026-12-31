using Microsoft.EntityFrameworkCore;

namespace VmsCfg;

/// <summary>
/// Periodically compares active nodes' current map slice revisions through the configured map
/// source and saves changed references (each save raises the node generation in the same
/// transaction). This catches a missed map-config signal; artifact issuance also compares the
/// revision before every build. Without a map source (until plan 47e connects the real VmsMap
/// assembly) it does nothing.
/// </summary>
public sealed class NodeMapSliceRefreshService : BackgroundService
{
  public static readonly TimeSpan DefaultInterval = TimeSpan.FromSeconds(60);

  private readonly NodeConfigArtifactService _artifacts;
  private readonly IDbContextFactory<VmsCfgDbContext> _dbFactory;
  private readonly ILogger<NodeMapSliceRefreshService> _logger;
  private readonly TimeSpan _interval;

  public NodeMapSliceRefreshService(
    NodeConfigArtifactService artifacts,
    IDbContextFactory<VmsCfgDbContext> dbFactory,
    ILogger<NodeMapSliceRefreshService> logger)
    : this(artifacts, dbFactory, logger, DefaultInterval)
  {
  }

  internal NodeMapSliceRefreshService(
    NodeConfigArtifactService artifacts,
    IDbContextFactory<VmsCfgDbContext> dbFactory,
    ILogger<NodeMapSliceRefreshService> logger,
    TimeSpan interval)
  {
    _artifacts = artifacts;
    _dbFactory = dbFactory;
    _logger = logger;
    _interval = interval;
  }

  protected override async Task ExecuteAsync(CancellationToken stoppingToken)
  {
    if (!_artifacts.HasMapSource)
      return;
    while (!stoppingToken.IsCancellationRequested)
    {
      try
      {
        await RefreshOnceAsync(stoppingToken);
      }
      catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
      {
        break;
      }
      catch (Exception ex)
      {
        _logger.LogWarning(ex, "Periodic node map slice revision check failed");
      }

      try
      {
        await Task.Delay(_interval, stoppingToken);
      }
      catch (OperationCanceledException)
      {
        break;
      }
    }
  }

  public async Task<int> RefreshOnceAsync(CancellationToken ct)
  {
    if (!_artifacts.HasMapSource)
      return 0;
    await using var db = await _dbFactory.CreateDbContextAsync(ct);
    var nodes = await db.MediaServerNodes.AsNoTracking()
      .Where(n => n.Active)
      .OrderBy(n => n.ServerId)
      .Select(n => n.ServerId)
      .ToListAsync(ct);
    var changed = 0;
    foreach (var node in nodes)
    {
      try
      {
        if (await _artifacts.RefreshMapSliceReferenceAsync(node, ct))
          changed++;
      }
      catch (OperationCanceledException) when (ct.IsCancellationRequested)
      {
        throw;
      }
      catch (Exception ex)
      {
        _logger.LogWarning(ex, "Refreshing map slice reference for node '{ServerId}' failed", node);
      }
    }
    return changed;
  }
}
