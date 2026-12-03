using System;
using System.Collections.Frozen;
using System.Collections.Immutable;

namespace VmsMap.Domain
{
  // The shape of the tree, loaded once per process and reused by the journal's visibility pass.
  // It is the part of GetVisibleNodesAsync that does not depend on the caller: which nodes exist,
  // parent->child and owner->replica edges, and the one-hop anchor from a device node to its
  // camera's reference placement. Rights are not here: they are rows on nodes and are read on
  // every request, so a revoked grant takes effect at once.
  //
  // The collections are immutable so a consumer cannot mutate what every other request reads.
  public sealed record TreeStructure(
    FrozenSet<Guid> Nodes,
    FrozenDictionary<Guid, ImmutableArray<Guid>> Children,
    FrozenDictionary<Guid, ImmutableArray<Guid>> Replicas,
    ImmutableArray<DeviceAnchor> Anchors);

  // A device node stands under its server, where a right on the space it is drawn in cannot reach
  // it. Its reference replica stands in that space, so the device is visible when the replica is.
  // The anchor is one hop and never spreads to the device's children.
  public readonly record struct DeviceAnchor(Guid DeviceNodeId, Guid ReferenceId);
}
