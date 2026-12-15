using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Vms.Cfg;
using VmsMap.Adapter;
using VmsMap.Clients;
using VmsMap.Db;
using VmsMap.Domain;
using Xunit;

namespace VmsMap.Tests;

// A manifest-driven device has no probe behind it: the age of its last snapshot is what says it is
// lost. A device that has never been observed is anchored to its creation instead, so the sweep
// does not overtake the adapter's own failed sweeps. A disabled device is not polled and keeps
// DISABLED rather than becoming OFFLINE.
public class GenericPresenceTests
{
  private const string Kind = "test_sensor";
  private const string Integration = "test";
  private const string OtherIntegration = "other";
  private const string DeviceName = "roof probe";
  private const string FirstDevice = "11111111-1111-1111-1111-111111111111";
  private const string SecondDevice = "22222222-2222-2222-2222-222222222222";
  private const string Generation = "33333333-3333-3333-3333-333333333333";
  private const string Offline = "OFFLINE";
  private const string Disconnected = "DISCONNECTED";
  private const ulong Revision = 1;

  private sealed record Services(
    VmsMapDbContext Db, DeviceNodeService Nodes, GenericPresenceSweep Sweep,
    ObjectStateWriter Writer, TestDeviceCatalog Catalog, ServiceProvider Provider);

  private static DeviceKindDescriptor Descriptor(string integration, string lossState)
  {
    var descriptor = new DeviceKindDescriptor
    {
      Kind = Kind,
      Integration = integration,
      ConnectionLossState = lossState,
    };
    descriptor.States.Add(new StateDescriptor { Code = lossState, Class = "warning" });
    return descriptor;
  }

  private static async Task<Services> CreateAsync(bool sharedKind = false)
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
    var writer = new ObjectStateWriter(db, stateService, states);

    var catalog = new TestDeviceCatalog();
    catalog.Kinds.Add(Descriptor(Integration, Offline));
    if (sharedKind)
      catalog.Kinds.Add(Descriptor(OtherIntegration, Disconnected));

    catalog.Summaries[FirstDevice] = new DeviceSummaryInfo(
      FirstDevice, Kind, Integration, DeviceName, true, Guid.Parse(Generation), Revision,
      string.Empty);
    catalog.Summaries[SecondDevice] = new DeviceSummaryInfo(
      SecondDevice, Kind, sharedKind ? OtherIntegration : Integration, DeviceName, true,
      Guid.Parse(Generation), Revision, string.Empty);

    var services = new ServiceCollection();
    services.AddSingleton(db);
    services.AddSingleton<IStateService>(stateService);
    services.AddSingleton<IStatesUpdateService>(states);
    services.AddScoped<ObjectStateWriter>();
    var provider = services.BuildServiceProvider();

    return new Services(
      db, nodes,
      new GenericPresenceSweep(
        provider.GetRequiredService<IServiceScopeFactory>(), catalog,
        [], NullLogger<GenericPresenceSweep>.Instance),
      writer, catalog, provider);
  }

  private static async Task RegisterAsync(
    Services s, string deviceId, DateTime? observedAt, DateTime? createdAt = null)
  {
    var canonical = await s.Nodes.EnsureDeviceAsync(
      new DeviceNodeSpec(Kind, deviceId, DeviceName, string.Empty), null,
      Guid.Parse(Generation), default);
    var row = await s.Db.DeviceNodes.SingleAsync(node => node.object_id == Guid.Parse(canonical!));
    row.last_observed_at = observedAt;
    if (createdAt is { } created)
      row.created_at = created;
    await s.Db.SaveChangesAsync();
  }

  private static async Task<HashSet<string>> StatesAsync(VmsMapDbContext db, string deviceId)
  {
    var canonical = Guid.Parse(DeviceObjectId.For(
      Kind, deviceId, DeviceObjectId.DevicePart, string.Empty));
    var row = await db.ObjectStates.AsNoTracking().Include(state => state.states)
      .FirstOrDefaultAsync(state => state.id == canonical);
    return row is null ? [] : row.states.Select(state => state.state).ToHashSet(StringComparer.Ordinal);
  }

  [Fact]
  public async Task AStaleDeviceShowsTheConnectionLoss()
  {
    var s = await CreateAsync();
    await RegisterAsync(s, FirstDevice, DateTime.UtcNow - GenericPresenceSweep.StaleAfter * 2);

    await s.Sweep.RunPassAsync(default);

    Assert.Contains(Offline, await StatesAsync(s.Db, FirstDevice));
  }

  [Fact]
  public async Task AFreshDeviceIsLeftAlone()
  {
    var s = await CreateAsync();
    await RegisterAsync(s, FirstDevice, DateTime.UtcNow);

    await s.Sweep.RunPassAsync(default);

    Assert.DoesNotContain(Offline, await StatesAsync(s.Db, FirstDevice));
  }

  [Fact]
  public async Task ANewDeviceWithoutItsFirstSnapshotIsNotOfflineYet()
  {
    var s = await CreateAsync();
    await RegisterAsync(s, FirstDevice, observedAt: null);

    await s.Sweep.RunPassAsync(default);

    Assert.DoesNotContain(Offline, await StatesAsync(s.Db, FirstDevice));
  }

  [Fact]
  public async Task ADeviceNeverObservedSinceCreationIsOfflineAfterTheGrace()
  {
    var s = await CreateAsync();
    await RegisterAsync(
      s, FirstDevice, observedAt: null,
      createdAt: DateTime.UtcNow - GenericPresenceSweep.StaleAfter * 2);

    await s.Sweep.RunPassAsync(default);

    Assert.Contains(Offline, await StatesAsync(s.Db, FirstDevice));
  }

  [Fact]
  public async Task ADisabledDeviceKeepsDisabledInsteadOfOffline()
  {
    var s = await CreateAsync();
    await RegisterAsync(s, FirstDevice, DateTime.UtcNow - GenericPresenceSweep.StaleAfter * 2);
    var canonical = DeviceObjectId.For(
      Kind, FirstDevice, DeviceObjectId.DevicePart, string.Empty);
    await s.Writer.SetStatesAsync(canonical, [DeviceStateDictionary.Disabled], default);

    await s.Sweep.RunPassAsync(default);

    var states = await StatesAsync(s.Db, FirstDevice);
    Assert.Contains(DeviceStateDictionary.Disabled, states);
    Assert.DoesNotContain(Offline, states);
  }

  [Fact]
  public async Task EachIntegrationOfASharedKindGetsItsOwnConnectionLoss()
  {
    var s = await CreateAsync(sharedKind: true);
    var stale = DateTime.UtcNow - GenericPresenceSweep.StaleAfter * 2;
    await RegisterAsync(s, FirstDevice, stale);
    await RegisterAsync(s, SecondDevice, stale);

    await s.Sweep.RunPassAsync(default);

    var first = await StatesAsync(s.Db, FirstDevice);
    Assert.Contains(Offline, first);
    Assert.DoesNotContain(Disconnected, first);

    var second = await StatesAsync(s.Db, SecondDevice);
    Assert.Contains(Disconnected, second);
    Assert.DoesNotContain(Offline, second);
  }
}
