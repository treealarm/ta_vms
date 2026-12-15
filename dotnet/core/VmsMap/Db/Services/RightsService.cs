using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Data;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using VmsMap.Domain;

namespace VmsMap.Db
{
  // Rights on the tree, inherited downwards. A right is a row on a node; a node is allowed an
  // action when the row names the caller (user name or one of their roles) on the node itself or
  // on any ancestor. A replica also follows its owner, because a picture of a camera is the same
  // camera on another plan and a right on the camera must cover it.
  //
  // The tree is walked level by level instead of with a recursive CTE: the depth is the number of
  // queries, and the same code runs on the in-memory provider the tests use.
  public sealed class RightsService : IRightsService
  {
    private const string OpenMode = "open";
    private const string EnforcedMode = "enforced";

    private readonly VmsMapDbContext _db;
    private readonly TreeStructureCache _treeCache;

    public RightsService(VmsMapDbContext db, TreeStructureCache? treeCache = null)
    {
      _db = db ?? throw new ArgumentNullException(nameof(db));
      // Direct construction (tests) keeps the previous behaviour: no structure is ever reused.
      // The process registers the one shared cache in Program.cs.
      _treeCache = treeCache ?? new TreeStructureCache(TimeProvider.System, TimeSpan.Zero);
    }

    public Task<HashSet<string>> VisibleAsync(
      IReadOnlyCollection<string> objectIds, CallerContext caller, CancellationToken ct) =>
      AllowedAsync(objectIds, RightActions.View, caller, ct);

    public async Task<bool> IsAllowedAsync(
      string objectId, string action, CallerContext caller, CancellationToken ct)
    {
      var allowed = await AllowedAsync([objectId], action, caller, ct);
      return allowed.Contains(objectId);
    }

    public async Task<HashSet<string>> AllowedAsync(
      IReadOnlyCollection<string> objectIds,
      string action,
      CallerContext caller,
      CancellationToken ct)
    {
      var requested = objectIds
        .Where(id => !string.IsNullOrWhiteSpace(id))
        .Distinct(StringComparer.Ordinal)
        .ToList();

      var result = new HashSet<string>(StringComparer.Ordinal);
      if (requested.Count == 0)
        return result;

      // The admin role bypasses every row, as the old camera ACL did.
      if (caller.IsAdmin)
      {
        result.UnionWith(requested);
        return result;
      }

      var original = new Dictionary<Guid, string>();
      foreach (var id in requested)
      {
        var guid = Utils.ConvertObjectIdToGuid(id);
        if (guid is null)
          continue;
        original.TryAdd(guid.Value, id);
      }

      if (original.Count == 0)
        return result;

      var mode = await GetModeAsync(ct);
      var subjects = caller.Subjects.ToList();

      var allowed = await WalkAsync(original.Keys.ToHashSet(), action, subjects, mode, ct);
      foreach (var (guid, id) in original)
      {
        if (allowed.Contains(guid))
          result.Add(id);
      }

      // A device node stands under its server, where the rights granted on the space it is drawn
      // in cannot reach it. Its reference replica stands in that space, so the device is allowed
      // whatever the replica is: the walk above cannot see the space, this one can. A device with
      // no reference replica has only the path above, which ends at its server's node -- exactly
      // the anchor the model names for it.
      var anchors = await ReferenceAnchorsAsync(original.Keys.ToHashSet(), ct);
      if (anchors.Count > 0)
      {
        var anchorIds = anchors.Values.SelectMany(list => list).ToHashSet();
        var anchorAllowed = await WalkAsync(anchorIds, action, subjects, mode, ct);
        foreach (var (node, list) in anchors)
        {
          // Any geographic replica the caller may see opens the device: a panel drawn on two plans
          // is the same device on both, and access to one of them is access to all of it.
          if (list.Any(anchorAllowed.Contains))
            result.Add(original[node]);
        }
      }

      return result;
    }

    /// <summary>
    /// The geographic replicas a requested device node's rights may come from. A camera keeps its
    /// single reference placement. A non-camera device — the panel and each of its zones — anchors
    /// on every replica of the canonical device that carries geometry; a diagram picture does not
    /// stand for a place and is not an anchor.
    /// </summary>
    private async Task<Dictionary<Guid, List<Guid>>> ReferenceAnchorsAsync(
      HashSet<Guid> requested,
      CancellationToken ct)
    {
      var result = new Dictionary<Guid, List<Guid>>();

      var cameras = await (from node in _db.DeviceNodes.AsNoTracking()
                           join placement in _db.DevicePlacements.AsNoTracking()
                             on node.source_id equals placement.device_id
                           where requested.Contains(node.object_id)
                                 && node.source_kind == DeviceObjectId.CameraSource
                                 && placement.is_reference
                           select new { node.object_id, anchor = placement.object_id }).ToListAsync(ct);
      foreach (var row in cameras)
        AddAnchor(result, row.object_id, row.anchor);

      var devices = await (from node in _db.DeviceNodes.AsNoTracking()
                           join device in _db.DeviceNodes.AsNoTracking()
                             on new { node.source_kind, node.source_id }
                             equals new { device.source_kind, device.source_id }
                           where requested.Contains(node.object_id)
                                 && node.source_kind != DeviceObjectId.CameraSource
                                 && device.part_kind == DeviceObjectId.DevicePart
                           from replica in _db.Markers.AsNoTracking()
                           where replica.owner_id == device.object_id
                           from geo in _db.GeoObjects.AsNoTracking()
                           where geo.id == replica.id
                           select new { node.object_id, anchor = replica.id }).ToListAsync(ct);
      foreach (var row in devices)
        AddAnchor(result, row.object_id, row.anchor);

      return result;
    }

    private static void AddAnchor(
      Dictionary<Guid, List<Guid>> anchors, Guid node, Guid anchor)
    {
      if (!anchors.TryGetValue(node, out var list))
        anchors[node] = list = [];
      if (!list.Contains(anchor))
        list.Add(anchor);
    }

    /// <summary>
    /// Which of <paramref name="roots"/> are allowed: a row on the node or on any ancestor, through
    /// parents and replica owners. In open mode a node with no row anywhere above it is open, while
    /// a row above it closes it even when it names somebody else.
    /// </summary>
    private async Task<HashSet<Guid>> WalkAsync(
      HashSet<Guid> roots,
      string action,
      IReadOnlyList<string> subjects,
      RightsMode mode,
      CancellationToken ct)
    {
      var states = roots.ToDictionary(guid => guid, guid => new RootState(guid));

      while (states.Values.Any(state => state.Frontier.Count > 0))
      {
        var current = states.Values
          .SelectMany(state => state.Frontier)
          .Distinct()
          .ToList();

        var markers = await _db.Markers.AsNoTracking()
          .Where(m => current.Contains(m.id))
          .Select(m => new { m.id, m.parent_id, m.owner_id })
          .ToListAsync(ct);
        var byId = markers.ToDictionary(m => m.id);

        var rows = await _db.Rights.AsNoTracking()
          .Where(r => current.Contains(r.object_id))
          .Select(r => new { r.object_id, r.subject, r.action })
          .ToListAsync(ct);
        var byNode = rows
          .GroupBy(r => r.object_id)
          .ToDictionary(g => g.Key, g => g.ToList());

        foreach (var state in states.Values)
        {
          var next = new HashSet<Guid>();

          foreach (var node in state.Frontier)
          {
            if (!byId.TryGetValue(node, out var marker))
              continue;

            if (node == state.Root)
              state.Exists = true;

            if (byNode.TryGetValue(node, out var nodeRows))
            {
              state.HasRows |= nodeRows.Count > 0;
              state.Granted |= nodeRows.Any(r =>
                r.action == action && subjects.Contains(r.subject, StringComparer.Ordinal));
            }

            if (marker.parent_id is Guid parent && state.Visited.Add(parent))
              next.Add(parent);

            // A picture of a camera is the same camera: a right on the owner covers it too.
            if (marker.owner_id is Guid owner && state.Visited.Add(owner))
              next.Add(owner);
          }

          state.Frontier = next;
        }
      }

      var allowed = new HashSet<Guid>();
      foreach (var (root, state) in states)
      {
        if (!state.Exists)
          continue;

        if (state.Granted || (!state.HasRows && mode == RightsMode.Open))
          allowed.Add(root);
      }

      return allowed;
    }

    public async Task<List<NodeRightsDTO>> GetEffectiveAsync(
      CallerContext caller, CancellationToken ct)
    {
      if (caller.IsAdmin)
        return [];

      var subjects = caller.Subjects.ToList();
      if (subjects.Count == 0)
        return [];

      var rows = await _db.Rights.AsNoTracking()
        .Where(r => subjects.Contains(r.subject))
        .ToListAsync(ct);

      if (rows.Count == 0)
        return [];

      // One query for the whole tree: the explicit grants are expanded down it once per call, and
      // web_srv caches the answer for a minute.
      var objects = await _db.Markers.AsNoTracking()
        .Select(m => new { m.id, m.parent_id, m.owner_id })
        .ToListAsync(ct);
      var children = objects
        .Where(o => o.parent_id.HasValue)
        .GroupBy(o => o.parent_id!.Value)
        .ToDictionary(g => g.Key, g => g.Select(o => o.id).ToList());
      // A picture of a camera inherits the camera's rights, wherever on the tree the camera node
      // itself stands.
      var replicas = objects
        .Where(o => o.owner_id.HasValue)
        .GroupBy(o => o.owner_id!.Value)
        .ToDictionary(g => g.Key, g => g.Select(o => o.id).ToList());
      // And the other way round: a right that reached a picture reached the camera. That is how a
      // right granted on a space -- where only a replica stands -- arrives at the canonical node
      // under the server, and from there at the camera's parts. A non-camera device is stricter:
      // only a replica with geometry is a claim on the physical panel, not a diagram drawing.
      var nonCameraDevices = (await _db.DeviceNodes.AsNoTracking()
        .Where(n => n.source_kind != DeviceObjectId.CameraSource
                    && n.part_kind == DeviceObjectId.DevicePart)
        .Select(n => n.object_id)
        .ToListAsync(ct)).ToHashSet();
      var ownedByDevices = objects
        .Where(o => o.owner_id.HasValue && nonCameraDevices.Contains(o.owner_id.Value))
        .Select(o => o.id)
        .ToList();
      HashSet<Guid> geoReplicas = ownedByDevices.Count == 0
        ? []
        : (await _db.GeoObjects.AsNoTracking()
            .Where(g => ownedByDevices.Contains(g.id))
            .Select(g => g.id)
            .ToListAsync(ct)).ToHashSet();

      var owners = objects
        .Where(o => o.owner_id.HasValue)
        .Where(o => !nonCameraDevices.Contains(o.owner_id!.Value) || geoReplicas.Contains(o.id))
        .ToDictionary(o => o.id, o => o.owner_id!.Value);

      var actions = new Dictionary<Guid, HashSet<string>>();
      var queue = new Queue<Guid>();

      foreach (var group in rows.GroupBy(r => r.object_id))
      {
        actions[group.Key] = new HashSet<string>(
          group.Select(r => r.action), StringComparer.Ordinal);
        queue.Enqueue(group.Key);
      }

      // Actions flow down the tree; a node reached by several paths keeps the union. Enqueuing a
      // child only when its set grew also makes a cycle in parent_id harmless.
      while (queue.Count > 0)
      {
        var node = queue.Dequeue();
        var inherited = children.GetValueOrDefault(node, [])
          .Concat(replicas.GetValueOrDefault(node, []))
          .Concat(owners.TryGetValue(node, out var owner) ? [owner] : []);

        var parentActions = actions[node];
        foreach (var child in inherited)
        {
          if (!actions.TryGetValue(child, out var childActions))
          {
            childActions = new HashSet<string>(StringComparer.Ordinal);
            actions[child] = childActions;
          }

          var grew = false;
          foreach (var action in parentActions)
            grew |= childActions.Add(action);

          if (grew)
            queue.Enqueue(child);
        }
      }

      var ids = actions.Keys.ToList();

      // A camera node's row is in device_node; a picture is named by its placement row.
      var cameras = new Dictionary<Guid, string>();
      foreach (var row in await _db.DeviceNodes.AsNoTracking()
        .Where(n => ids.Contains(n.object_id)
                    && n.source_kind == DeviceObjectId.CameraSource
                    && n.part_kind == DeviceObjectId.DevicePart)
        .Select(n => new { n.object_id, n.source_id })
        .ToListAsync(ct))
      {
        cameras[row.object_id] = row.source_id;
      }
      // A placement row names a camera unless the registry knows the device as another kind: the
      // rights UI does not call a panel's place a camera.
      var placed = await _db.DevicePlacements.AsNoTracking()
        .Where(p => ids.Contains(p.object_id))
        .Select(p => new { p.object_id, p.device_id })
        .ToListAsync(ct);
      var nonCamera = await DeviceKindLookup.NonCameraDeviceIdsAsync(
        _db, placed.Select(row => row.device_id).Distinct().ToList(), ct);
      foreach (var row in placed.Where(row => !nonCamera.Contains(row.device_id)))
      {
        cameras.TryAdd(row.object_id, row.device_id);
      }

      return actions
        .Select(kv => new NodeRightsDTO
        {
          object_id = Utils.ConvertGuidToObjectId(kv.Key),
          camera_id = cameras.GetValueOrDefault(kv.Key),
          actions = kv.Value.OrderBy(a => a, StringComparer.Ordinal).ToList(),
        })
        .OrderBy(n => n.object_id, StringComparer.Ordinal)
        .ToList();
    }

    // The whole tree's view rights for one caller, as a scope the journal applies before it cuts
    // a page. It is computed by walking the same graph as WalkAsync but downwards in one pass:
    // every node starts with its own rows, and a flag flows down parent->child and owner->replica
    // (the reverse of the upward walk). The parity tests compare it with AllowedAsync node by
    // node, because the two must never disagree about a node that may leave the service.
    //
    // The shape of the tree (nodes, edges, anchors) comes from TreeStructureCache; rights rows
    // and the mode are read on every call, so a revocation takes effect at once. A structure a
    // request loaded itself inside its repeatable-read snapshot may use Exclude/All (fresh); a
    // cached one may not — a node created after the cache was built would be missing from it,
    // and Exclude would let its events through. The cache therefore falls back to Include.
    //
    // GetEffectiveAsync is deliberately not reused: it spreads owner rights both ways and ignores
    // is_reference, so a grant on a non-reference replica would reach the canonical camera here.
    public async Task<NodeScope> GetVisibleNodesAsync(CallerContext caller, CancellationToken ct)
    {
      if (caller.IsAdmin)
        return NodeScope.All;

      // Take the structure before the first database read. A cached entry was published before
      // this point, and the snapshot below is fixed after it, so the structure is never newer
      // than the rights rows it is combined with. GetModeAsync is still the first SQL query.
      var hit = _treeCache.TryGet(out var tree);
      var fresh = false;
      RightsMode mode;

      if (hit)
      {
        // The first query also sets the repeatable-read snapshot's point when the caller opened
        // one; nothing else may read before this method.
        mode = await GetModeAsync(ct);
      }
      else
      {
        // Cold loads are serialized: the next one fixes its snapshot only after this one
        // published, so publication order matches snapshot order, and simultaneous misses share
        // one load. The load stays on this request's scoped context, inside its transaction.
        await _treeCache.LoadGate.WaitAsync(ct);
        try
        {
          hit = _treeCache.TryGet(out tree);
          if (hit)
          {
            mode = await GetModeAsync(ct);
          }
          else
          {
            // The mark precedes the first query, so the entry's TTL runs from before the snapshot
            // it was read in: a 400 ms load does not stretch the documented five seconds.
            var mark = _treeCache.Mark();
            mode = await GetModeAsync(ct);
            tree = await LoadTreeAsync(ct);
            _treeCache.Publish(tree, mark);
            fresh = true;
          }
        }
        finally
        {
          _treeCache.LoadGate.Release();
        }
      }

      var open = mode == RightsMode.Open;
      var snapshot = _db.Database.CurrentTransaction?.GetDbTransaction().IsolationLevel
        == IsolationLevel.RepeatableRead;

      var count = tree.NodeIds.Length;

      // In enforced mode hasRows decides nothing, so only the caller's matching view rows are
      // read, and only their node id is needed. In open mode a row of any subject or action
      // closes a node and must be seen.
      var subjects = caller.Subjects;
      var visible = new bool[count];

      if (open)
      {
        // Two projections of ids only: the strings are not needed, and the index collapses a node
        // with rows for several subjects when the ids are mapped. No DISTINCT: the sort it costs
        // on the server is larger than the duplicate materialization it saves.
        var closedIds = await _db.Rights.AsNoTracking()
          .Select(r => r.object_id)
          .ToListAsync(ct);

        var grantedSubjects = subjects.ToList();
        var granted = await _db.Rights.AsNoTracking()
          .Where(r => r.action == RightActions.View && grantedSubjects.Contains(r.subject))
          .Select(r => r.object_id)
          .ToListAsync(ct);

        var closedByRows = new bool[count];
        var closedSeeds = new List<int>(closedIds.Count);
        foreach (var id in closedIds)
        {
          // A row of any subject or action closes the node and everything below it.
          if (tree.TryGetIndex(id, out var node) && !closedByRows[node])
          {
            closedByRows[node] = true;
            closedSeeds.Add(node);
          }
        }

        var grantedSeeds = new List<int>(granted.Count);
        foreach (var id in granted)
        {
          if (tree.TryGetIndex(id, out var node) && !visible[node])
          {
            visible[node] = true;
            grantedSeeds.Add(node);
          }
        }

        Close(closedSeeds, tree, closedByRows);
        Close(grantedSeeds, tree, visible);

        // No row anywhere above the node (including a foreign or edit-only one) leaves it open.
        for (var i = 0; i < count; i++)
        {
          if (!closedByRows[i])
            visible[i] = true;
        }
      }
      else
      {
        var grantedSubjects = subjects.ToList();
        var granted = await _db.Rights.AsNoTracking()
          .Where(r => r.action == RightActions.View && grantedSubjects.Contains(r.subject))
          .Select(r => r.object_id)
          .ToListAsync(ct);

        var seeds = new List<int>(granted.Count);
        foreach (var id in granted)
        {
          if (tree.TryGetIndex(id, out var node) && !visible[node])
          {
            visible[node] = true;
            seeds.Add(node);
          }
        }

        Close(seeds, tree, visible);
      }

      // A device node stands under its server, where a right granted on the space it is drawn in
      // cannot reach it. Its reference replica stands in that space, so the device is visible
      // when the replica is. The anchor is one hop: a node is set visible, never its children,
      // and it is judged by the plain rule above, never by another anchor. A panel has no
      // reference placement; any picture of it with geometry anchors it and its zones.
      foreach (var anchor in tree.Anchors)
      {
        if (visible[anchor.ReferenceIndex])
          visible[anchor.DeviceIndex] = true;
      }

      var visibleCount = 0;
      for (var i = 0; i < count; i++)
      {
        if (visible[i])
          visibleCount++;
      }

      // Prefer the shortest representation. Exclude and a non-admin All treat an id that did not
      // exist when the set was computed as visible, so they are only allowed when the structure
      // was loaded in this request and inside the repeatable-read snapshot. A node created after
      // a cached structure was built is absent from Include, so it stays invisible.
      if (snapshot && fresh && visibleCount == count)
        return NodeScope.All;

      if (snapshot && fresh && visibleCount > count - visibleCount)
        return NodeScope.Exclude(HiddenNodes(tree.NodeIds, visible));

      return new NodeScope(
        NodeScopeKind.Include, VisibleNodes(tree.NodeIds, visible, visibleCount));
    }

    // The tree's shape from one snapshot: the markers once, then the device anchors. This is the
    // expensive read the cache exists for; it must run on the request's scoped context, so the
    // rows come from the same snapshot as the rights rows that will be applied to them.
    private async Task<TreeStructure> LoadTreeAsync(CancellationToken ct)
    {
      var markers = await _db.Markers.AsNoTracking()
        .Select(m => new { m.id, m.parent_id, m.owner_id })
        .ToListAsync(ct);

      var count = markers.Count;
      var ids = new Guid[count];
      var index = new Dictionary<Guid, int>(count);
      for (var i = 0; i < count; i++)
      {
        ids[i] = markers[i].id;
        index[markers[i].id] = i;
      }

      // A right on a node reaches its children and the pictures that name it as their owner. Edges
      // to nodes outside the tree are skipped, as WalkAsync skips a missing ancestor. Each node
      // has at most one parent and one owner, so counting first and filling once builds both
      // adjacency arrays without a list per node.
      var parentOf = new int[count];
      var ownerOf = new int[count];
      var childCount = new int[count];
      var replicaCount = new int[count];
      Array.Fill(parentOf, -1);
      Array.Fill(ownerOf, -1);
      for (var i = 0; i < count; i++)
      {
        var marker = markers[i];
        if (marker.parent_id is Guid parent && index.TryGetValue(parent, out var parentIndex))
        {
          parentOf[i] = parentIndex;
          childCount[parentIndex]++;
        }

        if (marker.owner_id is Guid owner && index.TryGetValue(owner, out var ownerIndex))
        {
          ownerOf[i] = ownerIndex;
          replicaCount[ownerIndex]++;
        }
      }

      var childOffsets = Offsets(childCount);
      var replicaOffsets = Offsets(replicaCount);
      var childTargets = new int[childOffsets[count]];
      var replicaTargets = new int[replicaOffsets[count]];
      var childCursor = new int[count];
      var replicaCursor = new int[count];
      for (var i = 0; i < count; i++)
      {
        if (parentOf[i] >= 0)
        {
          var parent = parentOf[i];
          childTargets[childOffsets[parent] + childCursor[parent]++] = i;
        }

        if (ownerOf[i] >= 0)
        {
          var owner = ownerOf[i];
          replicaTargets[replicaOffsets[owner] + replicaCursor[owner]++] = i;
        }
      }

      var anchors = new List<(Guid Node, Guid Reference)>();

      var cameras = await (from device in _db.DeviceNodes.AsNoTracking()
                           join placement in _db.DevicePlacements.AsNoTracking()
                             on device.source_id equals placement.device_id
                           where placement.is_reference
                                 && device.source_kind == DeviceObjectId.CameraSource
                           select new { device.object_id, reference_id = placement.object_id })
        .ToListAsync(ct);
      anchors.AddRange(cameras.Select(row => (row.object_id, row.reference_id)));

      // A panel has no reference placement, so any picture of it that carries geometry anchors
      // the whole family: the canonical node and each zone. A diagram picture names no place and
      // is not an anchor. The member join mirrors AllowedAsync, which decides every node of the
      // family by the same replicas.
      var panels = await (from device in _db.DeviceNodes.AsNoTracking()
                          where device.source_kind != DeviceObjectId.CameraSource
                                && device.part_kind == DeviceObjectId.DevicePart
                          join replica in _db.Markers.AsNoTracking()
                            on device.object_id equals replica.owner_id
                          join geo in _db.GeoObjects.AsNoTracking()
                            on replica.id equals geo.id
                          join member in _db.DeviceNodes.AsNoTracking()
                            on new { device.source_kind, device.source_id }
                            equals new { member.source_kind, member.source_id }
                          select new { member.object_id, reference_id = replica.id })
        .ToListAsync(ct);
      anchors.AddRange(panels.Select(row => (row.object_id, row.reference_id)));

      var anchorArray = new DeviceAnchor[anchors.Count];
      var anchorCount = 0;
      foreach (var (node, reference) in anchors)
      {
        if (index.TryGetValue(node, out var deviceIndex)
          && index.TryGetValue(reference, out var referenceIndex))
        {
          anchorArray[anchorCount++] = new DeviceAnchor(deviceIndex, referenceIndex);
        }
      }

      return new TreeStructure(
        ids.ToImmutableArray(),
        index,
        childOffsets.ToImmutableArray(),
        childTargets.ToImmutableArray(),
        replicaOffsets.ToImmutableArray(),
        replicaTargets.ToImmutableArray(),
        ImmutableArray.Create(anchorArray.AsSpan(0, anchorCount)));
    }

    private static int[] Offsets(int[] counts)
    {
      var offsets = new int[counts.Length + 1];
      for (var i = 0; i < counts.Length; i++)
        offsets[i + 1] = offsets[i] + counts[i];
      return offsets;
    }

    // Seeds are marked by the caller before the call; everything the closure reaches is marked
    // here, so a node reached from two sides is enqueued once.
    private static void Close(List<int> seeds, TreeStructure tree, bool[] visited)
    {
      var queue = new Queue<int>(seeds.Count);
      foreach (var seed in seeds)
      {
        visited[seed] = true;
        queue.Enqueue(seed);
      }

      var childOffsets = tree.ChildOffsets;
      var childTargets = tree.ChildTargets;
      var replicaOffsets = tree.ReplicaOffsets;
      var replicaTargets = tree.ReplicaTargets;
      while (queue.Count > 0)
      {
        var node = queue.Dequeue();
        for (var edge = childOffsets[node]; edge < childOffsets[node + 1]; edge++)
        {
          var child = childTargets[edge];
          if (!visited[child])
          {
            visited[child] = true;
            queue.Enqueue(child);
          }
        }

        for (var edge = replicaOffsets[node]; edge < replicaOffsets[node + 1]; edge++)
        {
          var replica = replicaTargets[edge];
          if (!visited[replica])
          {
            visited[replica] = true;
            queue.Enqueue(replica);
          }
        }
      }
    }

    private static HashSet<Guid> VisibleNodes(
      ImmutableArray<Guid> ids, bool[] visible, int visibleCount)
    {
      var nodes = new HashSet<Guid>(visibleCount);
      for (var i = 0; i < ids.Length; i++)
      {
        if (visible[i])
          nodes.Add(ids[i]);
      }

      return nodes;
    }

    private static IEnumerable<Guid> HiddenNodes(ImmutableArray<Guid> ids, bool[] visible)
    {
      for (var i = 0; i < ids.Length; i++)
      {
        if (!visible[i])
          yield return ids[i];
      }
    }

    public async Task<RightsMode> GetModeAsync(CancellationToken ct)
    {
      var row = await _db.RightsModes.AsNoTracking().FirstOrDefaultAsync(ct);

      // A database that has not been migrated to 0003 yet, or a row somebody removed by hand,
      // must not silently open every camera: enforced is the safe reading.
      return row?.mode == OpenMode ? RightsMode.Open : RightsMode.Enforced;
    }

    public async Task SetModeAsync(RightsMode mode, CancellationToken ct)
    {
      var value = mode == RightsMode.Open ? OpenMode : EnforcedMode;

      var row = await _db.RightsModes.FirstOrDefaultAsync(ct);
      if (row is null)
        _db.RightsModes.Add(new DBRightsMode { id = true, mode = value });
      else
        row.mode = value;

      await _db.SaveChangesAsync(ct);
    }

    private sealed class RootState(Guid root)
    {
      public Guid Root { get; } = root;
      public bool Exists { get; set; }
      public bool HasRows { get; set; }
      public bool Granted { get; set; }
      public HashSet<Guid> Frontier { get; set; } = [root];
      public HashSet<Guid> Visited { get; } = [root];
    }
  }
}
