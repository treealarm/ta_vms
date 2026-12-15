using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using VmsMap.Db;
using VmsMap.Domain;

namespace VmsMap.Tests;

// GetVisibleNodesAsync is the journal's only source of visibility, so it must agree with
// AllowedAsync node by node. The oracle here is AllowedAsync itself, not VisibleAsync (which is
// just its view form): a test that compared two wrappers could confirm a shared mistake.
public class RightsVisibilityParityTests
{
  private const string SiteName = "site";
  private const string BuildingName = "building";
  private const string CameraName = "camera";
  private const string PartName = "input";
  private const string PlanName = "plan";
  private const string OtherPlanName = "other-plan";
  private const string PlainChildName = "rack";
  private const string PanelName = "panel";
  private const string ZoneName = "zone";
  private const string PanelSource = "fire_panel";
  private const string PanelSourceId = "11111111-1111-1111-1111-111111111111";
  private const string ZoneToken = "1";
  private const string AliceName = "alice";
  private const string BobName = "bob";
  private const string AnyUserName = "anyone";
  private const string AdminRole = "admin";
  private const string OperatorsRole = "operators";

  private sealed record Services(VmsMapDbContext Db, MapDb Map, RightsService Rights);

  private static Services Create()
  {
    var options = new DbContextOptionsBuilder<VmsMapDbContext>()
      .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
      .Options;

    var db = new VmsMapDbContext(options);
    return new Services(db, new MapDb(db), new RightsService(db));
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

  /// <summary>A panel at the root with one zone, with the device_node rows that make them a family.</summary>
  private static async Task<(BaseMarkerDTO Panel, BaseMarkerDTO Zone)> PanelAsync(Services s)
  {
    var panel = await Node(s.Map, PanelName);
    var zone = await Node(s.Map, ZoneName, panel.id);
    await s.Db.DeviceNodes.AddRangeAsync(
      new DBDeviceNode
      {
        object_id = Guid.Parse(panel.id!),
        source_kind = PanelSource,
        source_id = PanelSourceId,
        part_kind = DeviceObjectId.DevicePart,
      },
      new DBDeviceNode
      {
        object_id = Guid.Parse(zone.id!),
        source_kind = PanelSource,
        source_id = PanelSourceId,
        part_kind = DeviceObjectId.ZonePart,
        part_token = ZoneToken,
      });
    await s.Db.SaveChangesAsync();
    return (panel, zone);
  }

  /// <summary>
  /// The scope resolved against every node: the set of ids a journal query would let through.
  /// Admin is All; a non-admin never gets Exclude on InMemory, but the resolution handles it so a
  /// scope built by hand can be checked too.
  /// </summary>
  private static HashSet<string> Resolve(NodeScope scope, IReadOnlyCollection<Guid> nodeIds) =>
    scope.Kind switch
    {
      NodeScopeKind.All => nodeIds.Select(id => Utils.ConvertGuidToObjectId(id)).ToHashSet(),
      NodeScopeKind.Include => nodeIds
        .Where(scope.Ids.Contains)
        .Select(id => Utils.ConvertGuidToObjectId(id))
        .ToHashSet(),
      NodeScopeKind.Exclude => nodeIds
        .Where(id => !scope.Ids.Contains(id))
        .Select(id => Utils.ConvertGuidToObjectId(id))
        .ToHashSet(),
      _ => throw new ArgumentOutOfRangeException(nameof(scope)),
    };

  private static async Task<HashSet<string>> AssertParity(Services s, CallerContext caller)
  {
    var nodeIds = await s.Db.Markers.AsNoTracking().Select(m => m.id).ToListAsync();
    var ids = nodeIds.Select(id => Utils.ConvertGuidToObjectId(id)).ToList();

    var oracle = await s.Rights.AllowedAsync(ids, RightActions.View, caller, default);
    var alsoVisible = await s.Rights.VisibleAsync(ids, caller, default);
    var scope = await s.Rights.GetVisibleNodesAsync(caller, default);
    var actual = Resolve(scope, nodeIds);

    Assert.Equal(oracle.OrderBy(id => id, StringComparer.Ordinal),
      alsoVisible.OrderBy(id => id, StringComparer.Ordinal));
    Assert.Equal(oracle.OrderBy(id => id, StringComparer.Ordinal),
      actual.OrderBy(id => id, StringComparer.Ordinal));

    return actual;
  }

  [Fact]
  public async Task AnAncestorGrantIsTheSameInBothReaders()
  {
    var s = Create();
    var site = await Node(s.Map, SiteName);
    var building = await Node(s.Map, BuildingName, site.id);
    var camera = await Node(s.Map, CameraName, building.id);
    await Grant(s.Db, building, OperatorsRole, RightActions.View);

    var visible = await AssertParity(s, Caller(null, OperatorsRole));

    // Rights inherit downwards only: the granted building and its camera are visible, the space
    // above the grant is not.
    Assert.DoesNotContain(site.id!, visible);
    Assert.Contains(building.id!, visible);
    Assert.Contains(camera.id!, visible);
  }

  [Fact]
  public async Task AGrantOnANonReferenceReplicaDoesNotReachTheCamera()
  {
    var s = Create();
    var camera = await Node(s.Map, CameraName);
    var plan = await Node(s.Map, PlanName);
    var otherPlan = await Node(s.Map, OtherPlanName);
    // The same camera drawn twice: one placement is the reference, the other is only a picture.
    var reference = await Node(s.Map, CameraName, plan.id, ownerId: camera.id);
    var picture = await Node(s.Map, CameraName, otherPlan.id, ownerId: camera.id);
    await s.Db.DeviceNodes.AddRangeAsync(
      TestCameras.DeviceNode(TestCameras.One, Guid.Parse(camera.id!)));
    s.Db.DevicePlacements.AddRange(
      new DBDevicePlacement
      {
        object_id = Guid.Parse(reference.id!),
        device_id = TestCameras.One,
        is_reference = true,
      },
      new DBDevicePlacement
      {
        object_id = Guid.Parse(picture.id!),
        device_id = TestCameras.One,
        is_reference = false,
      });
    await s.Db.SaveChangesAsync();
    await Grant(s.Db, picture, AliceName, RightActions.View);

    var visible = await AssertParity(s, Caller(AliceName));

    Assert.Contains(picture.id!, visible);
    Assert.DoesNotContain(camera.id!, visible);
    Assert.DoesNotContain(reference.id!, visible);
  }

  [Fact]
  public async Task AReferenceReplicaAnchorsTheDeviceAndItsPartsButNotItsPlainChildren()
  {
    var s = Create();
    var site = await Node(s.Map, SiteName);
    var camera = await Node(s.Map, CameraName, site.id);
    var part = await Node(s.Map, PartName, camera.id);
    var plainChild = await Node(s.Map, PlainChildName, camera.id);
    var plan = await Node(s.Map, PlanName);
    var reference = await Node(s.Map, CameraName, plan.id, ownerId: camera.id);

    await s.Db.DeviceNodes.AddRangeAsync(
      TestCameras.DeviceNode(TestCameras.One, Guid.Parse(camera.id!)),
      new DBDeviceNode
      {
        object_id = Guid.Parse(part.id!),
        source_kind = DeviceObjectId.CameraSource,
        source_id = TestCameras.One,
        part_kind = DeviceObjectId.DigitalInputPart,
        part_token = "1",
      });
    s.Db.DevicePlacements.Add(new DBDevicePlacement
    {
      object_id = Guid.Parse(reference.id!),
      device_id = TestCameras.One,
      is_reference = true,
    });
    await s.Db.SaveChangesAsync();
    // A grant on the space where the reference replica stands reaches the replica and, through
    // the anchor, the canonical camera and its parts -- but not an ordinary child of the camera.
    await Grant(s.Db, plan, OperatorsRole, RightActions.View);

    var visible = await AssertParity(s, Caller(null, OperatorsRole));

    Assert.Contains(reference.id!, visible);
    Assert.Contains(camera.id!, visible);
    Assert.Contains(part.id!, visible);
    Assert.DoesNotContain(plainChild.id!, visible);
  }

  [Fact]
  public async Task AGeoPictureAnchorsTheWholePanelFamily()
  {
    var s = Create();
    var plan = await Node(s.Map, PlanName);
    var (panel, zone) = await PanelAsync(s);
    var picture = await Node(s.Map, PanelName, plan.id, ownerId: panel.id);
    s.Db.GeoObjects.Add(new DBGeoObject
    {
      id = Guid.Parse(picture.id!),
      figure = new NetTopologySuite.Geometries.Point(0, 0),
    });
    await s.Db.SaveChangesAsync();
    // A grant on the plan where the panel is drawn reaches the canonical panel and its zone:
    // a panel has no reference placement, so any picture with geometry is the anchor.
    await Grant(s.Db, plan, OperatorsRole, RightActions.View);

    var visible = await AssertParity(s, Caller(null, OperatorsRole));

    Assert.Contains(picture.id!, visible);
    Assert.Contains(panel.id!, visible);
    Assert.Contains(zone.id!, visible);
  }

  [Fact]
  public async Task ADiagramPictureOfAPanelAnchorsNothing()
  {
    var s = Create();
    var plan = await Node(s.Map, PlanName);
    var (panel, zone) = await PanelAsync(s);
    // The same picture without geometry: a drawing on a diagram names no place.
    var picture = await Node(s.Map, PanelName, plan.id, ownerId: panel.id);
    await Grant(s.Db, plan, OperatorsRole, RightActions.View);

    var visible = await AssertParity(s, Caller(null, OperatorsRole));

    Assert.Contains(picture.id!, visible);
    Assert.DoesNotContain(panel.id!, visible);
    Assert.DoesNotContain(zone.id!, visible);
  }

  [Fact]
  public async Task OpenModeClosesANodeOnAForeignOrEditOnlyRow()
  {
    var s = Create();
    var openSpace = await Node(s.Map, SiteName);
    var closedSpace = await Node(s.Map, BuildingName);
    var camera = await Node(s.Map, CameraName, closedSpace.id);
    await s.Rights.SetModeAsync(RightsMode.Open, default);
    await Grant(s.Db, closedSpace, AliceName, RightActions.Edit);

    var bob = await AssertParity(s, Caller(BobName));
    Assert.Contains(openSpace.id!, bob);
    Assert.DoesNotContain(closedSpace.id!, bob);
    Assert.DoesNotContain(camera.id!, bob);

    // Alice's row is edit-only: in open mode it closes the node without granting view, so her
    // own row hides the space from her as well.
    var alice = await AssertParity(s, Caller(AliceName));
    Assert.Contains(openSpace.id!, alice);
    Assert.DoesNotContain(closedSpace.id!, alice);
    Assert.DoesNotContain(camera.id!, alice);
  }

  [Fact]
  public async Task EnforcedModeIgnoresRowsThatDoNotGrantView()
  {
    var s = Create();
    var building = await Node(s.Map, BuildingName);
    await Grant(s.Db, building, AliceName, RightActions.Edit);

    Assert.Empty(await AssertParity(s, Caller(BobName)));
    Assert.Empty(await AssertParity(s, Caller(AliceName)));
  }

  [Fact]
  public async Task AnonymousSeesOnlyTheOpenUnrightedNodes()
  {
    var s = Create();
    var openSpace = await Node(s.Map, SiteName);
    var closedSpace = await Node(s.Map, BuildingName);
    await Grant(s.Db, closedSpace, AliceName, RightActions.View);

    await s.Rights.SetModeAsync(RightsMode.Open, default);
    var open = await AssertParity(s, CallerContext.Anonymous);
    Assert.Contains(openSpace.id!, open);
    Assert.DoesNotContain(closedSpace.id!, open);

    await s.Rights.SetModeAsync(RightsMode.Enforced, default);
    Assert.Empty(await AssertParity(s, CallerContext.Anonymous));
  }

  [Fact]
  public async Task AdminAndUnrestrictedSeeEverything()
  {
    var s = Create();
    var building = await Node(s.Map, BuildingName);
    await Grant(s.Db, building, AliceName, RightActions.View);

    var admin = await AssertParity(s, Caller(AnyUserName, AdminRole));
    var unrestricted = await AssertParity(s, new CallerContext(AnyUserName, [], Unrestricted: true));

    Assert.Single(admin);
    Assert.Single(unrestricted);
  }

  [Fact]
  public async Task AParentGrantStaysEvenWhenTheOwnerPathHasForeignRows()
  {
    var s = Create();
    var parent = await Node(s.Map, BuildingName);
    var owner = await Node(s.Map, PlanName);
    var node = await Node(s.Map, CameraName, parent.id, owner.id);
    await Grant(s.Db, parent, AliceName, RightActions.View);
    await Grant(s.Db, owner, BobName, RightActions.View);

    var alice = await AssertParity(s, Caller(AliceName));
    Assert.Contains(node.id!, alice);

    // Bob is granted on the owner path, so he sees it too; a foreign row on the other path does
    // not close a node that is already granted.
    var bob = await AssertParity(s, Caller(BobName));
    Assert.Contains(node.id!, bob);
  }

  [Fact]
  public async Task ACycleInParentAndOwnerEdgesTerminatesAndMatchesTheWalk()
  {
    var s = Create();
    var first = await Node(s.Map, BuildingName);
    var second = await Node(s.Map, PlanName, parentId: first.id);
    // owner of the first points back at the second: first -> parent second, second -> owner first.
    s.Db.Markers.Single(m => m.id == Guid.Parse(first.id!)).owner_id = Guid.Parse(second.id!);
    await s.Db.SaveChangesAsync();
    await Grant(s.Db, second, AliceName, RightActions.View);

    var alice = await AssertParity(s, Caller(AliceName));
    Assert.Contains(first.id!, alice);
    Assert.Contains(second.id!, alice);
  }

  [Fact]
  public async Task ADanglingParentStopsTheWalkWithoutThrowing()
  {
    var s = Create();
    var orphan = await Node(s.Map, BuildingName);
    s.Db.Markers.Single(m => m.id == Guid.Parse(orphan.id!)).parent_id = Guid.NewGuid();
    await s.Db.SaveChangesAsync();
    await Grant(s.Db, orphan, AliceName, RightActions.View);

    var alice = await AssertParity(s, Caller(AliceName));
    Assert.Contains(orphan.id!, alice);
    Assert.Empty(await AssertParity(s, Caller(BobName)));
  }

  [Fact]
  public async Task ParityHoldsOnALargerRandomTree()
  {
    var s = Create();
    var root = await Node(s.Map, SiteName);
    var random = new Random(20261202);
    var nodes = new List<BaseMarkerDTO> { root };

    const int spaces = 10;
    const int cameras = 20;
    const int pictures = 10;
    for (var i = 0; i < spaces; i++)
      nodes.Add(await Node(s.Map, $"{BuildingName}-{i}", root.id));

    for (var i = 0; i < cameras; i++)
      nodes.Add(await Node(s.Map, $"{CameraName}-{i}", nodes[1 + random.Next(spaces)].id));

    for (var i = 0; i < pictures; i++)
    {
      var owner = nodes[1 + spaces + random.Next(cameras)];
      nodes.Add(await Node(s.Map, $"{CameraName}-picture-{i}",
        nodes[1 + random.Next(spaces)].id, ownerId: owner.id));
    }

    var subjects = new[] { AliceName, BobName, OperatorsRole };
    foreach (var node in nodes.OrderBy(_ => random.Next()).Take(6))
      await Grant(s.Db, node, subjects[random.Next(subjects.Length)], RightActions.View);
    foreach (var node in nodes.OrderBy(_ => random.Next()).Take(3))
      await Grant(s.Db, node, BobName, RightActions.Edit);

    foreach (var caller in new[]
             {
               Caller(AliceName),
               Caller(BobName),
               Caller(null, OperatorsRole),
               CallerContext.Anonymous,
             })
    {
      await AssertParity(s, caller);
    }

    await s.Rights.SetModeAsync(RightsMode.Open, default);
    foreach (var caller in new[] { Caller(AliceName), Caller(BobName), CallerContext.Anonymous })
      await AssertParity(s, caller);
  }
}
