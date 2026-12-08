using System;
using System.Collections.Generic;
using System.Collections.Immutable;

namespace VmsMap.Domain
{
  // The shape of the tree, loaded once per process and reused by the journal's visibility pass.
  // It is the part of GetVisibleNodesAsync that does not depend on the caller: which nodes exist,
  // parent->child and owner->replica edges, and the one-hop anchors from a device node to the
  // pictures that stand for it: a camera's reference placement, a panel's pictures with
  // geometry. Rights are not here: they are rows on nodes and are read on
  // every request, so a revoked grant takes effect at once.
  //
  // Nodes are addressed by index. A request maps its rights rows and anchors through TryGetIndex
  // once, and the closure walks compact CSR edge arrays; the alternative, a dictionary of lists
  // keyed by Guid, costs more per node and produces far more garbage. The index and the arrays are built
  // once by LoadTreeAsync and never mutated after publication, so every request in the process
  // reads the same shape.
  //
  // The index dictionary stays private behind TryGetIndex: readers get no reference they could
  // cast out of a read-only interface and change under the other requests sharing this entry.
  public sealed class TreeStructure
  {
    private readonly Dictionary<Guid, int> _index;

    internal TreeStructure(
      ImmutableArray<Guid> nodeIds,
      Dictionary<Guid, int> index,
      ImmutableArray<int> childOffsets,
      ImmutableArray<int> childTargets,
      ImmutableArray<int> replicaOffsets,
      ImmutableArray<int> replicaTargets,
      ImmutableArray<DeviceAnchor> anchors)
    {
      NodeIds = nodeIds;
      _index = index;
      ChildOffsets = childOffsets;
      ChildTargets = childTargets;
      ReplicaOffsets = replicaOffsets;
      ReplicaTargets = replicaTargets;
      Anchors = anchors;
    }

    public ImmutableArray<Guid> NodeIds { get; }

    public ImmutableArray<int> ChildOffsets { get; }

    public ImmutableArray<int> ChildTargets { get; }

    public ImmutableArray<int> ReplicaOffsets { get; }

    public ImmutableArray<int> ReplicaTargets { get; }

    public ImmutableArray<DeviceAnchor> Anchors { get; }

    // What the visibility pass does with a rights row or an anchor: map the node id to its index.
    public bool TryGetIndex(Guid id, out int index) => _index.TryGetValue(id, out index);
  }

  // A device node stands under its server, where a right on the space it is drawn in cannot reach
  // it. Its reference replica stands in that space, so the device is visible when the replica is.
  // A non-camera device has no reference placement: every picture of it with geometry anchors it
  // and each of its parts, and a diagram picture, having none, anchors nothing. The anchor is one
  // hop and never spreads to the device's children on its own -- a part of a panel is anchored in
  // its own row. Both are NodeIds indices.
  public readonly record struct DeviceAnchor(int DeviceIndex, int ReferenceIndex);
}
