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
// stale revision and a recreated incarnation are all stopped here. A message without a generation
// or revision (the camera and BACnet paths) is not filtered by them.
public class DeviceSnapshotGateTests
{
  private const string Kind = "test_sensor";
  private const string Integration = "test";
  private const string DeviceName = "probe";
  private const string AlarmState = "TEST_SENSOR_ALARM";
  private const string DeviceId = "11111111-1111-1111-1111-111111111111";
  private const string FirstGeneration = "33333333-3333-3333-3333-333333333333";
  private const string SecondGeneration = "44444444-4444-4444-4444-444444444444";
  private const ulong KnownRevision = 5;

  private sealed record Services(
    VmsMapDbContext Db, DeviceSnapshotGate Gate, ObjectStateWriter States,
    FakeCatalog Catalog, string CanonicalId);

  private sealed class FakeCatalog(DeviceSummaryInfo? summary) : IDeviceCatalog
  {
    private readonly DeviceKindDescriptor _descriptor = Descriptor();

    public static DeviceKindDescriptor Descriptor()
    {
      var descriptor = new DeviceKindDescriptor
      {
        Kind = Kind,
        Integration = Integration,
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
      Task.FromResult<IReadOnlyList<DeviceKindDescriptor>>([_descriptor]);

    public Task<IntegrationRoute?> ResolveRouteAsync(
      string integrationId, string deviceId, CancellationToken ct) =>
      Task.FromResult<IntegrationRoute?>(null);

    public Task<string?> VersionAsync(CancellationToken ct) =>
      Task.FromResult<string?>(string.Empty);

    public void Invalidate(string deviceId) { }

    public void InvalidateAll() { }
  }

  private static DeviceSummaryInfo Summary(
    bool enabled = true, ulong revision = KnownRevision, Guid? generation = null) => new(
    DeviceId, Kind, Integration, DeviceName, enabled,
    generation ?? Guid.Parse(FirstGeneration), revision, ContainerId: string.Empty);

  private static async Task<Services> CreateAsync(
    DeviceSummaryInfo? summary, Guid? generation = null)
  {
    var db = new VmsMapDbContext(new DbContextOptionsBuilder<VmsMapDbContext>()
      .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
      .Options);
    var map = new MapDb(db);
    var statesUpdate = new StatesUpdateService(new StateService(db), map, db);
    var writer = new ObjectStateWriter(db, new StateService(db), statesUpdate);

    var canonicalId = DeviceObjectId.For(Kind, DeviceId, DeviceObjectId.DevicePart, string.Empty);
    var canonicalGuid = Guid.Parse(canonicalId);
    await map.UpdateHierarchyAsync([new BaseMarkerDTO { id = canonicalId, name = DeviceName }]);
    db.DeviceNodes.Add(new DBDeviceNode
    {
      object_id = canonicalGuid,
      source_kind = Kind,
      source_id = DeviceId,
      part_kind = DeviceObjectId.DevicePart,
      part_token = string.Empty,
      generation = generation,
    });
    await db.SaveChangesAsync();

    var catalog = new FakeCatalog(summary);
    return new Services(db, new DeviceSnapshotGate(
      db, catalog, writer, NullLogger<DeviceSnapshotGate>.Instance), writer, catalog, canonicalId);
  }

  private static DeviceSnapshotMessage Message(
    string? generation = null, ulong revision = 0, string? sourceId = DeviceId) =>
    new(Kind, sourceId, Reachable: true, DateTimeOffset.UtcNow,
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
  public async Task AMessageWithoutAGenerationIsAcceptedWithoutStamping()
  {
    var s = await CreateAsync(Summary());

    var context = await s.Gate.AcceptSnapshotAsync(Message(), default);

    Assert.NotNull(context);
    var row = await s.Db.DeviceNodes.SingleAsync();
    Assert.Null(row.generation);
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
    Assert.Empty(await s.Db.Alarms.ToListAsync());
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
