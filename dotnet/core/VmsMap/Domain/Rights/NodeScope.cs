using System;
using System.Collections.Generic;
using System.Linq;

namespace VmsMap.Domain
{
  // Which tree nodes a read may show. All is no per-node predicate at all; Include is "only these
  // ids"; Exclude is "every node except these". Exclude and a non-admin All are safe only when
  // the visible set was computed from a structure loaded in this request inside the journal's
  // repeatable-read snapshot: an id that did not exist when the set was computed is invisible
  // there, while outside such a snapshot it would be read as visible. A structure taken from the
  // process cache is not that snapshot, so GetVisibleNodesAsync returns only Include for it.
  //
  // All also relies on the schema rather than a per-row check: events.object_id is a foreign key
  // to objects with ON DELETE CASCADE, and an event is only written with a node id, so every
  // event names an existing node in production. The in-memory provider used by tests has no
  // foreign keys; it never produces All for a non-admin.
  public enum NodeScopeKind
  {
    All,
    Include,
    Exclude,
  }

  public sealed record NodeScope(NodeScopeKind Kind, IReadOnlySet<Guid> Ids)
  {
    public static readonly NodeScope All = new(NodeScopeKind.All, new HashSet<Guid>());

    public static NodeScope Include(IEnumerable<Guid> ids) =>
      new(NodeScopeKind.Include, ids.ToHashSet());

    public static NodeScope Exclude(IEnumerable<Guid> ids) =>
      new(NodeScopeKind.Exclude, ids.ToHashSet());
  }
}
