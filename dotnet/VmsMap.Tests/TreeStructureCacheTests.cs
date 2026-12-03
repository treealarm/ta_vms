using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using VmsMap.Db;
using VmsMap.Domain;

namespace VmsMap.Tests;

// The process cache of the tree's shape, as the journal's visibility pass sees it. Rights rows are
// still read on every call, so a revocation is immediate; the shape is reused for up to the TTL,
// and a shape taken from the cache can never use Exclude/All — a node created after it was built
// is simply absent, and Include keeps it invisible.
public class TreeStructureCacheTests
{
  private const string SiteName = "site";
  private const string BuildingName = "building";
  private const string CameraName = "camera";
  private const string PlanName = "plan";
  private const string OtherPlanName = "other-plan";
  private const string AliceName = "alice";
  private const string BobName = "bob";
  private const string OperatorsRole = "operators";

  private sealed record Services(
    VmsMapDbContext Db, MapDb Map, RightsService Rights, TreeStructureCache Cache, TestClock Clock);

  private static Services Create()
  {
    var clock = new TestClock(new DateTimeOffset(2026, 12, 3, 12, 0, 0, TimeSpan.Zero));
    var cache = new TreeStructureCache(clock);
    var db = NewDb(Guid.NewGuid().ToString("N"));
    return new Services(db, new MapDb(db), new RightsService(db, cache), cache, clock);
  }

  private static VmsMapDbContext NewDb(string name)
  {
    var options = new DbContextOptionsBuilder<VmsMapDbContext>()
      .UseInMemoryDatabase(name)
      .Options;
    return new VmsMapDbContext(options);
  }

  private static async Task<BaseMarkerDTO> Node(
    MapDb map, string name, string? parentId = null, string? ownerId = null)
  {
    var node = new BaseMarkerDTO { name = name, parent_id = parentId, owner_id = ownerId };
    await map.UpdateHierarchyAsync([node]);
    return node;
  }

  private static async Task Grant(
    VmsMapDbContext db, BaseMarkerDTO node, string subject, params string[] actions)
  {
    foreach (var action in actions)
    {
      db.Rights.Add(new DBRight
      {
        object_id = Guid.Parse(node.id!),
        subject = subject,
        action = action,
      });
    }

    await db.SaveChangesAsync();
  }

  private static CallerContext Caller(string? user = null, params string[] roles) =>
    new(user, roles, Unrestricted: false);

  /// <summary>The scope resolved for one node: what a journal query would let through.</summary>
  private static bool Shows(NodeScope scope, BaseMarkerDTO node)
  {
    var id = Guid.Parse(node.id!);
    return scope.Kind switch
    {
      NodeScopeKind.All => true,
      NodeScopeKind.Include => scope.Ids.Contains(id),
      NodeScopeKind.Exclude => !scope.Ids.Contains(id),
      _ => throw new ArgumentOutOfRangeException(nameof(scope)),
    };
  }

  [Fact]
  public async Task ACachedShapeHidesANodeCreatedAfterItWasBuilt()
  {
    var s = Create();
    var site = await Node(s.Map, SiteName);
    var building = await Node(s.Map, BuildingName, site.id);
    var camera = await Node(s.Map, CameraName, building.id);
    await Grant(s.Db, site, OperatorsRole, RightActions.View);
    var caller = Caller(null, OperatorsRole);

    var first = await s.Rights.GetVisibleNodesAsync(caller, default);
    Assert.Equal(1, s.Cache.Loads);
    Assert.True(Shows(first, camera));

    // The node and its grant exist now, but the cached shape does not contain the node. Include
    // is fail-closed: the right cannot reach an id the shape never had.
    var late = await Node(s.Map, "late-camera", building.id);
    await Grant(s.Db, late, OperatorsRole, RightActions.View);

    var second = await s.Rights.GetVisibleNodesAsync(caller, default);
    Assert.Equal(NodeScopeKind.Include, second.Kind);
    Assert.False(Shows(second, late));
    Assert.True(Shows(second, camera));
    Assert.Equal(1, s.Cache.Loads);

    s.Clock.Advance(TreeStructureCache.DefaultTtl);

    var third = await s.Rights.GetVisibleNodesAsync(caller, default);
    Assert.Equal(2, s.Cache.Loads);
    Assert.True(Shows(third, late));
  }

  [Fact]
  public async Task ACachedShapeHidesANewNodeInOpenMode()
  {
    var s = Create();
    var site = await Node(s.Map, SiteName);
    var camera = await Node(s.Map, CameraName, site.id);
    await s.Rights.SetModeAsync(RightsMode.Open, default);
    var caller = Caller(AliceName);

    // No row anywhere above either node: open mode says both are visible.
    var first = await s.Rights.GetVisibleNodesAsync(caller, default);
    Assert.True(Shows(first, camera));

    // A new node with no rows would be open too, but the cached shape does not know it. The
    // fail-closed Include is what keeps open mode safe with a cached shape.
    var late = await Node(s.Map, "late-camera", site.id);

    var second = await s.Rights.GetVisibleNodesAsync(caller, default);
    Assert.False(Shows(second, late));
    Assert.True(Shows(second, camera));

    s.Clock.Advance(TreeStructureCache.DefaultTtl);

    var third = await s.Rights.GetVisibleNodesAsync(caller, default);
    Assert.True(Shows(third, late));
  }

  [Fact]
  public async Task ARevokedGrantTakesEffectEvenWhenTheShapeIsCached()
  {
    var s = Create();
    var site = await Node(s.Map, SiteName);
    var camera = await Node(s.Map, CameraName, site.id);
    await Grant(s.Db, site, OperatorsRole, RightActions.View);
    var caller = Caller(null, OperatorsRole);

    var first = await s.Rights.GetVisibleNodesAsync(caller, default);
    Assert.True(Shows(first, camera));

    var row = await s.Db.Rights.SingleAsync(r => r.object_id == Guid.Parse(site.id!));
    s.Db.Rights.Remove(row);
    await s.Db.SaveChangesAsync();

    // Rights rows are not cached: the very next read sees the revocation although the shape is
    // the same entry.
    var second = await s.Rights.GetVisibleNodesAsync(caller, default);
    Assert.False(Shows(second, camera));
    Assert.Equal(1, s.Cache.Loads);
  }

  [Fact]
  public async Task AdminGetsAllWithoutReadingTheShape()
  {
    var s = Create();
    await Node(s.Map, SiteName);

    var scope = await s.Rights.GetVisibleNodesAsync(
      new CallerContext(null, [], Unrestricted: true), default);

    Assert.Equal(NodeScopeKind.All, scope.Kind);
    Assert.Equal(0, s.Cache.Loads);
    Assert.Equal(0, s.Cache.Misses);
  }

  [Fact]
  public async Task AReferencePlacementChangeWaitsForTheTtl()
  {
    var s = Create();
    var camera = await Node(s.Map, CameraName);
    var plan = await Node(s.Map, PlanName);
    var otherPlan = await Node(s.Map, OtherPlanName);
    var reference = await Node(s.Map, CameraName, plan.id, ownerId: camera.id);
    var picture = await Node(s.Map, CameraName, otherPlan.id, ownerId: camera.id);

    await s.Db.DeviceNodes.AddRangeAsync(
      TestCameras.DeviceNode(TestCameras.One, Guid.Parse(camera.id!)));
    s.Db.CameraPlacements.AddRange(
      new DBCameraPlacement
      {
        object_id = Guid.Parse(reference.id!),
        camera_id = TestCameras.One,
        is_reference = true,
      },
      new DBCameraPlacement
      {
        object_id = Guid.Parse(picture.id!),
        camera_id = TestCameras.One,
        is_reference = false,
      });
    await s.Db.SaveChangesAsync();
    // The device is anchored through the reference replica, which stands in the granted plan.
    await Grant(s.Db, plan, OperatorsRole, RightActions.View);
    var caller = Caller(null, OperatorsRole);

    var first = await s.Rights.GetVisibleNodesAsync(caller, default);
    Assert.True(Shows(first, camera));

    // The reference moves to the replica in the ungranted plan. The cached anchor still points
    // at the granted one, so the device stays visible until the shape is reloaded.
    await MoveReferenceAsync(s.Db, to: picture);
    var second = await s.Rights.GetVisibleNodesAsync(caller, default);
    Assert.True(Shows(second, camera));
    Assert.Equal(1, s.Cache.Loads);

    s.Clock.Advance(TreeStructureCache.DefaultTtl);
    var third = await s.Rights.GetVisibleNodesAsync(caller, default);
    Assert.False(Shows(third, camera));

    // Back to the granted plan. Until the TTL passes the reloaded anchor still points at the
    // ungranted replica, so the device stays hidden: a new anchor is fail-closed, not fail-open.
    await MoveReferenceAsync(s.Db, to: reference);
    var fourth = await s.Rights.GetVisibleNodesAsync(caller, default);
    Assert.False(Shows(fourth, camera));

    s.Clock.Advance(TreeStructureCache.DefaultTtl);
    var fifth = await s.Rights.GetVisibleNodesAsync(caller, default);
    Assert.True(Shows(fifth, camera));
  }

  private static async Task MoveReferenceAsync(VmsMapDbContext db, BaseMarkerDTO to)
  {
    foreach (var placement in await db.CameraPlacements.ToListAsync())
    {
      placement.is_reference = placement.object_id == Guid.Parse(to.id!);
    }

    await db.SaveChangesAsync();
  }

  [Fact]
  public async Task AMoveTakesEffectOnlyAfterTheTtl()
  {
    var s = Create();
    var open = await Node(s.Map, SiteName);
    var closed = await Node(s.Map, BuildingName);
    var camera = await Node(s.Map, CameraName, closed.id);
    await s.Rights.SetModeAsync(RightsMode.Open, default);
    // In open mode any row, even one on another action and another subject, closes the subtree.
    await Grant(s.Db, closed, AliceName, RightActions.Edit);
    var caller = Caller(BobName);

    var first = await s.Rights.GetVisibleNodesAsync(caller, default);
    Assert.False(Shows(first, camera));

    await s.Map.UpdateHierarchyAsync([
      new BaseMarkerDTO { id = camera.id, name = CameraName, parent_id = open.id },
    ]);

    // The shape is cached: the rights rows are fresh, but the inheritance still follows the old
    // position. That is the documented TTL window, not a newer shape applied to older rights.
    var second = await s.Rights.GetVisibleNodesAsync(caller, default);
    Assert.False(Shows(second, camera));
    Assert.Equal(1, s.Cache.Loads);

    s.Clock.Advance(TreeStructureCache.DefaultTtl);

    var third = await s.Rights.GetVisibleNodesAsync(caller, default);
    Assert.True(Shows(third, camera));
  }

  // The TTL describes the age of the data, not the age of the object: the mark is taken before
  // the load's first query, so a slow load eats into the window instead of extending it.
  [Fact]
  public void AnEntryExpiresFromTheMarkTakenBeforeTheLoad()
  {
    var clock = new TestClock(new DateTimeOffset(2026, 12, 3, 12, 0, 0, TimeSpan.Zero));
    var cache = new TreeStructureCache(clock);
    var loadTime = TimeSpan.FromSeconds(4);

    var mark = cache.Mark();
    clock.Advance(loadTime);
    cache.Publish(EmptyStructure(), mark);

    Assert.True(cache.TryGet(out _));
    clock.Advance(TreeStructureCache.DefaultTtl - loadTime);
    Assert.False(cache.TryGet(out _));
  }

  private static TreeStructure EmptyStructure() => new(
    ImmutableArray<Guid>.Empty,
    new Dictionary<Guid, int>(),
    ImmutableArray.Create(0),
    ImmutableArray<int>.Empty,
    ImmutableArray.Create(0),
    ImmutableArray<int>.Empty,
    ImmutableArray<DeviceAnchor>.Empty);

  [Fact]
  public async Task SimultaneousColdLoadsShareOneLoad()
  {
    var name = Guid.NewGuid().ToString("N");
    var clock = new TestClock(new DateTimeOffset(2026, 12, 3, 12, 0, 0, TimeSpan.Zero));
    var cache = new TreeStructureCache(clock);
    var contexts = Enumerable.Range(0, 8).Select(_ => NewDb(name)).ToList();
    try
    {
      var site = await Node(new MapDb(contexts[0]), SiteName);
      var camera = await Node(new MapDb(contexts[0]), CameraName, site.id);
      await Grant(contexts[0], site, OperatorsRole, RightActions.View);
      var caller = Caller(null, OperatorsRole);

      // Hold the gate so every caller's first TryGet misses before anyone can load.
      await cache.LoadGate.WaitAsync();
      var calls = contexts
        .Select(db => new RightsService(db, cache).GetVisibleNodesAsync(caller, default))
        .ToList();
      cache.LoadGate.Release();

      var scopes = await Task.WhenAll(calls);

      Assert.Equal(1, cache.Loads);
      Assert.All(scopes, scope => Assert.True(Shows(scope, camera)));
    }
    finally
    {
      foreach (var context in contexts)
        await context.DisposeAsync();
    }
  }
}
