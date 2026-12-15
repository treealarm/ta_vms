using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Grpc.Core;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using VmsMap.Adapter;
using VmsMap.Db;
using VmsMap.Domain;
using Xunit;
using MapProto = Vms.Map;

namespace VmsMap.Tests;

// What only PostgreSQL can prove about a BACnet panel: its alarm row is copied onto every picture
// with geometry and no other, a point placed after the fire carries the alarm at once, a diagram
// picture carries nothing, and the general removal takes the pictures and the alarms with the
// node. Enabled by VMS_MAP_TEST_DSN, as the other Postgres tests are.
[Collection("postgis")]
public class FirePanelMirrorPostgresTests
{
  private const string PanelSource = "fire_panel";
  private const string PanelId = "11111111-1111-1111-1111-111111111111";
  private const string PanelName = "fire panel";
  private const string ZoneToken = "1";
  private const string ZoneName = "zone 101";
  private const string Prealarm = FirePanelTranslator.FirePrealarm;
  private const string Alarm = FirePanelTranslator.FireAlarm;
  private const string Fault = FirePanelTranslator.FireFault;
  private const string AdminRole = "admin";
  private const string FirstSpaceName = "first space";
  private const string SecondSpaceName = "second space";
  private const string DiagramName = "diagram";
  private const string PanelPictureName = "panel picture";

  private sealed record Services(
    MapPostgres.Connection Connection,
    MapDb Map,
    DeviceEventReconciler Reconciler,
    Guid Panel,
    Guid Zone) : IAsyncDisposable
  {
    public VmsMapDbContext Db => Connection.Db;

    public ValueTask DisposeAsync() => Connection.DisposeAsync();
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
    protected override AuthContext AuthContextCore =>
      new(null, new Dictionary<string, List<AuthProperty>>());

    protected override ContextPropagationToken CreatePropagationTokenCore(
      ContextPropagationOptions? options) => throw new NotSupportedException();

    protected override Task WriteResponseHeadersAsyncCore(Metadata responseHeaders) =>
      Task.CompletedTask;
  }

  private static async Task<Services?> OpenAsync()
  {
    var connection = await MapPostgres.OpenAsync(fresh: true);
    if (connection is null)
      return null;

    var db = connection.Db;
    var map = new MapDb(db);
    var stateService = new StateService(db);
    var states = new StatesUpdateService(stateService, map, db);
    var levels = new LevelService(db);
    var tracks = new TracksUpdateService(
      map, new TrackService(db, levels), new GeoService(db, levels));
    var updates = new MapUpdateService(db, map, tracks, states);
    var nodes = TestWiring.DeviceNodes(db, map, updates);
    var alarms = TestWiring.Alarms(db, map, states);
    var stateWriter = new ObjectStateWriter(db, stateService, states);
    var eventsWriter = new EventsWriter(db, new EventsService(db, map));
    var faults = new DeviceFaultService(db, alarms);
    var sensorAlarms = TestWiring.SensorAlarms(db, states, map);
    var features = new DeviceFeatureStore(db);
    var cameraTranslator = new CameraDeviceTranslator(
      db, nodes, stateWriter, eventsWriter, new DeviceEventTranslator(),
      new DeviceEventWriter(
        db, stateWriter, eventsWriter, new DeviceEventTranslator(), sensorAlarms,
        NullLogger<DeviceEventWriter>.Instance),
      sensorAlarms, faults, features);
    var genericTranslator = new GenericDeviceTranslator(
      db, nodes.Devices, stateWriter, eventsWriter, faults, features,
      new DeviceStateDictionary(db), NullLogger<GenericDeviceTranslator>.Instance);
    var firePanelTranslator = new FirePanelTranslator(
      db, genericTranslator, new FireAlarmService(db, alarms), stateWriter);
    var reconciler = new DeviceEventReconciler(
      cameraTranslator, genericTranslator, firePanelTranslator);

    return new Services(
      connection, map, reconciler,
      Guid.Parse(DeviceObjectId.For(DeviceObjectId.FirePanelSource, PanelId, DeviceObjectId.DevicePart, string.Empty)),
      Guid.Parse(DeviceObjectId.For(DeviceObjectId.FirePanelSource, PanelId, DeviceObjectId.ZonePart, ZoneToken)));
  }

  private static DeviceSnapshotMessage Snapshot(
    string epoch, DateTimeOffset observedAt, bool reachable,
    params DeviceSnapshotPartMessage[] parts) =>
    new(PanelSource, PanelId, reachable, observedAt, epoch, null, parts, PanelName);

  private static DeviceSnapshotPartMessage Zone(string state) =>
    new(DeviceObjectId.ZonePart, ZoneToken, null, null, null, true, ZoneName, state);

  private static DateTimeOffset At(int seconds) =>
    new(2026, 12, 8, 12, 0, seconds, TimeSpan.Zero);

  /// <summary>A space drawn on the root canvas, the way the editor creates one.</summary>
  private static async Task<Guid> AddSpaceAsync(Services s, string name)
  {
    var space = Guid.NewGuid();
    await s.Map.UpdateHierarchyAsync([
      new BaseMarkerDTO { id = space.ToString(), name = name }
    ]);
    s.Db.Spaces.Add(new DBSpace { object_id = space, kind = SpaceKinds.Map });
    await s.Db.SaveChangesAsync();
    return space;
  }

  /// <summary>
  /// A picture of the panel made through the same calls the editor makes: the replica, then its
  /// point. The point is what a space reads the device's state through.
  /// </summary>
  private static async Task<Guid> AddReplicaAsync(
    Services s, Guid parent, Guid owner, string name, bool withPoint)
  {
    var replica = await MapPostgres.Grpc(s.Db).CreateReplica(new MapProto.CreateReplicaRequest
    {
      OwnerId = Utils.ConvertGuidToObjectId(owner),
      ParentId = Utils.ConvertGuidToObjectId(parent),
      Caller = new MapProto.Caller { Roles = { AdminRole } },
    }, new TestContext());

    var id = Guid.Parse(replica.Id);
    if (withPoint)
      await AddPointAsync(s, id, name);

    return id;
  }

  private static async Task AddPointAsync(Services s, Guid replicaId, string name)
  {
    var row = await s.Db.Markers.AsNoTracking().SingleAsync(m => m.id == replicaId);
    await MapPostgres.Grpc(s.Db).UpdateFigures(new MapProto.Figures
    {
      Figs =
      {
        new MapProto.Figure
        {
          Id = replicaId.ToString(),
          ParentId = row.parent_id!.Value.ToString(),
          Name = name,
          Geometry = new MapProto.Geometry
          {
            Type = "Point",
            Coord = { new MapProto.Coordinate { Lat = 10, Lon = 20 } },
          },
        },
      },
    }, new TestContext());
  }

  private static Task<DBAlarmState?> AlarmStateAsync(Services s, Guid id) =>
    s.Db.AlarmStates.AsNoTracking().SingleOrDefaultAsync(a => a.id == id);

  [Fact]
  public async Task AFireInAZoneReachesEveryGeographicReplica()
  {
    await using var s = await OpenAsync();
    if (s is null)
      return;

    await s.Reconciler.ApplySnapshotUncheckedAsync(
      Snapshot(Guid.NewGuid().ToString(), At(1), true, Zone(Alarm)), default);

    var first = await AddSpaceAsync(s, FirstSpaceName);
    var second = await AddSpaceAsync(s, SecondSpaceName);
    var firstPicture = await AddReplicaAsync(s, first, s.Panel, PanelPictureName, withPoint: true);
    var secondPicture = await AddReplicaAsync(s, second, s.Panel, PanelPictureName, withPoint: true);

    // The zone is the object whose own state is an alarm; the panel counts it as a child.
    var zoneState = await AlarmStateAsync(s, s.Zone);
    Assert.True(zoneState!.alarm);
    var panelState = await AlarmStateAsync(s, s.Panel);
    Assert.False(panelState!.alarm);
    Assert.Equal(1, panelState.children_alarms);

    // Every picture with geometry carries the panel's row, and each space counts the picture once.
    foreach (var picture in new[] { firstPicture, secondPicture })
    {
      var mirrored = await AlarmStateAsync(s, picture);
      Assert.NotNull(mirrored);
      Assert.False(mirrored!.alarm);
      Assert.Equal(1, mirrored.children_alarms);
    }

    foreach (var space in new[] { first, second })
      Assert.Equal(1, (await AlarmStateAsync(s, space))!.children_alarms);
  }

  [Fact]
  public async Task APointPlacedAfterTheFireCarriesItImmediately()
  {
    await using var s = await OpenAsync();
    if (s is null)
      return;

    await s.Reconciler.ApplySnapshotUncheckedAsync(
      Snapshot(Guid.NewGuid().ToString(), At(1), true, Zone(Alarm)), default);

    // A diagram picture has no geometry: a fire in the tree must not count it as a place.
    var diagram = Guid.NewGuid();
    await s.Map.UpdateHierarchyAsync([
      new BaseMarkerDTO { id = diagram.ToString(), name = DiagramName }
    ]);
    var picture = await AddReplicaAsync(s, diagram, s.Panel, PanelPictureName, withPoint: false);
    Assert.Null(await AlarmStateAsync(s, picture));

    // The administrator drops the panel point on the diagram afterwards: it shows the alarm now,
    // not at the next state change.
    await AddPointAsync(s, picture, PanelPictureName);

    var mirrored = await AlarmStateAsync(s, picture);
    Assert.NotNull(mirrored);
    Assert.Equal(1, mirrored!.children_alarms);
  }

  [Fact]
  public async Task APrealarmAndAFaultDoNotReachTheSpace()
  {
    await using var s = await OpenAsync();
    if (s is null)
      return;

    var epoch = Guid.NewGuid().ToString();
    await s.Reconciler.ApplySnapshotUncheckedAsync(Snapshot(epoch, At(1), true, Zone(Prealarm)), default);
    await s.Reconciler.ApplySnapshotUncheckedAsync(Snapshot(epoch, At(2), true, Zone(Fault)), default);

    var space = await AddSpaceAsync(s, FirstSpaceName);
    var picture = await AddReplicaAsync(s, space, s.Panel, PanelPictureName, withPoint: true);

    // A pre-alarm and a panel-reported fault are the zone's own indication: neither is the panel's
    // aggregated alarm, so no picture and no space is alarmed.
    Assert.Null(await AlarmStateAsync(s, s.Panel));
    Assert.Null(await AlarmStateAsync(s, picture));
    Assert.Null(await AlarmStateAsync(s, space));
  }

  [Fact]
  public async Task RemovingThePanelTakesItsPicturesAndAlarms()
  {
    await using var s = await OpenAsync();
    if (s is null)
      return;

    await s.Reconciler.ApplySnapshotUncheckedAsync(
      Snapshot(Guid.NewGuid().ToString(), At(1), true, Zone(Alarm)), default);

    var space = await AddSpaceAsync(s, FirstSpaceName);
    var picture = await AddReplicaAsync(s, space, s.Panel, PanelPictureName, withPoint: true);
    Assert.NotNull(await AlarmStateAsync(s, s.Zone));

    await MapPostgres.Spatial(s.Db).RemoveSubtreeAsync(
      [Utils.ConvertGuidToObjectId(s.Panel)], CancellationToken.None);

    Assert.False(await s.Db.Markers.AsNoTracking().AnyAsync(
      m => m.id == s.Panel || m.id == s.Zone || m.id == picture));
    Assert.False(await s.Db.DeviceNodes.AsNoTracking().AnyAsync(
      n => n.object_id == s.Panel || n.object_id == s.Zone));
    Assert.False(await s.Db.GeoObjects.AsNoTracking().AnyAsync(g => g.id == picture));
    Assert.False(await s.Db.AlarmStates.AsNoTracking().AnyAsync(
      a => a.id == s.Panel || a.id == s.Zone || a.id == picture));
    Assert.False(await s.Db.Alarms.AsNoTracking().AnyAsync(
      a => a.object_id == s.Zone && a.source == AlarmSource.Fire));
  }
}
