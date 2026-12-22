using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Grpc.Core;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using VmsMap.Adapter;
using VmsMap.Clients;
using VmsMap.Db;
using VmsMap.Demo;
using VmsMap.Domain;
using VmsMap.Domain.Arming;
using VmsMap.Grpc;
using VmsMap.PubSub;
using MapProto = Vms.Map;

namespace VmsMap.Tests;

// The registry's second kind of row. A device is one node (`part_kind = 'device'`); its parts are
// nodes of their own under it. Only the device row makes a camera: a part is a different kind, is
// not named by the camera lookup, and carries no camera id in the rights answer -- while its
// states and events are read like any other node's, with no geometry anywhere.
public class DeviceNodeTests
{
  // The fixtures these tests share. The names are labels, the server id is the catalog's, and the
  // states are the two vocabulary values the read path answers with.
  private const string AliceName = "alice";
  private const string AdminRole = "admin";
  private const string ServerId = "srv";
  private const string CameraNodeName = "camera";
  private const string PartOneToken = "1";
  private const string SensorOpenState = "SENSOR_OPEN";
  private const string AlarmState = "ALARM";

  private sealed class TestCatalog : ICameraCatalog
  {
    public Task<CameraInfo?> GetAsync(string cameraId, CancellationToken ct) =>
      Task.FromResult<CameraInfo?>(new CameraInfo(cameraId, "camera " + cameraId, ServerId));

    public Task<List<CameraInfo>> ListAsync(string? serverId, CancellationToken ct) =>
      Task.FromResult(new List<CameraInfo>());
  }

  private sealed class TestNotifier : IMapConfigNotifier
  {
    public Task PublishAsync(
      IReadOnlyCollection<string> objectIds, IReadOnlyCollection<string> cameraIds, CancellationToken ct) =>
      Task.CompletedTask;
  }

  private sealed class TestRightsNotifier : IRightsVersionNotifier
  {
    public Task BumpAsync(CancellationToken ct) => Task.CompletedTask;
  }

  private sealed class TestContext : ServerCallContext
  {
    protected override string MethodCore => "test";
    protected override string HostCore => "localhost";
    protected override string PeerCore => "peer";
    protected override DateTime DeadlineCore => DateTime.MaxValue;
    protected override Metadata RequestHeadersCore => [];
    protected override CancellationToken CancellationTokenCore => CancellationToken.None;
    protected override Metadata ResponseTrailersCore => [];
    protected override Status StatusCore { get; set; }
    protected override WriteOptions? WriteOptionsCore { get; set; }
    protected override AuthContext AuthContextCore => new(null, new Dictionary<string, List<AuthProperty>>());

    protected override ContextPropagationToken CreatePropagationTokenCore(ContextPropagationOptions? options) =>
      throw new NotSupportedException();

    protected override Task WriteResponseHeadersAsyncCore(Metadata responseHeaders) => Task.CompletedTask;
  }

  private sealed record Services(
    VmsMapDbContext Db, MapDb Map, StatesUpdateService States, CameraNodeService Nodes, MapServiceImpl Grpc);

  private static Services Create(bool cameraArmed = false)
  {
    var options = new DbContextOptionsBuilder<VmsMapDbContext>()
      .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
      .Options;

    var db = new VmsMapDbContext(options);
    var map = new MapDb(db);
    var stateService = new StateService(db);
    var states = new StatesUpdateService(stateService, map, db);
    var levels = new LevelService(db);
    var trackService = new TrackService(db, levels);
    var geo = new GeoService(db, levels);
    var tracks = new TracksUpdateService(map, trackService, geo);
    var updates = new MapUpdateService(db, map, tracks, states);
    var rights = new RightsService(db);
    var spatial = new SpatialDb(db, map, updates, geo, new TestCatalog(), TestWiring.DevicesForCameras(), new TestNotifier(), TestWiring.CameraArming(db, map));
    var nodes = TestWiring.DeviceNodes(db, map, updates);

    var events = new EventsService(db, map);
    var grpc = new MapServiceImpl(
      db, map, updates, geo, levels, trackService, states, stateService,
      events, new EventsWriter(db, events), new ValuesService(db), tracks,
      new DiagramService(db), new DiagramTypeService(db), new RightService(db), rights,
      new TestRightsNotifier(), new VisualService(db), new FileService(db), spatial,
      null!,
      new DemoSeeder(
        db, updates, new DiagramService(db), new DiagramTypeService(db), levels, states,
        new RightService(db), geo, new FileService(db), new VisualService(db), spatial,
        new TestCatalog(), TestWiring.DeviceNodes(db, map, updates), TestWiring.ObjectSettings(db),
        TestWiring.DeviceDiagrams(db, map, updates, geo)),
      TestWiring.Arming(db, new TestCameraState(cameraArmed)),
      TestWiring.NodeArming(db, map, cameraState: new TestCameraState(cameraArmed)),
      null!, // the settings card has its own tests
      TestWiring.ControlObjects(db, rights),
      TestWiring.Alarms(db, map, states),
      // The attach RPC is not exercised here; the diagram service has its own tests.
      null!,
      new VmsMap.Domain.Context.ContextScopeQuery(db),
      null!, // the context table has its own tests
      null!, // capabilities have their own tests
      null!); // the command service has its own tests

    return new Services(db, map, states, nodes, grpc);
  }

  private static MapProto.Caller Admin() => new() { Roles = { AdminRole } };

  private sealed record Device(string CameraId, BaseMarkerDTO CameraNode, string DigitalInput, string Relay);

  private static async Task<Device> SeedDeviceAsync(Services s, string cameraId = TestCameras.One)
  {
    var cameraNode = Guid.Parse(CameraObjectId.For(cameraId));
    await s.Map.UpdateHierarchyAsync([new BaseMarkerDTO { id = cameraNode.ToString(), name = CameraNodeName }]);

    var input = Guid.Parse(DeviceObjectId.For(
      DeviceObjectId.CameraSource, cameraId, DeviceObjectId.DigitalInputPart, PartOneToken));
    var relay = Guid.Parse(DeviceObjectId.For(
      DeviceObjectId.CameraSource, cameraId, DeviceObjectId.RelayPart, PartOneToken));
    await s.Map.UpdateHierarchyAsync([
      new BaseMarkerDTO { id = input.ToString(), parent_id = cameraNode.ToString(), name = "input 1" },
      new BaseMarkerDTO { id = relay.ToString(), parent_id = cameraNode.ToString(), name = "relay 1" },
    ]);

    s.Db.DeviceNodes.Add(TestCameras.DeviceNode(cameraId, cameraNode));
    s.Db.DeviceNodes.Add(new DBDeviceNode
    {
      object_id = input,
      source_kind = DeviceObjectId.CameraSource,
      source_id = cameraId,
      part_kind = DeviceObjectId.DigitalInputPart,
      part_token = PartOneToken,
    });
    s.Db.DeviceNodes.Add(new DBDeviceNode
    {
      object_id = relay,
      source_kind = DeviceObjectId.CameraSource,
      source_id = cameraId,
      part_kind = DeviceObjectId.RelayPart,
      part_token = PartOneToken,
    });
    await s.Db.SaveChangesAsync();

    return new Device(cameraId, new BaseMarkerDTO { id = cameraNode.ToString() }, input.ToString(), relay.ToString());
  }

  [Fact]
  public void ACameraHasOneDerivationWhateverTheSpelling()
  {
    Assert.Equal(
      CameraObjectId.For(TestCameras.One),
      DeviceObjectId.For(
        DeviceObjectId.CameraSource, TestCameras.One, DeviceObjectId.DevicePart, string.Empty));

    Assert.NotEqual(
      CameraObjectId.For(TestCameras.One),
      DeviceObjectId.For(
        DeviceObjectId.CameraSource, TestCameras.One, DeviceObjectId.DigitalInputPart, PartOneToken));
  }

  [Fact]
  public async Task APartIsNotTheCameraAnywhere()
  {
    var s = Create();
    var device = await SeedDeviceAsync(s);

    var ids = new[] { device.CameraNode.id!, device.DigitalInput, device.Relay };

    var cameras = await CameraIdLookup.ResolveAsync(s.Db, ids, CancellationToken.None);
    Assert.Equal(device.CameraId, cameras[device.CameraNode.id!]);
    Assert.False(cameras.ContainsKey(device.DigitalInput));
    Assert.False(cameras.ContainsKey(device.Relay));

    var kinds = await NodeKindLookup.ResolveAsync(s.Db, ids, CancellationToken.None);
    Assert.Equal(NodeKind.Camera, kinds[device.CameraNode.id!]);
    Assert.Equal(NodeKind.Part, kinds[device.DigitalInput]);
    Assert.Equal(NodeKind.Part, kinds[device.Relay]);

    // A right granted on the device flows down to its parts, but only the device row names a
    // camera: the parts are not "the camera" to a reader of the rights answer.
    await s.Db.Rights.AddRangeAsync(
      new DBRight { object_id = Guid.Parse(device.CameraNode.id!), subject = AliceName, action = RightActions.View },
      new DBRight { object_id = Guid.Parse(device.DigitalInput), subject = AliceName, action = RightActions.View });
    await s.Db.SaveChangesAsync();

    var effective = await new RightsService(s.Db).GetEffectiveAsync(
      new CallerContext(AliceName, [], false), CancellationToken.None);

    Assert.Equal(
      device.CameraId,
      effective.Single(n => n.object_id == device.CameraNode.id).camera_id);
    Assert.Null(effective.Single(n => n.object_id == device.DigitalInput).camera_id);
    Assert.Null(effective.Single(n => n.object_id == device.Relay).camera_id);
  }

  [Fact]
  public async Task APartWithoutGeometryIsReadLikeAnyNode()
  {
    var s = Create();
    var device = await SeedDeviceAsync(s);

    await s.States.UpdateStates([
      new ObjectStateDTO { id = device.DigitalInput, states = [SensorOpenState] }
    ]);
    await new EventsService(s.Db, s.Map).InsertManyAsync([
      new EventDTO
      {
        id = Guid.NewGuid().ToString(),
        object_id = device.DigitalInput,
        event_name = "sensor",
        timestamp = DateTime.UtcNow,
        param0 = "open",
      },
    ]);

    var states = await s.Grpc.GetVisualStates(new MapProto.GetStatesRequest
    {
      Ids = { device.DigitalInput },
      Caller = Admin(),
    }, new TestContext());
    Assert.Contains(states.States, state => state.Id == device.DigitalInput && state.States.Contains(SensorOpenState));

    var events = await s.Grpc.GetEventsByFilter(new MapProto.GetEventsByFilterRequest
    {
      Objects = { device.DigitalInput },
      Caller = Admin(),
    }, new TestContext());
    Assert.Single(events.Events);
    Assert.Equal(device.DigitalInput, events.Events.First().ObjectId);

    // No pictures, no geometry: the node is readable without either.
    Assert.Empty(await s.Db.GeoObjects.Where(g => g.id == Guid.Parse(device.DigitalInput)).ToListAsync());
    Assert.Empty(await s.Db.DevicePlacements.Where(p => p.object_id == Guid.Parse(device.DigitalInput)).ToListAsync());
  }

  [Fact]
  public async Task ADeviceIsAllowedWhatItsReferenceReplicaIsAllowed()
  {
    var s = Create();
    var device = await SeedDeviceAsync(s);
    var camera = Guid.Parse(device.CameraNode.id!);

    // The server node and the space the camera is drawn in; the reference replica stands there.
    var server = Guid.Parse(ServerNodeId.For(ServerId));
    await s.Map.UpdateHierarchyAsync([
      new BaseMarkerDTO { id = server.ToString(), name = ServerId },
      new BaseMarkerDTO { id = camera.ToString(), parent_id = server.ToString(), name = CameraNodeName },
    ]);
    var space = Guid.NewGuid();
    var replica = Guid.NewGuid();
    await s.Map.UpdateHierarchyAsync([
      new BaseMarkerDTO { id = space.ToString(), name = "yard" },
      new BaseMarkerDTO { id = replica.ToString(), parent_id = space.ToString(),
        owner_id = camera.ToString(), name = CameraNodeName },
    ]);
    s.Db.DevicePlacements.Add(new DBDevicePlacement
    {
      object_id = replica, device_id = device.CameraId, is_reference = true,
    });
    await s.Db.Rights.AddRangeAsync(
      new DBRight { object_id = space, subject = AliceName, action = RightActions.View });
    await s.Db.SaveChangesAsync();

    var rights = new RightsService(s.Db);
    var alice = new CallerContext(AliceName, [], false);

    // The canonical node and its part stand under the server, where the space's right cannot
    // reach them; the reference replica is what carries that right to them.
    Assert.True(await rights.IsAllowedAsync(camera.ToString(), RightActions.View, alice, CancellationToken.None));
    Assert.True(await rights.IsAllowedAsync(device.DigitalInput, RightActions.View, alice, CancellationToken.None));

    // Put the right on the server instead: it reaches the camera through the canonical node.
    var noSpaceRights = Create();
    var noSpaceDevice = await SeedDeviceAsync(noSpaceRights);
    var noSpaceCamera = Guid.Parse(noSpaceDevice.CameraNode.id!);
    await noSpaceRights.Map.UpdateHierarchyAsync([
      new BaseMarkerDTO { id = server.ToString(), name = ServerId },
      new BaseMarkerDTO { id = noSpaceCamera.ToString(), parent_id = server.ToString(), name = CameraNodeName },
    ]);
    await noSpaceRights.Db.Rights.AddRangeAsync(
      new DBRight { object_id = server, subject = AliceName, action = RightActions.View });
    await noSpaceRights.Db.SaveChangesAsync();
    Assert.True(await new RightsService(noSpaceRights.Db).IsAllowedAsync(
      noSpaceCamera.ToString(), RightActions.View, alice, CancellationToken.None));

    // Without a reference replica the space's right reaches nothing, and admin bypasses it all.
    await s.Db.DevicePlacements.ForEachAsync(p => p.is_reference = false);
    await s.Db.SaveChangesAsync();
    Assert.False(await rights.IsAllowedAsync(camera.ToString(), RightActions.View, alice, CancellationToken.None));
    Assert.True(await rights.IsAllowedAsync(
      camera.ToString(), RightActions.View, new CallerContext(null, [AdminRole], false), CancellationToken.None));
  }

  [Fact]
  public async Task TheViewBelongsToTheReplicaAndTheMeaningDoesNot()
  {
    var s = Create();
    var device = await SeedDeviceAsync(s);
    var canonical = Guid.Parse(device.CameraNode.id!);

    var mapReplica = Guid.NewGuid();
    var diagramReplica = Guid.NewGuid();
    await s.Map.UpdateHierarchyAsync([
      new BaseMarkerDTO { id = mapReplica.ToString(), parent_id = canonical.ToString(),
        owner_id = canonical.ToString(), name = "camera on the map" },
      new BaseMarkerDTO { id = diagramReplica.ToString(), parent_id = canonical.ToString(),
        owner_id = canonical.ToString(), name = "camera on the diagram" },
    ]);
    // Two drawings of one camera: different on each canvas.
    s.Db.Visuals.AddRange(
      new DBVisual { object_id = mapReplica, color = "#ff0000" },
      new DBVisual { object_id = diagramReplica, color = "#0000ff" });
    await s.States.UpdateStates([
      new ObjectStateDTO { id = canonical.ToString(), states = [AlarmState] }
    ]);
    await new EventsService(s.Db, s.Map).InsertManyAsync([
      new EventDTO
      {
        id = Guid.NewGuid().ToString(),
        object_id = canonical.ToString(),
        event_name = "alarm",
        timestamp = DateTime.UtcNow,
      },
    ]);

    // The canonical node carries meaning only, never a drawing.
    Assert.False(await s.Db.Visuals.AnyAsync(v => v.object_id == canonical));
    Assert.False(await s.Db.GeoObjects.AnyAsync(g => g.id == canonical));

    var looks = await s.Db.Visuals.Where(v => v.object_id == mapReplica || v.object_id == diagramReplica)
      .ToDictionaryAsync(v => v.object_id, v => v.color);
    Assert.NotEqual(looks[mapReplica], looks[diagramReplica]);

    // The states and events are the camera's, and every replica answers with them.
    var states = await s.Grpc.GetVisualStates(new MapProto.GetStatesRequest
    {
      Ids = { mapReplica.ToString(), diagramReplica.ToString() },
      Caller = Admin(),
    }, new TestContext());
    const int replicaCount = 2; // the two replicas the request asks about
    Assert.Equal(replicaCount, states.States.Count);
    Assert.All(states.States, state => Assert.Contains(AlarmState, state.States));

    var events = await s.Grpc.GetEventsByFilter(new MapProto.GetEventsByFilterRequest
    {
      Objects = { canonical.ToString() },
      Caller = Admin(),
    }, new TestContext());
    Assert.Single(events.Events);
  }

  [Fact]
  public async Task APartsArmingIsAnsweredByItsSourceAndToken()
  {
    var s = Create(cameraArmed: true);
    var device = await SeedDeviceAsync(s);

    // The card holds the camera and the token, never the part's node id: that is the addressing the
    // answer has to accept, and the only one a fire panel or another hub could share.
    var arming = await s.Grpc.GetDevicePartArming(new MapProto.GetDevicePartArmingRequest
    {
      SourceKind = DeviceObjectId.CameraSource,
      SourceId = device.CameraId,
      PartKind = DeviceObjectId.DigitalInputPart,
      PartToken = PartOneToken,
    }, new TestContext());

    Assert.True(arming.Found);
    Assert.Equal(device.DigitalInput, arming.Arming.ObjectId);
    Assert.True(arming.Arming.Armed);
    Assert.Equal(EffectiveArmingResolver.Camera, arming.Arming.Source);
  }

  [Fact]
  public async Task AnUnregisteredPartIsNotFoundRatherThanUnarmed()
  {
    var s = Create(cameraArmed: true);
    var device = await SeedDeviceAsync(s);

    var arming = await s.Grpc.GetDevicePartArming(new MapProto.GetDevicePartArmingRequest
    {
      SourceKind = DeviceObjectId.CameraSource,
      SourceId = device.CameraId,
      PartKind = DeviceObjectId.DigitalInputPart,
      PartToken = "9",
    }, new TestContext());

    Assert.False(arming.Found);
    Assert.Null(arming.Arming);
  }

  [Fact]
  public async Task AnIncompleteAddressIsRefused()
  {
    var s = Create();

    await Assert.ThrowsAsync<RpcException>(() => s.Grpc.GetDevicePartArming(
      new MapProto.GetDevicePartArmingRequest
      {
        SourceKind = DeviceObjectId.CameraSource,
        SourceId = TestCameras.One,
        PartKind = DeviceObjectId.DigitalInputPart,
      }, new TestContext()));
  }

  [Fact]
  public async Task DeletingACameraRemovesItsParts()
  {
    var s = Create();
    var device = await SeedDeviceAsync(s);

    await s.Nodes.RemoveCameraAsync(device.CameraId, CancellationToken.None);

    var ids = new[]
    {
      Guid.Parse(device.CameraNode.id!), Guid.Parse(device.DigitalInput), Guid.Parse(device.Relay),
    };
    Assert.Empty(await s.Db.Markers.Where(m => ids.Contains(m.id)).ToListAsync());
    Assert.Empty(await s.Db.DeviceNodes.Where(n => n.source_id == device.CameraId).ToListAsync());
  }

  // A sensor placed on a plan is a replica of the part's node, and `owner_id` has no foreign key:
  // the picture has to be taken explicitly, or it outlives the part it shows.
  [Fact]
  public async Task DeletingACameraRemovesThePicturesOfItsParts()
  {
    var s = Create();
    var device = await SeedDeviceAsync(s);

    var space = Guid.NewGuid();
    await s.Map.UpdateHierarchyAsync([
      new BaseMarkerDTO { id = space.ToString(), name = "room" },
    ]);
    var picture = Guid.NewGuid();
    await s.Map.UpdateHierarchyAsync([
      new BaseMarkerDTO
      {
        id = picture.ToString(),
        parent_id = space.ToString(),
        owner_id = device.DigitalInput,
        name = "sensor picture",
      },
    ]);

    await s.Nodes.RemoveCameraAsync(device.CameraId, CancellationToken.None);

    Assert.Empty(await s.Db.Markers.Where(m => m.id == picture).ToListAsync());
    Assert.Single(await s.Db.Markers.Where(m => m.id == space).ToListAsync());
  }

  [Fact]
  public async Task RemovingADeviceRecordsAndAccumulatesItsHistorySubject()
  {
    var s = Create();
    var device = await SeedDeviceAsync(s);
    var canonical = Guid.Parse(device.CameraNode.id!);
    var oldInput = Guid.Parse(device.DigitalInput);

    await s.Nodes.RemoveCameraAsync(device.CameraId, CancellationToken.None);

    var subject = await new DeviceHistoryGate(s.Db)
      .SubjectObjectIdsAsync(DeviceObjectId.CameraSource, device.CameraId, CancellationToken.None);
    Assert.Contains(canonical, subject);
    Assert.Contains(oldInput, subject);
    Assert.Contains(Guid.Parse(device.Relay), subject);

    // The same id returns with another part set and leaves again: the ids of the old parts stay in
    // the accumulated subject, so their history is still the device's.
    const string newToken = "2";
    var newInputId = DeviceObjectId.For(
      DeviceObjectId.CameraSource, device.CameraId, DeviceObjectId.DigitalInputPart, newToken);
    await s.Nodes.Devices.EnsureDeviceAsync(
      new DeviceNodeSpec(DeviceObjectId.CameraSource, device.CameraId, CameraNodeName, ServerId),
      [new DevicePartSpec(DeviceObjectId.DigitalInputPart, newToken)],
      null, CancellationToken.None);
    await s.Nodes.RemoveCameraAsync(device.CameraId, CancellationToken.None);

    var accumulated = await new DeviceHistoryGate(s.Db)
      .SubjectObjectIdsAsync(DeviceObjectId.CameraSource, device.CameraId, CancellationToken.None);
    Assert.Contains(oldInput, accumulated);
    Assert.Contains(Guid.Parse(newInputId), accumulated);
  }

  [Fact]
  public async Task AHistoryWriterDropsEventsAndAlarmsForADeviceInTheTrash()
  {
    var s = Create();
    var device = await SeedDeviceAsync(s);
    await s.Nodes.RemoveCameraAsync(device.CameraId, CancellationToken.None);

    var events = new EventsWriter(s.Db, new EventsService(s.Db, s.Map));
    var inserted = await events.WriteAsync([
      new EventDTO
      {
        id = Guid.NewGuid().ToString(),
        object_id = device.DigitalInput,
        event_name = "sensor",
        timestamp = DateTime.UtcNow,
        param0 = SensorOpenState,
      },
    ]);
    Assert.Empty(inserted);

    var alarm = await TestWiring.Alarms(s.Db, s.Map, s.States).RaiseAsync(
      new RaiseAlarmSpec(Guid.Parse(device.DigitalInput), "sensor", "part:1"),
      CancellationToken.None);
    Assert.Equal(AlarmMove.NotFound, alarm.Move);
    Assert.Empty(await s.Db.Alarms.Where(a => a.object_id == Guid.Parse(device.DigitalInput)).ToListAsync());

    // An ordinary map node is not gated.
    var marker = new BaseMarkerDTO { name = "yard" };
    await s.Map.UpdateHierarchyAsync([marker]);
    var ordinary = await events.WriteAsync([
      new EventDTO
      {
        id = Guid.NewGuid().ToString(),
        object_id = marker.id,
        event_name = "note",
        timestamp = DateTime.UtcNow,
      },
    ]);
    Assert.Single(ordinary);
  }

  [Fact]
  public async Task PurgedHistoryLeavesATombstoneThatRejectsLateWritesUntilANodeIsLiveAgain()
  {
    var s = Create();
    var device = await SeedDeviceAsync(s);
    var canonical = Guid.Parse(device.CameraNode.id!);
    var part = Guid.Parse(device.DigitalInput);
    var events = new EventsService(s.Db, s.Map);
    await events.InsertManyAsync([
      new EventDTO
      {
        id = Guid.NewGuid().ToString(),
        object_id = canonical.ToString(),
        event_name = "device_state",
        timestamp = DateTime.UtcNow,
        param0 = "OFFLINE",
      },
    ]);

    await s.Nodes.RemoveCameraAsync(device.CameraId, CancellationToken.None);

    const int batchSize = 100;
    const int maxPurgeCalls = 10;
    MapProto.PurgeDeviceHistoryBatchResponse purge;
    var calls = 0;
    do
    {
      purge = await s.Grpc.PurgeDeviceHistoryBatch(
        new MapProto.PurgeDeviceHistoryBatchRequest
        {
          SourceKind = DeviceObjectId.CameraSource,
          SourceId = device.CameraId,
          BatchSize = batchSize,
        }, new TestContext());
      calls += 1;
    }
    while (purge.Remaining && calls < maxPurgeCalls);
    Assert.False(purge.Remaining);
    Assert.Empty(await new DeviceHistoryGate(s.Db)
      .SubjectObjectIdsAsync(DeviceObjectId.CameraSource, device.CameraId, CancellationToken.None));

    var writer = new EventsWriter(s.Db, events);
    Assert.Empty(await writer.WriteAsync([
      new EventDTO
      {
        id = Guid.NewGuid().ToString(),
        object_id = canonical.ToString(),
        event_name = "late",
        timestamp = DateTime.UtcNow,
      },
    ]));
    var alarm = await TestWiring.Alarms(s.Db, s.Map, s.States).RaiseAsync(
      new RaiseAlarmSpec(part, "sensor", "part:1"), CancellationToken.None);
    Assert.Equal(AlarmMove.NotFound, alarm.Move);

    // A restored or newly created device with the same id recreates a live node; the tombstone
    // no longer rejects its writes.
    await s.Nodes.Devices.EnsureDeviceAsync(
      new DeviceNodeSpec(DeviceObjectId.CameraSource, device.CameraId, CameraNodeName, ServerId),
      null, null, CancellationToken.None);
    var inserted = await writer.WriteAsync([
      new EventDTO
      {
        id = Guid.NewGuid().ToString(),
        object_id = canonical.ToString(),
        event_name = "restored",
        timestamp = DateTime.UtcNow,
      },
    ]);
    Assert.Single(inserted);
  }

  [Fact]
  public async Task TheHistoryOfATrashedDeviceIsReadByItsRegistryIdentity()
  {
    var s = Create();
    var device = await SeedDeviceAsync(s);
    var canonical = Guid.Parse(device.CameraNode.id!);
    var part = Guid.Parse(device.DigitalInput);

    var events = new EventsService(s.Db, s.Map);
    await events.InsertManyAsync([
      new EventDTO
      {
        id = Guid.NewGuid().ToString(),
        object_id = canonical.ToString(),
        event_name = "device_state",
        timestamp = DateTime.UtcNow.AddMinutes(-2),
        param0 = "OFFLINE",
      },
      new EventDTO
      {
        id = Guid.NewGuid().ToString(),
        object_id = device.DigitalInput,
        event_name = "sensor_open",
        timestamp = DateTime.UtcNow.AddMinutes(-1),
        param0 = SensorOpenState,
      },
    ]);
    s.Db.Alarms.Add(new DBAlarm
    {
      id = Guid.NewGuid(),
      object_id = canonical,
      source = "sensor",
      dedup_key = "part:1",
      condition_active = false,
      status = AlarmStatus.Closed,
      severity = "warning",
      raised_at = DateTime.UtcNow.AddMinutes(-3),
      cleared_at = DateTime.UtcNow.AddMinutes(-2),
      closed_at = DateTime.UtcNow.AddMinutes(-1),
    });
    await s.Db.SaveChangesAsync();

    await s.Nodes.RemoveCameraAsync(device.CameraId, CancellationToken.None);

    var history = await s.Grpc.GetDeviceHistory(new MapProto.GetDeviceHistoryRequest
    {
      SourceId = device.CameraId,
    }, new TestContext());

    Assert.Equal(2, history.Events.Count);
    Assert.Equal(part.ToString(), history.Events.First().ObjectId);
    Assert.Equal("sensor_open", history.Events.First().EventName);
    var closed = Assert.Single(history.ClosedAlarms);
    Assert.Equal(AlarmStatus.Closed, closed.Status);
    Assert.Equal(canonical.ToString(), closed.ObjectId);
  }

}
