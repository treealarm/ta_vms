using System;
using System.Collections.Generic;
using System.Collections.Immutable;

namespace VmsMap.Domain
{
  // The shape of the tree, loaded once per process and reused by the journal's visibility pass.
  // It is the part of GetVisibleNodesAsync that does not depend on the caller: which nodes exist,
  // parent->child and owner->replica edges, and the one-hop anchor from a device node to its
  // camera's reference placement. Rights are not here: they are rows on nodes and are read on
  // every request, so a revoked grant takes effect at once.
  //
  // Nodes are addressed by index. A request maps its rights rows and anchors through Index once,
  // and the closure walks compact CSR edge arrays; the alternative, a dictionary of lists keyed by
  // Guid, costs more per node and produces far more garbage. The index and the arrays are built
  // once by LoadTreeAsync and never mutated after publication, so every request in the process
  // reads the same shape.
  public sealed record TreeStructure(
    ImmutableArray<Guid> NodeIds,
    IReadOnlyDictionary<Guid, int> Index,
    ImmutableArray<int> ChildOffsets,
    ImmutableArray<int> ChildTargets,
    ImmutableArray<int> ReplicaOffsets,
    ImmutableArray<int> ReplicaTargets,
    ImmutableArray<DeviceAnchor> Anchors);

  // A device node stands under its server, where a right on the space it is drawn in cannot reach
  // it. Its reference replica stands in that space, so the device is visible when the replica is.
  // The anchor is one hop and never spreads to the device's children. Both are NodeIds indices.
  public readonly record struct DeviceAnchor(int DeviceIndex, int ReferenceIndex);
}
