using VmsBacnet.Bacnet;

namespace VmsBacnet;

/// <summary>One zone's fire condition change derived from a panel snapshot (plan 47e §3.1).</summary>
public sealed record ZoneTransition(string Token, string? From, string To);

/// <summary>What one accepted snapshot changes, and the stable state after it.</summary>
public sealed record ZoneTransitionPlan(
  IReadOnlyList<ZoneTransition> Transitions,
  IReadOnlyDictionary<string, string> Stable);

/// <summary>
/// Derives fire transitions from BACnet's snapshots before folding them into the stable previous
/// state (plan 47e §3.1). The rules are the fire translator's own: `NORM`, `FIRE_ALARM`,
/// `FIRE_PREALARM` and `FIRE_FAULT` are the vocabulary; an unknown state leaves the previous
/// condition untouched; a zone the manifest no longer reports keeps its previous condition (only
/// the panel's NORM clears a fire latch); a first NORM observation is not a transition, while a
/// first fire state is.
/// </summary>
public sealed class PanelZoneTransitions
{
  private readonly Dictionary<(string DeviceId, string Generation, ulong Revision),
    Dictionary<string, string>> _stable = [];

  public ZoneTransitionPlan Plan(
    (string DeviceId, string Generation, ulong Revision) panel,
    IReadOnlyList<ZoneReading> zones)
  {
    _stable.TryGetValue(panel, out var previous);
    previous ??= new Dictionary<string, string>(StringComparer.Ordinal);
    var next = new Dictionary<string, string>(previous, StringComparer.Ordinal);
    var transitions = new List<ZoneTransition>();

    foreach (var zone in zones
               .GroupBy(z => z.Token, StringComparer.Ordinal)
               .Select(group => group.Last()))
    {
      // Unknown or absent zones are not an observation of the condition: the stable previous
      // value stays, so a later known value is compared against what was last really reported.
      if (!zone.Present || !FireStates.IsKnown(zone.State))
        continue;

      previous.TryGetValue(zone.Token, out var before);
      if (string.Equals(before, zone.State, StringComparison.Ordinal))
        continue;

      next[zone.Token] = zone.State!;
      if (before is null && string.Equals(zone.State, FireStates.Norm, StringComparison.Ordinal))
        continue;
      transitions.Add(new ZoneTransition(zone.Token, before, zone.State!));
    }

    return new ZoneTransitionPlan(transitions, next);
  }

  public void Commit(
    (string DeviceId, string Generation, ulong Revision) panel,
    IReadOnlyDictionary<string, string> stable) =>
    _stable[panel] = new Dictionary<string, string>(stable, StringComparer.Ordinal);

  public void Prune(IEnumerable<(string DeviceId, string Generation, ulong Revision)> panels)
  {
    var current = panels.ToHashSet();
    foreach (var key in _stable.Keys.Where(key => !current.Contains(key)).ToList())
      _stable.Remove(key);
  }
}
