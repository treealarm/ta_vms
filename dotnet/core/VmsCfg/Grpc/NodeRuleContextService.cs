using Microsoft.EntityFrameworkCore;

namespace VmsCfg;

/// <summary>
/// Local VmsCfg read side of the Node's rule context (plan 47e §3.2): the compiled local
/// reactions and the map's computed device part identities materialized from the applied
/// artifact. The Node's VmsSingleton reads them over gRPC; nothing here touches the map database.
/// </summary>
public sealed class NodeRuleContextService(IDbContextFactory<VmsCfgDbContext> dbFactory)
{
  public async Task<string> GetLocalReactionsJsonAsync(CancellationToken ct)
  {
    await using var db = await dbFactory.CreateDbContextAsync(ct);
    var row = await db.NodeLocalReactionStates.AsNoTracking()
      .SingleOrDefaultAsync(s => s.Id == 1, ct);
    return row?.Reactions ?? "[]";
  }

  public async Task<IReadOnlyList<LocalMapPart>> GetMapPartsAsync(CancellationToken ct)
  {
    await using var db = await dbFactory.CreateDbContextAsync(ct);
    var rows = await db.NodeMapParts.AsNoTracking()
      .OrderBy(p => p.ObjectId)
      .ToListAsync(ct);
    return rows.Select(p => new LocalMapPart(
      p.ObjectId, p.SourceKind, p.SourceId, p.PartKind, p.PartToken)).ToList();
  }
}

public sealed record LocalMapPart(
  string ObjectId,
  string SourceKind,
  string SourceId,
  string PartKind,
  string PartToken);
