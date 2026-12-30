using Microsoft.EntityFrameworkCore;

namespace VmsCfg;

/// <summary>
/// Reads the declarative configuration generation for an addressable node server_id.
/// On the Site, migration 0019 appends one row per committed declaration change in the same
/// transaction as the declaration itself; the generation is the number of those rows for the node.
/// On a Node, the applied generation lives in node_config_state: the Site's trigger rows are
/// cleared by materialization, so the node's consumers read the generation actually applied here.
/// </summary>
public class NodeConfigGenerationStorage(
  IDbContextFactory<VmsCfgDbContext> dbFactory, DeploymentProfile? profile = null)
{
  private readonly IDbContextFactory<VmsCfgDbContext> _dbFactory = dbFactory;
  private readonly DeploymentProfile? _profile = profile;

  public async Task<ulong> GetGenerationAsync(string serverId, CancellationToken ct)
  {
    if (string.IsNullOrWhiteSpace(serverId))
      return 0;
    var trimmed = serverId.Trim();
    await using var db = await _dbFactory.CreateDbContextAsync(ct);
    if (_profile?.NodeProfile == true)
    {
      var state = await db.NodeConfigStates.AsNoTracking()
        .SingleOrDefaultAsync(s => s.Id == 1, ct);
      if (state is null
          || state.Status != NodeConfigApplyStatuses.Applied
          || !string.Equals(state.ActiveServerId, trimmed, StringComparison.Ordinal)
          || state.ActiveGeneration is null)
        return 0;
      return state.ActiveGeneration > 0 ? (ulong)state.ActiveGeneration : 0;
    }

    var generation = await db.NodeConfigGenerations.AsNoTracking()
      .Where(x => x.ServerId == trimmed)
      .LongCountAsync(ct);
    return generation > 0 ? (ulong)generation : 0;
  }

  /// <summary>Site desired generations for the deployment node list, one count per server id.</summary>
  public async Task<IReadOnlyDictionary<string, ulong>> GetGenerationsAsync(
    IReadOnlyCollection<string> serverIds, CancellationToken ct)
  {
    if (serverIds.Count == 0)
      return new Dictionary<string, ulong>(StringComparer.Ordinal);
    var ids = serverIds.Distinct(StringComparer.Ordinal).ToList();
    await using var db = await _dbFactory.CreateDbContextAsync(ct);
    if (_profile?.NodeProfile == true)
    {
      var state = await db.NodeConfigStates.AsNoTracking()
        .SingleOrDefaultAsync(s => s.Id == 1, ct);
      if (state is null
          || state.Status != NodeConfigApplyStatuses.Applied
          || state.ActiveServerId is null
          || !ids.Contains(state.ActiveServerId, StringComparer.Ordinal)
          || state.ActiveGeneration is null)
        return new Dictionary<string, ulong>(StringComparer.Ordinal);
      return new Dictionary<string, ulong>(StringComparer.Ordinal)
      {
        [state.ActiveServerId] = state.ActiveGeneration > 0 ? (ulong)state.ActiveGeneration : 0,
      };
    }

    var rows = await db.NodeConfigGenerations.AsNoTracking()
      .Where(x => ids.Contains(x.ServerId))
      .GroupBy(x => x.ServerId)
      .Select(g => new { ServerId = g.Key, Count = g.LongCount() })
      .ToListAsync(ct);
    return rows.ToDictionary(
      r => r.ServerId,
      r => r.Count > 0 ? (ulong)r.Count : 0,
      StringComparer.Ordinal);
  }
}
