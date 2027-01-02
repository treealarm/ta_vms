using Vms.Cfg;
using VmsJournal;

namespace VmsSingleton.Reactions;

public sealed record LocalMapPart(
  string ObjectId, string SourceKind, string SourceId, string PartKind, string PartToken)
{
  public static string Identity(string sourceKind, string sourceId, string partKind, string partToken) =>
    $"{sourceKind}:{sourceId}/{partKind}/{partToken}";

  public string IdentityKey => Identity(SourceKind, SourceId, PartKind, PartToken);
}

/// <summary>
/// The compiled local rules and computed map part identities the Node's local handler evaluates
/// against. Both are read from the Node's local VmsCfg; the node never receives the map tree.
/// </summary>
public sealed record LocalRuleContext(
  IReadOnlyList<LocalReaction> Reactions,
  IReadOnlyDictionary<string, LocalMapPart> ByIdentity,
  IReadOnlyDictionary<string, LocalMapPart> ByObjectId)
{
  public static LocalRuleContext Empty { get; } = new(
    [], new Dictionary<string, LocalMapPart>(), new Dictionary<string, LocalMapPart>());

  public LocalMapPart? PartFor(
    string sourceKind, string sourceId, string partKind, string partToken) =>
    ByIdentity.GetValueOrDefault(LocalMapPart.Identity(sourceKind, sourceId, partKind, partToken));

  public string ObjectIdFor(
    string sourceKind, string sourceId, string partKind, string partToken) =>
    PartFor(sourceKind, sourceId, partKind, partToken)?.ObjectId
    ?? LocalMapPart.Identity(sourceKind, sourceId, partKind, partToken);
}

public interface ILocalRuleContextProvider
{
  Task<LocalRuleContext> GetAsync(CancellationToken ct);
}

public sealed class CfgLocalRuleContextProvider(CfgService.CfgServiceClient cfg)
  : ILocalRuleContextProvider
{
  private static readonly TimeSpan CallTimeout = TimeSpan.FromSeconds(5);

  public async Task<LocalRuleContext> GetAsync(CancellationToken ct)
  {
    var reactions = await cfg.GetNodeLocalReactionsAsync(
      new GetNodeLocalReactionsRequest(),
      deadline: DateTime.UtcNow.Add(CallTimeout), cancellationToken: ct);
    var partsReply = await cfg.GetNodeMapPartsAsync(
      new GetNodeMapPartsRequest(),
      deadline: DateTime.UtcNow.Add(CallTimeout), cancellationToken: ct);

    var compiled = LocalReactionsCodec.Deserialize(reactions.ReactionsJson);
    var parts = partsReply.Parts
      .Select(p => new LocalMapPart(p.ObjectId, p.SourceKind, p.SourceId, p.PartKind, p.PartToken))
      .ToList();
    return new LocalRuleContext(
      compiled,
      parts.ToDictionary(p => p.IdentityKey, StringComparer.Ordinal),
      parts.ToDictionary(p => p.ObjectId, StringComparer.Ordinal));
  }
}
