using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using NetTopologySuite.Geometries;
using VmsMap.Db;
using VmsMap.Domain;

namespace VmsMap.Tests;

// Rights are rows on tree nodes, inherited downwards; a replica also follows its owner. These
// tests run on the in-memory provider, so they exercise the walk itself, not a PostgreSQL CTE.
public class RightsServiceTests
{
  // The fixtures these tests share. The node names are labels the tests never assert; the users
  // and roles are the subjects the rights cases agree on.
  private const string BuildingName = "building";
  private const string FloorName = "floor";
  private const string CameraNodeName = "camera";
  private const string PlanName = "plan";
  private const string AliceName = "alice";
  private const string BobName = "bob";
  private const string AnyUserName = "anyone";
  private const string AdminRole = "admin";
  private const string OperatorsRole = "operators";
  private const string GuardsRole = "guards";
  private const string PanelSource = "fire_panel";
  private const string PanelSourceId = "11111111-1111-1111-1111-111111111111";
  private const string PanelName = "panel";
  private const string ZoneName = "zone";
  private const string ZoneToken = "1";
  private const string PointName = "panel point";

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

  private static async Task<(string Panel, string Zone)> PanelAsync(
    Services s, BaseMarkerDTO space, bool withGeometry)
  {
    var panel = DeviceObjectId.For(DeviceObjectId.FirePanelSource, PanelSourceId, DeviceObjectId.DevicePart, string.Empty);
    var zone = DeviceObjectId.For(DeviceObjectId.FirePanelSource, PanelSourceId, DeviceObjectId.ZonePart, ZoneToken);

    await s.Map.UpdateHierarchyAsync([
      new BaseMarkerDTO { id = panel, name = PanelName },
      new BaseMarkerDTO { id = zone, parent_id = panel, name = ZoneName },
    ]);
    s.Db.DeviceNodes.AddRange(
      new DBDeviceNode
      {
        object_id = Guid.Parse(panel),
        source_kind = PanelSource,
        source_id = PanelSourceId,
        part_kind = DeviceObjectId.DevicePart,
      },
      new DBDeviceNode
      {
        object_id = Guid.Parse(zone),
        source_kind = PanelSource,
        source_id = PanelSourceId,
        part_kind = DeviceObjectId.ZonePart,
        part_token = ZoneToken,
      });

    var replica = Guid.NewGuid();
    await s.Map.UpdateHierarchyAsync([
      new BaseMarkerDTO
      {
        id = replica.ToString(),
        parent_id = space.id,
        owner_id = panel,
        name = PointName,
      },
    ]);
    if (withGeometry)
    {
      s.Db.GeoObjects.Add(new DBGeoObject
      {
        id = replica,
        figure = new Point(0, 0) { SRID = 4326 },
      });
    }

    await s.Db.SaveChangesAsync();
    return (panel, zone);
  }

  private static Task<HashSet<string>> rightsAllowed(
    Services s, IReadOnlyCollection<string> ids, string action, CallerContext caller) =>
    s.Rights.AllowedAsync(ids, action, caller, default);

  [Fact]
  public async Task AViewGrantOnAnAncestorCoversTheWholeSubtree()
  {
    var s = Create();
    var building = await Node(s.Map, BuildingName);
    var floor = await Node(s.Map, FloorName, building.id);
    var camera = await Node(s.Map, CameraNodeName, floor.id);
    await Grant(s.Db, building, OperatorsRole, RightActions.View);

    var subtreeIds = new[] { building.id!, floor.id!, camera.id! };
    var visible = await s.Rights.VisibleAsync(
      subtreeIds, Caller(null, OperatorsRole), default);

    Assert.Equal(subtreeIds.Length, visible.Count);
    Assert.Empty(await s.Rights.VisibleAsync(
      subtreeIds, Caller(BobName), default));
  }

  [Fact]
  public async Task AReplicaFollowsItsOwner()
  {
    var s = Create();
    var camera = await Node(s.Map, CameraNodeName);
    var plan = await Node(s.Map, PlanName);
    var picture = await Node(s.Map, CameraNodeName, plan.id, ownerId: camera.id);
    await Grant(s.Db, camera, AliceName, RightActions.View);

    var visible = await s.Rights.VisibleAsync([picture.id!], Caller(AliceName), default);

    Assert.Contains(picture.id!, visible);
    Assert.Empty(await s.Rights.VisibleAsync([picture.id!], Caller(BobName), default));
  }

  [Fact]
  public async Task AGeographicReplicaOfAPanelAnchorsThePanelAndItsZones()
  {
    var s = Create();
    var building = await Node(s.Map, BuildingName);
    var space = await Node(s.Map, PlanName, building.id);
    var (panel, zone) = await PanelAsync(s, space, withGeometry: true);
    await Grant(s.Db, building, AliceName, RightActions.View);

    var visible = await s.Rights.VisibleAsync([panel, zone], Caller(AliceName), default);

    Assert.Contains(panel, visible);
    Assert.Contains(zone, visible);
    Assert.Empty(await s.Rights.VisibleAsync([panel, zone], Caller(BobName), default));
  }

  [Fact]
  public async Task OneGeographicReplicaIsEnoughForTheWholePanel()
  {
    var s = Create();
    var first = await Node(s.Map, BuildingName);
    var firstSpace = await Node(s.Map, PlanName, first.id);
    var second = await Node(s.Map, "other building");
    var secondSpace = await Node(s.Map, "other plan", second.id);
    var (panel, zone) = await PanelAsync(s, firstSpace, withGeometry: true);
    var secondPoint = Guid.NewGuid();
    await s.Map.UpdateHierarchyAsync([
      new BaseMarkerDTO
      {
        id = secondPoint.ToString(),
        parent_id = secondSpace.id,
        owner_id = panel,
        name = "second point",
      },
    ]);
    s.Db.GeoObjects.Add(new DBGeoObject
    {
      id = secondPoint,
      figure = new Point(0, 0) { SRID = 4326 },
    });
    await s.Db.SaveChangesAsync();

    // The grant is on the second space only; the first replica must not be needed.
    await Grant(s.Db, second, AliceName, RightActions.View);

    var visible = await s.Rights.VisibleAsync([panel, zone], Caller(AliceName), default);

    Assert.Contains(panel, visible);
    Assert.Contains(zone, visible);
  }

  [Fact]
  public async Task ADiagramReplicaOfAPanelIsNotAnAnchor()
  {
    var s = Create();
    var building = await Node(s.Map, BuildingName);
    var space = await Node(s.Map, PlanName, building.id);
    var (panel, zone) = await PanelAsync(s, space, withGeometry: false);
    await Grant(s.Db, building, AliceName, RightActions.View);

    Assert.Empty(await s.Rights.VisibleAsync([panel, zone], Caller(AliceName), default));
    Assert.DoesNotContain(panel, (await s.Rights.GetEffectiveAsync(Caller(AliceName), default))
      .Select(n => n.object_id));
  }

  [Fact]
  public async Task OpenModeMakesAnUnrightedNodeVisibleAndARowClosesIt()
  {
    var s = Create();
    var building = await Node(s.Map, BuildingName);
    var camera = await Node(s.Map, CameraNodeName, building.id);
    await s.Rights.SetModeAsync(RightsMode.Open, default);

    Assert.Contains(building.id!, await s.Rights.VisibleAsync([building.id!], Caller(BobName), default));

    await Grant(s.Db, building, AliceName, RightActions.View);

    Assert.Empty(await s.Rights.VisibleAsync([building.id!, camera.id!], Caller(BobName), default));
    Assert.Contains(camera.id!, await s.Rights.VisibleAsync([camera.id!], Caller(AliceName), default));
  }

  [Fact]
  public async Task AdminAndUnrestrictedBypassEveryRow()
  {
    var s = Create();
    var node = await Node(s.Map, BuildingName);

    Assert.Contains(node.id!, await s.Rights.VisibleAsync(
      [node.id!], Caller(AnyUserName, AdminRole), default));
    Assert.Contains(node.id!, await s.Rights.VisibleAsync(
      [node.id!], new CallerContext(AnyUserName, [], Unrestricted: true), default));
  }

  [Fact]
  public async Task IsAllowedChecksTheRequestedAction()
  {
    var s = Create();
    var camera = await Node(s.Map, CameraNodeName);
    await Grant(s.Db, camera, AliceName, RightActions.View, RightActions.ViewLive);

    Assert.True(await s.Rights.IsAllowedAsync(
      camera.id!, RightActions.ViewLive, Caller(AliceName), default));
    Assert.False(await s.Rights.IsAllowedAsync(
      camera.id!, RightActions.Ptz, Caller(AliceName), default));
  }

  [Fact]
  public async Task AcknowledgeIsInheritedLikeAnyOtherAction()
  {
    var s = Create();
    var building = await Node(s.Map, BuildingName);
    var floor = await Node(s.Map, FloorName, building.id);
    await Grant(s.Db, building, GuardsRole, RightActions.Acknowledge);

    // The batch form is the one a list uses; it must agree with the single check.
    var allowed = await rightsAllowed(s, [floor.id!], RightActions.Acknowledge, Caller(null, GuardsRole));
    Assert.Contains(floor.id!, allowed);

    Assert.True(await s.Rights.IsAllowedAsync(
      floor.id!, RightActions.Acknowledge, Caller(null, GuardsRole), default));
    Assert.False(await s.Rights.IsAllowedAsync(
      floor.id!, RightActions.Acknowledge, Caller(AliceName), default));
  }

  [Fact]
  public async Task AdminBypassesTheAcknowledgeRowsToo()
  {
    var s = Create();
    var node = await Node(s.Map, BuildingName);

    var allowed = await rightsAllowed(
      s, [node.id!], RightActions.Acknowledge, Caller(AnyUserName, AdminRole));
    Assert.Contains(node.id!, allowed);
  }

  [Fact]
  public async Task InOpenModeAcknowledgeFollowsTheSameSwitchAsView()
  {
    var s = Create();
    var node = await Node(s.Map, BuildingName);

    await s.Rights.SetModeAsync(RightsMode.Open, default);
    Assert.Contains(node.id!, await rightsAllowed(
      s, [node.id!], RightActions.Acknowledge, Caller(AliceName)));

    await s.Rights.SetModeAsync(RightsMode.Enforced, default);
    Assert.Empty(await rightsAllowed(s, [node.id!], RightActions.Acknowledge, Caller(AliceName)));
  }

  [Fact]
  public async Task EffectiveRightsExpandDownTheTreeAndNameTheCamera()
  {
    var s = Create();
    var building = await Node(s.Map, BuildingName);
    var camera = await Node(s.Map, CameraNodeName, building.id);
    s.Db.DeviceNodes.Add(TestCameras.DeviceNode(TestCameras.One, Guid.Parse(camera.id!)));
    s.Db.DevicePlacements.Add(new DBDevicePlacement
    {
      object_id = Guid.Parse(camera.id!),
      device_id = TestCameras.One,
      is_reference = true,
    });
    await s.Db.SaveChangesAsync();
    await Grant(s.Db, building, OperatorsRole, RightActions.View, RightActions.ViewLive);

    var effective = await s.Rights.GetEffectiveAsync(Caller(null, OperatorsRole), default);

    const int rightedNodes = 2; // the building and the camera, one entry each
    Assert.Equal(rightedNodes, effective.Count);
    Assert.Contains(effective, n => n.object_id == camera.id && n.camera_id == TestCameras.One
      && n.actions.Contains(RightActions.ViewLive));
    Assert.Contains(effective, n => n.object_id == building.id && n.camera_id is null);
    Assert.Empty(await s.Rights.GetEffectiveAsync(Caller(BobName), default));
  }

  [Fact]
  public async Task EffectiveRightsIncludeReplicasOfARightedNode()
  {
    var s = Create();
    var camera = await Node(s.Map, CameraNodeName);
    var plan = await Node(s.Map, PlanName);
    var picture = await Node(s.Map, CameraNodeName, plan.id, ownerId: camera.id);
    await Grant(s.Db, camera, AliceName, RightActions.View);

    var effective = await s.Rights.GetEffectiveAsync(Caller(AliceName), default);

    Assert.Contains(effective, n => n.object_id == picture.id);
  }

  [Fact]
  public async Task ModeIsStoredAndStartsEnforced()
  {
    var s = Create();

    Assert.Equal(RightsMode.Enforced, await s.Rights.GetModeAsync(default));

    await s.Rights.SetModeAsync(RightsMode.Open, default);
    Assert.Equal(RightsMode.Open, await s.Rights.GetModeAsync(default));

    await s.Rights.SetModeAsync(RightsMode.Enforced, default);
    Assert.Equal(RightsMode.Enforced, await s.Rights.GetModeAsync(default));
  }

  [Fact]
  public async Task ControlDoesNotImplyLiveView()
  {
    var s = Create();
    var node = await Node(s.Map, BuildingName);
    await Grant(s.Db, node, AliceName, RightActions.Control);

    Assert.True(await s.Rights.IsAllowedAsync(
      node.id!, RightActions.Control, Caller(AliceName), default));
    Assert.False(await s.Rights.IsAllowedAsync(
      node.id!, RightActions.ViewLive, Caller(AliceName), default));
    Assert.False(await s.Rights.IsAllowedAsync(
      node.id!, RightActions.View, Caller(AliceName), default));
  }

  [Fact]
  public async Task AViewLiveGrantOnAnAncestorReachesADeviceThroughItsReferenceReplica()
  {
    var s = Create();
    var building = await Node(s.Map, BuildingName);
    var floor = await Node(s.Map, FloorName, building.id);
    // The canonical node stands under its server, where the building cannot be reached; the
    // reference replica stands on the floor, and the anchor walk goes up from there.
    var camera = await Node(s.Map, CameraNodeName);
    var reference = await Node(s.Map, CameraNodeName, floor.id, ownerId: camera.id);
    await s.Db.DeviceNodes.AddAsync(
      TestCameras.DeviceNode(TestCameras.One, Guid.Parse(camera.id!)));
    s.Db.DevicePlacements.Add(new DBDevicePlacement
    {
      object_id = Guid.Parse(reference.id!),
      device_id = TestCameras.One,
      is_reference = true,
    });
    await s.Db.SaveChangesAsync();
    await Grant(s.Db, building, OperatorsRole, RightActions.ViewLive);

    var allowed = await rightsAllowed(s, [camera.id!], RightActions.ViewLive, Caller(null, OperatorsRole));

    Assert.Contains(camera.id!, allowed);
    Assert.False(await s.Rights.IsAllowedAsync(
      camera.id!, RightActions.Control, Caller(null, OperatorsRole), default));
  }

  [Fact]
  public async Task EffectiveRightsNameTheCameraUnderAViewLiveGrantOnAnAncestor()
  {
    var s = Create();
    var building = await Node(s.Map, BuildingName);
    var floor = await Node(s.Map, FloorName, building.id);
    var camera = await Node(s.Map, CameraNodeName);
    var reference = await Node(s.Map, CameraNodeName, floor.id, ownerId: camera.id);
    await s.Db.DeviceNodes.AddAsync(
      TestCameras.DeviceNode(TestCameras.One, Guid.Parse(camera.id!)));
    s.Db.DevicePlacements.Add(new DBDevicePlacement
    {
      object_id = Guid.Parse(reference.id!),
      device_id = TestCameras.One,
      is_reference = true,
    });
    await s.Db.SaveChangesAsync();
    await Grant(s.Db, building, OperatorsRole, RightActions.ViewLive);

    var effective = await s.Rights.GetEffectiveAsync(Caller(null, OperatorsRole), default);

    // The wall's scope is built from exactly this: the camera's id under a view_live grant.
    Assert.Contains(effective, n => n.object_id == camera.id
      && n.camera_id == TestCameras.One
      && n.actions.Contains(RightActions.ViewLive));
  }

  [Fact]
  public void AContainerOffersBothWatchingAndGuarding()
  {
    var actions = RightActions.For(NodeKind.Space);

    Assert.Contains(RightActions.ViewLive, actions);
    Assert.Contains(RightActions.Control, actions);
  }
}
