using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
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

// The gate between the wire and the tree: a device the catalog does not know, a disabled one, a
// stale revision, a recreated incarnation and a message that belongs to another integration's
// descriptor are all stopped here.
public class DeviceSnapshotGateTests
{
  private const string Kind = "test_sensor";
  private const string Integration = "test";
  private const string CameraKind = "camera";
  private const string CameraIntegration = "onvif";
  private const string DeviceName = "probe";
  private const string AlarmState = "TEST_SENSOR_ALARM";
  private const string DeviceId = "11111111-1111-1111-1111-111111111111";
  private const string FirstGeneration = "33333333-3333-3333-3333-333333333333";
  private const string SecondGeneration = "44444444-4444-4444-4444-444444444444";
  private const ulong KnownRevision = 5;

  private sealed record Services(
    VmsMapDbContext Db, DeviceSnapshotGate Gate, ObjectStateWriter States,
    FakeCatalog Catalog, string CanonicalId);

  private sealed class FakeCatalog(IReadOnlyList<DeviceKindDescriptor> descriptors,
    DeviceSummaryInfo? summary) : IDeviceCatalog
  {
    public static DeviceKindDescriptor Descriptor(
      string kind = Kind,
      string integration = Integration,
      string configStorage = "generic")
    {
      var descriptor = new DeviceKindDescriptor
      {
        Kind = kind,
        Integration = integration,
        ConfigStorage = configStorage,
        ConnectionLossState = "OFFLINE",
      };
      descriptor.States.Add(new StateDescriptor { Code = AlarmState, Class = "alarm" });
      descriptor.States.Add(new StateDescriptor { Code = "TEST_SENSOR_OK", Class = "normal" });
      return descriptor;
    }

    public Task<DeviceInfo?> GetAsync(string deviceId, CancellationToken ct) =>
      Task.FromResult<DeviceInfo?>(null);

    public Task<DeviceSummaryInfo?> GetSummaryAsync(string deviceId, CancellationToken ct) =>
      Task.FromResult(summary);

    public Task<List<DeviceSummaryInfo>> ListAsync(
      string? kind, string? integration, string? containerId, CancellationToken ct) =>
      Task.FromResult(new List<DeviceSummaryInfo>());

    public Task<IReadOnlyList<DeviceKindDescriptor>> ListKindsAsync(CancellationToken ct) =>
      Task.FromResult(descriptors);

    public Task<IntegrationRoute?> ResolveRouteAsync(
      string integrationId, string deviceId, CancellationToken ct) =>
      Task.FromResult<IntegrationRoute?>(null);

    public Task<string?> VersionAsync(CancellationToken ct) =>
      Task.FromResult<string?>(string.Empty);

    public void Invalidate(string deviceId) { }

    public void InvalidateKinds() { }

    public void InvalidateAll() { }
  }

  private static DeviceSummaryInfo Summary(
    bool enabled = true,
    ulong revision = KnownRevision,
    Guid? generation = null,
    string kind = Kind,
    string integration = Integration) => new(
    DeviceId, kind, integration, DeviceName, enabled,
    generation ?? Guid.Parse(FirstGeneration), revision, ContainerId: string.Empty);

  private static async Task<Services> CreateAsync(
    DeviceSummaryInfo? summary,
    Guid? generation = null,
    IReadOnlyList<DeviceKindDescriptor>? descriptors = null,
    string kind = Kind)
  {
    var db = new VmsMapDbContext(new DbContextOptionsBuilder<VmsMapDbContext>()
      .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
      .Options);
    var map = new MapDb(db);
    var statesUpdate = new StatesUpdateService(new StateService(db), map, db);
    var writer = new ObjectStateWriter(db, new StateService(db), statesUpdate);

    var canonicalId = DeviceObjectId.For(kind, DeviceId, DeviceObjectId.DevicePart, string.Empty);
    var canonicalGuid = Guid.Parse(canonicalId);
    await map.UpdateHierarchyAsync([new BaseMarkerDTO { id = canonicalId, name = DeviceName }]);
    db.DeviceNodes.Add(new DBDeviceNode
    {
      object_id = canonicalGuid,
      source_kind = kind,
      source_id = DeviceId,
      part_kind = DeviceObjectId.DevicePart,
      part_token = string.Empty,
      generation = generation,
    });
    await db.SaveChangesAsync();

    var catalog = new FakeCatalog(descriptors ?? [FakeCatalog.Descriptor()], summary);
    return new Services(db, new DeviceSnapshotGate(
      db, catalog, writer, NullLogger<DeviceSnapshotGate>.Instance), writer, catalog, canonicalId);
  }

  private static DeviceSnapshotMessage Message(
    string? generation = FirstGeneration,
    ulong revision = KnownRevision,
    string? sourceId = DeviceId,
    string kind = Kind,
    string? sourceKind = null) =>
    new(sourceKind ?? kind, sourceId, Reachable: true, DateTimeOffset.UtcNow,
        Epoch: Guid.NewGuid().ToString(), Device: null,
        Parts: [new DeviceSnapshotPartMessage("probe", "p1", null, null, null, true)],
        Generation: generation, ConfigRevision: revision);

  [Fact]
  public async Task AnUnknownDeviceIsDropped()
  {
    var s = await CreateAsync(summary: null);

    Assert.Null(await s.Gate.AcceptSnapshotAsync(Message(), default));
  }

  [Fact]
  public async Task ADisabledDeviceIsDropped()
  {
    var s = await CreateAsync(Summary(enabled: false));

    Assert.Null(await s.Gate.AcceptSnapshotAsync(Message(), default));
  }

  [Fact]
  public async Task ARevisionOlderThanTheCatalogIsDropped()
  {
    var s = await CreateAsync(Summary());

    Assert.Null(await s.Gate.AcceptSnapshotAsync(Message(revision: KnownRevision - 1), default));
    Assert.NotNull(await s.Gate.AcceptSnapshotAsync(Message(revision: KnownRevision), default));
  }

  [Fact]
  public async Task AGenericMessageWithoutAGenerationIsDropped()
  {
    var s = await CreateAsync(Summary());

    Assert.Null(await s.Gate.AcceptSnapshotAsync(Message(generation: null), default));
  }

  [Fact]
  public async Task AGenericMessageWithoutARevisionIsDropped()
  {
    var s = await CreateAsync(Summary());

    Assert.Null(await s.Gate.AcceptSnapshotAsync(Message(revision: 0), default));
  }

  [Fact]
  public async Task ACameraMessageWithoutAGenerationStillPasses()
  {
    var descriptor = FakeCatalog.Descriptor(
      kind: CameraKind, integration: CameraIntegration, configStorage: "typed");
    var summary = Summary(generation: null, revision: 0, kind: CameraKind,
      integration: CameraIntegration);
    // The camera's message shape predates the platform's identity fields; it keeps working.
    var s = await CreateAsync(
      summary, descriptors: [descriptor], kind: CameraKind);

    Assert.NotNull(await s.Gate.AcceptSnapshotAsync(
      Message(generation: null, revision: 0, kind: CameraKind), default));
  }

  [Fact]
  public async Task TheDescriptorIsChosenByTheIntegrationWhenTheKindIsShared()
  {
    var other = FakeCatalog.Descriptor(integration: "other");
    var s = await CreateAsync(
      Summary(integration: "other"), descriptors: [FakeCatalog.Descriptor(), other]);

    var context = await s.Gate.AcceptSnapshotAsync(Message(), default);

    Assert.NotNull(context);
    Assert.Equal("other", context!.Descriptor.Integration);
  }

  [Fact]
  public async Task AMessageWhoseIntegrationDoesNotServeTheKindIsDropped()
  {
    var s = await CreateAsync(Summary(integration: "elsewhere"));

    Assert.Null(await s.Gate.AcceptSnapshotAsync(Message(), default));
  }

  [Fact]
  public async Task AMessageWhoseSourceKindIsNotTheDevicesKindIsDropped()
  {
    var s = await CreateAsync(Summary());

    Assert.Null(await s.Gate.AcceptSnapshotAsync(Message(sourceKind: "other_kind"), default));
  }

  [Fact]
  public async Task TheFirstGenerationStampsTheNode()
  {
    var s = await CreateAsync(Summary());

    Assert.NotNull(await s.Gate.AcceptSnapshotAsync(Message(generation: FirstGeneration), default));

    Assert.Equal(Guid.Parse(FirstGeneration), (await s.Db.DeviceNodes.SingleAsync()).generation);
  }

  [Fact]
  public async Task AMessageFromAGenerationTheCatalogHasReplacedIsDropped()
  {
    var s = await CreateAsync(
      Summary(generation: Guid.Parse(SecondGeneration)), Guid.Parse(FirstGeneration));

    Assert.Null(await s.Gate.AcceptSnapshotAsync(Message(generation: FirstGeneration), default));
    Assert.Equal(Guid.Parse(FirstGeneration), (await s.Db.DeviceNodes.SingleAsync()).generation);
  }

  [Fact]
  public async Task ANewGenerationClearsTheCursorStatesAndAlarmsButKeepsTheJournal()
  {
    var s = await CreateAsync(
      Summary(generation: Guid.Parse(SecondGeneration)), Guid.Parse(FirstGeneration));
    await s.States.SetStatesAsync(s.CanonicalId, [AlarmState], default);

    var canonicalGuid = Guid.Parse(s.CanonicalId);
    var row = await s.Db.DeviceNodes.SingleAsync();
    row.last_epoch = Guid.NewGuid();
    row.last_seq = 42;
    row.last_observed_at = DateTime.UtcNow;
    s.Db.Alarms.Add(new DBAlarm
    {
      id = Guid.NewGuid(),
      object_id = canonicalGuid,
      source = AlarmSource.Sensor,
      dedup_key = "sensor:one",
      condition_active = true,
      status = AlarmStatus.Active,
      severity = AlarmSeverity.Warning,
      raised_at = DateTime.UtcNow,
    });
    s.Db.Alarms.Add(new DBAlarm
    {
      id = Guid.NewGuid(),
      object_id = canonicalGuid,
      source = AlarmSource.Sensor,
      dedup_key = "sensor:two",
      condition_active = false,
      status = AlarmStatus.Closed,
      severity = AlarmSeverity.Warning,
      raised_at = DateTime.UtcNow,
      cleared_at = DateTime.UtcNow,
      closed_at = DateTime.UtcNow,
      closed_by = "system",
    });
    s.Db.Events.Add(new DBEvent
    {
      id = Guid.NewGuid(),
      object_id = canonicalGuid,
      event_name = "kept",
      event_priority = 0,
      timestamp = DateTime.UtcNow,
    });
    await s.Db.SaveChangesAsync();

    Assert.NotNull(await s.Gate.AcceptSnapshotAsync(Message(generation: SecondGeneration), default));

    Assert.Equal(Guid.Parse(SecondGeneration), (await s.Db.DeviceNodes.SingleAsync()).generation);
    Assert.Null((await s.Db.DeviceNodes.SingleAsync()).last_epoch);
    Assert.Equal(0, (await s.Db.DeviceNodes.SingleAsync()).last_seq);
    var keptAlarm = Assert.Single(await s.Db.Alarms.ToListAsync());
    Assert.Equal(AlarmStatus.Closed, keptAlarm.status);
    Assert.Single(await s.Db.Events.ToListAsync());
    var states = await s.Db.ObjectStates.AsNoTracking().Include(state => state.states).ToListAsync();
    Assert.All(states, state => Assert.Empty(state.states));
  }

  [Fact]
  public async Task TheGateDoesNotCreateACanonicalNode()
  {
    var s = await CreateAsync(Summary());
    s.Db.DeviceNodes.RemoveRange(await s.Db.DeviceNodes.ToListAsync());
    await s.Db.SaveChangesAsync();

    Assert.Null(await s.Gate.AcceptSnapshotAsync(Message(generation: FirstGeneration), default));
    Assert.Empty(await s.Db.DeviceNodes.ToListAsync());
  }
}
