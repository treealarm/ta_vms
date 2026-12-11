using System;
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

namespace VmsMap.Tests;

// A snapshot applied while another message of the same device is in flight must not overtake it:
// the cursor a snapshot is compared against and the rows it writes are one step. The test holds the
// device's lock from a second connection, lets a newer cursor land while the snapshot waits, and
// proves the waiting snapshot is dropped rather than written. Enabled by VMS_MAP_TEST_DSN; the
// collection keeps these tests from running beside each other.
[Collection("postgis")]
public class DeviceSnapshotRacePostgresTests
{
  private const string Kind = "race_sensor";
  private const string Integration = "race";
  private const string DeviceId = "11111111-1111-1111-1111-111111111111";
  private const string SensorName = "race sensor";
  private const string State = "open";
  private const string PartKind = "probe";
  private const string PartToken = "1";
  private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

  private static DateTimeOffset At(int seconds) =>
    new DateTimeOffset(2026, 12, 8, 12, 0, 0, TimeSpan.Zero).AddSeconds(seconds);

  private static GenericDeviceTranslator Translator(VmsMapDbContext db)
  {
    var map = new MapDb(db);
    var stateService = new StateService(db);
    var states = new StatesUpdateService(stateService, map, db);
    var levels = new LevelService(db);
    var tracks = new TracksUpdateService(map, new TrackService(db, levels), new GeoService(db, levels));
    var updates = new MapUpdateService(db, map, tracks, states);

    return new GenericDeviceTranslator(
      db, TestWiring.DeviceNodes(db, map, updates).Devices,
      new ObjectStateWriter(db, stateService, states),
      new EventsWriter(db, new EventsService(db, map)),
      new DeviceFaultService(db, TestWiring.Alarms(db, map, states)),
      new DeviceFeatureStore(db), new DeviceStateDictionary(db),
      NullLogger<GenericDeviceTranslator>.Instance);
  }

  private static DeviceContext Context()
  {
    var descriptor = new DeviceKindDescriptor
    {
      Kind = Kind,
      Integration = Integration,
      ConfigStorage = "generic",
    };
    descriptor.States.Add(new StateDescriptor { Code = State, Class = "warning" });

    return new DeviceContext(
      new DeviceSummaryInfo(
        DeviceId, Kind, Integration, SensorName, Enabled: true, Generation: null,
        ConfigRevision: 1, ContainerId: string.Empty),
      descriptor,
      DeviceObjectId.For(Kind, DeviceId, DeviceObjectId.DevicePart, string.Empty));
  }

  private static DeviceSnapshotMessage Snapshot(string epoch, DateTimeOffset observedAt) =>
    new(Kind, DeviceId, Reachable: true, observedAt, epoch, null,
      [new DeviceSnapshotPartMessage(PartKind, PartToken, null, null, null, Present: true, State: State)],
      SensorName);

  [Fact]
  public async Task AnOlderSnapshotWaitsForTheDeviceLockAndIsDropped()
  {
    await using var race = await MapRace.OpenAsync(fresh: true);
    if (race is null)
      return;

    var translator = Translator(race.Second);
    var context = Context();
    var canonicalGuid = Guid.Parse(context.CanonicalObjectId);
    var newerEpoch = Guid.NewGuid();
    var newerCursor = At(900).UtcDateTime;
    var waitingEpoch = Guid.NewGuid().ToString();

    // The other writer holds the device's lock while the snapshot is on its way; the snapshot's
    // early cursor check sees nothing yet, so only the check under this lock can reject it.
    await using var firstTransaction = await race.First.Database.BeginTransactionAsync();
    await MapLocks.AcquireDeviceNodeAsync(race.First, Kind, DeviceId);

    var apply = Task.Run(() => translator.ApplySnapshotAsync(
      context, Snapshot(waitingEpoch, At(600)), CancellationToken.None));

    Assert.True(
      await race.WaitForAdvisoryWaiterAsync(MapLocks.DeviceNodeKey(Kind, DeviceId), Timeout),
      "the snapshot did not wait on the device's lock");

    // A newer observation lands first: the cursor moves past the waiting snapshot.
    var row = await race.First.DeviceNodes.SingleAsync(n => n.object_id == canonicalGuid);
    row.last_epoch = newerEpoch;
    row.last_observed_at = newerCursor;
    await race.First.SaveChangesAsync();
    await firstTransaction.CommitAsync();

    Assert.False(await apply.WaitAsync(Timeout), "the overtaken snapshot was applied");

    var stored = await race.First.DeviceNodes.AsNoTracking()
      .SingleAsync(n => n.object_id == canonicalGuid);
    Assert.Equal(newerCursor, stored.last_observed_at);

    // Nothing of the dropped observation reached the tree — not the state, not the event.
    var partGuid = Guid.Parse(DeviceObjectId.For(Kind, DeviceId, PartKind, PartToken));
    var states = await race.First.ObjectStates.AsNoTracking().Include(s => s.states)
      .FirstOrDefaultAsync(s => s.id == partGuid);
    Assert.True(states is null || states.states.Count == 0);
  }
}
