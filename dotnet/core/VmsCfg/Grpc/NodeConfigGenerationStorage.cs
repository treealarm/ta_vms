using Microsoft.EntityFrameworkCore;

namespace VmsCfg;

/// <summary>
/// Reads the Site's declarative configuration generation for an addressable node server_id.
/// Migration 0019 appends one row per committed declaration change in the same transaction as
/// the declaration itself; the generation is the number of those rows for the node.
/// </summary>
public class NodeConfigGenerationStorage(IDbContextFactory<VmsCfgDbContext> dbFactory)
{
  private readonly IDbContextFactory<VmsCfgDbContext> _dbFactory = dbFactory;

  public async Task<ulong> GetGenerationAsync(string serverId, CancellationToken ct)
  {
    if (string.IsNullOrWhiteSpace(serverId))
      return 0;
    await using var db = await _dbFactory.CreateDbContextAsync(ct);
    var generation = await db.NodeConfigGenerations.AsNoTracking()
      .Where(x => x.ServerId == serverId.Trim())
      .LongCountAsync(ct);
    return generation > 0 ? (ulong)generation : 0;
  }
}
