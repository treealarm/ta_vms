using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Vms.Cfg;
using VmsMap.Adapter;
using VmsMap.Clients;
using VmsMap.Db;
using VmsMap.Domain;
using Xunit;

namespace VmsMap.Tests;

// A manifest-driven device on the generic path: the node, the part and its parent, the state from
// the snapshot or an event, an undeclared code shown as UNKNOWN, features, the absent part's fault
// and the connection-loss state. Nothing in this test names a kind in the map's code.
public class GenericDeviceTests
{
  private const string Kind = "test_sensor";
  private const string Integration = "test";
  private const string SensorName = "roof probe";
  private const string ProbePart = "probe";
  private const string ProbeToken = "p1";
  private const string ChildPart = "probe_child";
  private const string DeviceId = "11111111-1111-1111-1111-111111111111";
  private const string Generation = "33333333-3333-3333-3333-333333333333";
  private const string OkState = "TEST_SENSOR_OK";
  private const string OpenState = "TEST_SENSOR_OPEN";
  private const string AlarmState = "TEST_SENSOR_ALARM";
  private const string UndeclaredState = "NOT_DECLARED";
  private const string TelemetryFeature = "telemetry";
  private const string SecondFeature = "remote_config";
  private const string EventName = "device_state";

  private sealed record Services(
    VmsMapDbContext Db,
    DeviceNodeService Nodes,
    GenericDeviceTranslator Translator,
    DeviceFeatureStore Features,
    ObjectStateWriter Writer,
    DeviceContext Context);

  private static DeviceKindDescriptor Descriptor()
  {
    var descriptor = new DeviceKindDescriptor
    {
      Kind = Kind,
      Integration = Integration,
      ConnectionLossState = "OFFLINE",
    };
    descriptor.States.Add(new StateDescriptor { Code = OkState, Class = "normal" });
    descriptor.States.Add(new StateDescriptor { Code = OpenState, Class = "warning" });
    descriptor.States.Add(new StateDescriptor { Code = AlarmState, Class = "alarm" });
    descriptor.ObjectTypes.Add(new ObjectTypeDescriptor { Kind = ProbePart });
    return descriptor;
  }

  private static async Task<Services> CreateAsync()
  {
    var db = new VmsMapDbContext(new DbContextOptionsBuilder<VmsMapDbContext>()
      .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
      .Options);
    var map = new MapDb(db);
    var stateService = new StateService(db);
    var states = new StatesUpdateService(stateService, map, db);
    var levels = new LevelService(db);
    var tracks = new TracksUpdateService(map, new TrackService(db, levels), new GeoService(db, levels));
    var updates = new MapUpdateService(db, map, tracks, states);
    var nodes = new DeviceNodeService(db, map, updates);

    var stateWriter = new ObjectStateWriter(db, stateService, states);
    var eventsWriter = new EventsWriter(db, new EventsService(db, map));
    var alarms = TestWiring.Alarms(db, map, states);
    var faults = new DeviceFaultService(db, alarms);
    var features = new DeviceFeatureStore(db);
    var dictionary = new DeviceStateDictionary(db);
    var translator = new GenericDeviceTranslator(
      db, nodes, stateWriter, eventsWriter, faults, features, dictionary,
      NullLogger<GenericDeviceTranslator>.Instance);

    var descriptor = Descriptor();
    var summary = new DeviceSummaryInfo(
      DeviceId, Kind, Integration, SensorName, Enabled: true,
      Guid.Parse(Generation), ConfigRevision: 1, ContainerId: string.Empty);

    var spec = new DeviceNodeSpec(Kind, DeviceId, SensorName, string.Empty);
    var canonicalId = await nodes.EnsureDeviceAsync(spec, null, summary.Generation, default);

    return new Services(
      db, nodes, translator, features, stateWriter,
      new DeviceContext(summary, descriptor, canonicalId!));
  }

  private static DeviceSnapshotMessage Snapshot(
    params DeviceSnapshotPartMessage[] parts) =>
    new(Kind, DeviceId, Reachable: true, DateTimeOffset.UtcNow,
        Epoch: Guid.NewGuid().ToString(), Device: null, parts,
        Features: [TelemetryFeature]);

  private static DeviceSnapshotPartMessage Part(
    string state, bool present = true, string token = ProbeToken,
    string kind = ProbePart, string? parentToken = null) =>
    new(kind, token, IdleState: null, Contact: null, Active: null, Present: present,
        Name: null, State: state, ParentToken: parentToken);

  private static async Task<HashSet<string>> StatesAsync(
    VmsMapDbContext db, string objectId)
  {
    var row = await db.ObjectStates.AsNoTracking().Include(state => state.states)
      .FirstOrDefaultAsync(state => state.id == Guid.Parse(objectId));
    return row is null ? [] : row.states.Select(state => state.state).ToHashSet(StringComparer.Ordinal);
  }

  [Fact]
  public async Task ASnapshotCreatesThePartItsStateAndTheEvent()
  {
    var s = await CreateAsync();

    await s.Translator.ApplySnapshotAsync(
      s.Context, Snapshot(Part(OpenState)), default);

    var partId = DeviceObjectId.For(Kind, DeviceId, ProbePart, ProbeToken);
    Assert.Contains(OpenState, await StatesAsync(s.Db, partId));

    var part = await s.Db.Markers.SingleAsync(marker => marker.id == Guid.Parse(partId));
    Assert.Equal(Guid.Parse(s.Context.CanonicalObjectId), part.parent_id);

    var journal = await s.Db.Events.SingleAsync();
    Assert.Equal(EventName, journal.event_name);
    Assert.Equal(OpenState, journal.param0);

    Assert.Equal([TelemetryFeature], await s.Features.ListAsync(s.Context.CanonicalObjectId, default));
  }

  [Fact]
  public async Task AnUndeclaredStateIsShownAsUnknown()
  {
    var s = await CreateAsync();

    await s.Translator.ApplySnapshotAsync(
      s.Context, Snapshot(Part(UndeclaredState)), default);

    var partId = DeviceObjectId.For(Kind, DeviceId, ProbePart, ProbeToken);
    Assert.Contains(DeviceStateDictionary.Unknown, await StatesAsync(s.Db, partId));
  }

  [Fact]
  public async Task APartWithAParentTokenNestsUnderIt()
  {
    var s = await CreateAsync();

    await s.Translator.ApplySnapshotAsync(
      s.Context,
      Snapshot(
        Part(OkState),
        Part(OkState, token: "child", kind: ChildPart, parentToken: ProbeToken)),
      default);

    var parentId = DeviceObjectId.For(Kind, DeviceId, ProbePart, ProbeToken);
    var childId = DeviceObjectId.For(Kind, DeviceId, ChildPart, "child");
    var child = await s.Db.Markers.SingleAsync(marker => marker.id == Guid.Parse(childId));
    Assert.Equal(Guid.Parse(parentId), child.parent_id);
  }

  [Fact]
  public async Task APartThatDisappearsRaisesAFaultAndKeepsItsNode()
  {
    var s = await CreateAsync();
    await s.Translator.ApplySnapshotAsync(s.Context, Snapshot(Part(OpenState)), default);

    await s.Translator.ApplySnapshotAsync(s.Context, Snapshot(Part(OpenState, present: false)), default);

    var partId = DeviceObjectId.For(Kind, DeviceId, ProbePart, ProbeToken);
    var part = await s.Db.DeviceNodes.SingleAsync(node => node.object_id == Guid.Parse(partId));
    Assert.False(part.present);
    Assert.Contains(await s.Db.Alarms.ToListAsync(), alarm =>
      alarm.object_id == Guid.Parse(partId) && alarm.source == AlarmSource.Fault);
  }

  [Fact]
  public async Task UnreachableShowsTheConnectionLossAndAReturnClearsIt()
  {
    var s = await CreateAsync();

    await s.Translator.ApplySnapshotAsync(
      s.Context,
      new DeviceSnapshotMessage(
        Kind, DeviceId, Reachable: false, DateTimeOffset.UtcNow,
        Epoch: Guid.NewGuid().ToString(), Device: null, Parts: [], Features: null),
      default);

    Assert.Contains("OFFLINE", await StatesAsync(s.Db, s.Context.CanonicalObjectId));

    await s.Translator.ApplySnapshotAsync(s.Context, Snapshot(Part(OkState)), default);

    var states = await StatesAsync(s.Db, s.Context.CanonicalObjectId);
    Assert.Contains(DeviceStateDictionary.Connected, states);
    Assert.DoesNotContain("OFFLINE", states);
  }

  [Fact]
  public async Task TheNextSnapshotReplacesTheFeatureSet()
  {
    var s = await CreateAsync();
    await s.Translator.ApplySnapshotAsync(s.Context, Snapshot(Part(OkState)), default);

    await s.Translator.ApplySnapshotAsync(
      s.Context,
      new DeviceSnapshotMessage(
        Kind, DeviceId, Reachable: true, DateTimeOffset.UtcNow,
        Epoch: Guid.NewGuid().ToString(), Device: null,
        Parts: [Part(OkState)], Features: [SecondFeature]),
      default);

    Assert.Equal(
      [SecondFeature], await s.Features.ListAsync(s.Context.CanonicalObjectId, default));
  }

  [Fact]
  public async Task AnEventCarriesItsStateAndMovesTheCursor()
  {
    var s = await CreateAsync();
    var epoch = Guid.NewGuid().ToString();

    await s.Translator.ApplyEventAsync(
      s.Context,
      new DeviceEventMessage(
        Kind, DeviceId, ProbePart, ProbeToken, Contact: null, Active: null, Previous: null,
        Initialized: false, ObservedAt: DateTimeOffset.UtcNow, Epoch: epoch, Seq: 7,
        PolarityKnown: false, State: AlarmState),
      default);

    var partId = DeviceObjectId.For(Kind, DeviceId, ProbePart, ProbeToken);
    Assert.Contains(AlarmState, await StatesAsync(s.Db, partId));

    var row = await s.Db.DeviceNodes.SingleAsync(node => node.object_id == Guid.Parse(partId));
    Assert.Equal(epoch, row.last_epoch!.Value.ToString());
    Assert.Equal(7, row.last_seq);
  }
}
