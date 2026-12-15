using System.Collections.Concurrent;

namespace VmsOnvif;

/// <summary>
/// The catalog identity of this node's cameras, as the last discovery read it: the generation and
/// revision a snapshot is checked against, and the features its kind declares. Discovery fills it
/// once per sweep; the publisher stamps every message with it, so a configuration change reaches
/// the map as a new generation even for a transition that happened before the next sweep.
/// </summary>
public sealed record DeviceIdentity(
  string? Generation, ulong ConfigRevision, IReadOnlyList<string> Features);

public sealed class DeviceIdentityCache
{
  private readonly ConcurrentDictionary<string, DeviceIdentity> _identities = new(StringComparer.Ordinal);

  public void Set(string cameraId, DeviceIdentity identity) =>
    _identities[cameraId] = identity;

  public DeviceIdentity? Get(string cameraId) =>
    _identities.TryGetValue(cameraId, out var identity) ? identity : null;

  /// <summary>
  /// Cameras known to the last successful discovery sweep — configured on this node, not a count
  /// of cameras currently reachable.
  /// </summary>
  public int Count => _identities.Count;

  public void ForgetNotIn(IReadOnlySet<string> known)
  {
    foreach (var cameraId in _identities.Keys)
      if (!known.Contains(cameraId))
        _identities.TryRemove(cameraId, out _);
  }
}
