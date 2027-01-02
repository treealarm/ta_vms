using Microsoft.Extensions.Logging.Abstractions;
using VmsBacnet.Bacnet;
using VmsIntegration.Contracts;

namespace VmsBacnet.Tests;

// One complete snapshot per panel per cycle; three failed sweeps publish the unreachable transition
// once; a success repairs it. A configuration that changed mid-cycle is not published at all.
public class PanelPollerTests
{
  private const string ZoneToken = "1";
  private const string ZoneName = "zone 101";

  private static PanelReading Reading() => new(
    PanelFixtures.PanelName,
    [new ZoneReading(ZoneToken, ZoneName, FireStates.FireAlarm, Present: true)]);

  private static PanelPoller Poller(
    PanelCatalog catalog, FakePanelClient client, IDeviceStatePublisher publisher) =>
    new(catalog, client, publisher, TimeSpan.FromMilliseconds(10),
      NullLogger<PanelPoller>.Instance);

  /// <summary>A publisher whose broker can be away: it records what it delivered and what it lost.</summary>
  private sealed class FlakyPublisher : IDeviceStatePublisher
  {
    public List<DeviceSnapshotReport> Snapshots { get; } = [];
    public int FailedAttempts { get; private set; }
    public bool Fail { get; set; }

    public Task PublishSnapshotAsync(DeviceSnapshotReport snapshot, CancellationToken ct)
    {
      if (Fail)
      {
        FailedAttempts++;
        throw new IOException("the broker is away");
      }

      Snapshots.Add(snapshot);
      return Task.CompletedTask;
    }

    public Task PublishEventAsync(DeviceEventReport evt, CancellationToken ct)
    {
      if (Fail)
      {
        FailedAttempts++;
        throw new IOException("the broker is away");
      }

      return Task.CompletedTask;
    }
  }

  [Fact]
  public async Task ACompleteSweepPublishesThePanelAndItsZones()
  {
    var catalog = PanelFixtures.Catalog();
    var device = PanelFixtures.Device();
    catalog.Apply([device]);
    var panel = PanelFixtures.Panel(device);

    var publisher = new CapturingPublisher();
    var client = new FakePanelClient { Read = _ => Task.FromResult<PanelReading?>(Reading()) };

    await Poller(catalog, client, publisher).SweepAsync(panel, default);

    var snapshot = Assert.Single(publisher.Snapshots);
    Assert.Equal(PanelProtocol.Kind, snapshot.Kind);
    Assert.Equal(panel.DeviceId, snapshot.DeviceId);
    Assert.True(snapshot.Reachable);
    Assert.Equal(panel.Generation, snapshot.Generation);
    Assert.Equal(panel.ConfigRevision, snapshot.ConfigRevision);

    var part = Assert.Single(snapshot.Parts);
    Assert.Equal(PanelProtocol.ZonePart, part.Kind);
    Assert.Equal(ZoneToken, part.Token);
    Assert.Equal(ZoneName, part.Name);
    Assert.Equal(FireStates.FireAlarm, part.State);
    Assert.Null(part.ParentToken);
  }

  [Fact]
  public async Task ThreeFailuresPublishOneOfflineSnapshotAndTheNextFailureIsSilent()
  {
    var catalog = PanelFixtures.Catalog();
    var device = PanelFixtures.Device();
    catalog.Apply([device]);
    var panel = PanelFixtures.Panel(device);

    var publisher = new CapturingPublisher();
    var client = new FakePanelClient { Read = _ => throw new IOException("no answer") };
    var poller = Poller(catalog, client, publisher);

    for (var attempt = 1; attempt <= PanelPoller.FailureThreshold + 1; attempt++)
      await poller.SweepAsync(panel, default);

    var snapshot = Assert.Single(publisher.Snapshots);
    Assert.False(snapshot.Reachable);
    Assert.Empty(snapshot.Parts);
  }

  [Fact]
  public async Task ASuccessAfterFailuresPublishesTheZonesAgain()
  {
    var catalog = PanelFixtures.Catalog();
    var device = PanelFixtures.Device();
    catalog.Apply([device]);
    var panel = PanelFixtures.Panel(device);

    var publisher = new CapturingPublisher();
    var client = new FakePanelClient { Read = _ => throw new IOException("no answer") };
    var poller = Poller(catalog, client, publisher);

    for (var attempt = 1; attempt <= PanelPoller.FailureThreshold; attempt++)
      await poller.SweepAsync(panel, default);

    client.Read = _ => Task.FromResult<PanelReading?>(Reading());
    await poller.SweepAsync(panel, default);

    Assert.Equal(2, publisher.Snapshots.Count);
    Assert.False(publisher.Snapshots[0].Reachable);
    Assert.True(publisher.Snapshots[1].Reachable);
    Assert.Single(publisher.Snapshots[1].Parts);
  }

  [Fact]
  public async Task AConfigurationChangedMidCycleIsNotPublished()
  {
    var catalog = PanelFixtures.Catalog();
    var device = PanelFixtures.Device();
    catalog.Apply([device]);
    var oldPanel = PanelFixtures.Panel(device);

    var publisher = new CapturingPublisher();
    var client = new FakePanelClient
    {
      Read = _ =>
      {
        catalog.Apply([PanelFixtures.Device(revision: 4)]);
        return Task.FromResult<PanelReading?>(Reading());
      },
    };

    await Poller(catalog, client, publisher).SweepAsync(oldPanel, default);

    Assert.Empty(publisher.Snapshots);
    Assert.False(catalog.IsCurrent(oldPanel));
  }

  [Fact]
  public async Task ANewConfigurationStartsItsOwnFailureSeries()
  {
    var catalog = PanelFixtures.Catalog();
    var device = PanelFixtures.Device();
    catalog.Apply([device]);
    var firstPanel = PanelFixtures.Panel(device);

    var publisher = new CapturingPublisher();
    var client = new FakePanelClient { Read = _ => throw new IOException("no answer") };
    var poller = Poller(catalog, client, publisher);

    for (var attempt = 1; attempt <= PanelPoller.FailureThreshold; attempt++)
      await poller.SweepAsync(firstPanel, default);
    Assert.Single(publisher.Snapshots);

    var changed = PanelFixtures.Device(revision: 4);
    catalog.Apply([changed]);
    var secondPanel = PanelFixtures.Panel(changed);

    // The new configuration owes only its own failures, not the old one's.
    await poller.SweepAsync(secondPanel, default);
    await poller.SweepAsync(secondPanel, default);
    Assert.Single(publisher.Snapshots);

    await poller.SweepAsync(secondPanel, default);
    Assert.Equal(2, publisher.Snapshots.Count);
    Assert.False(publisher.Snapshots[1].Reachable);
  }

  [Fact]
  public async Task AFailedDeliveryDoesNotMarkThePanelUnreachable()
  {
    var catalog = PanelFixtures.Catalog();
    var device = PanelFixtures.Device();
    catalog.Apply([device]);
    var panel = PanelFixtures.Panel(device);

    var publisher = new FlakyPublisher { Fail = true };
    var client = new FakePanelClient { Read = _ => Task.FromResult<PanelReading?>(Reading()) };
    var poller = Poller(catalog, client, publisher);

    for (var attempt = 1; attempt <= PanelPoller.FailureThreshold + 1; attempt++)
      await poller.SweepAsync(panel, default);

    // The panel answered every time; only the broker was away.
    Assert.Empty(publisher.Snapshots);
    Assert.Equal(PanelPoller.FailureThreshold + 1, publisher.FailedAttempts);
    Assert.Null(poller.LastError);
  }

  [Fact]
  public async Task AnUndeliveredOutageIsRetriedUntilItLands()
  {
    var catalog = PanelFixtures.Catalog();
    var device = PanelFixtures.Device();
    catalog.Apply([device]);
    var panel = PanelFixtures.Panel(device);

    var publisher = new FlakyPublisher { Fail = true };
    var client = new FakePanelClient { Read = _ => throw new IOException("no answer") };
    var poller = Poller(catalog, client, publisher);

    for (var attempt = 1; attempt <= PanelPoller.FailureThreshold; attempt++)
      await poller.SweepAsync(panel, default);

    // The third failed read is the transition; its delivery was lost, which is not a fourth
    // panel failure and must not throw out of the sweep.
    Assert.Empty(publisher.Snapshots);
    Assert.Equal(1, publisher.FailedAttempts);
    Assert.NotNull(poller.LastError);

    publisher.Fail = false;
    await poller.SweepAsync(panel, default);

    var snapshot = Assert.Single(publisher.Snapshots);
    Assert.False(snapshot.Reachable);

    // Delivered once, and then the failures say nothing new until a read succeeds.
    await poller.SweepAsync(panel, default);
    Assert.Single(publisher.Snapshots);
  }

  [Fact]
  public async Task AnErrorIsForgottenWhenThePanelIsRemoved()
  {
    var catalog = PanelFixtures.Catalog();
    var device = PanelFixtures.Device();
    catalog.Apply([device]);
    var panel = PanelFixtures.Panel(device);

    var publisher = new CapturingPublisher();
    var client = new FakePanelClient { Read = _ => throw new IOException("no answer") };
    var poller = Poller(catalog, client, publisher);

    await poller.SweepAsync(panel, default);
    Assert.NotNull(poller.LastError);

    catalog.Apply([]);
    await poller.SweepAllAsync(default);

    Assert.Null(poller.LastError);
  }

  [Fact]
  public async Task SnapshotDifferencesEmitFireTransitionsAndUnknownOrVanishedZonesChangeNothing()
  {
    var catalog = PanelFixtures.Catalog();
    var device = PanelFixtures.Device();
    catalog.Apply([device]);
    var panel = PanelFixtures.Panel(device);
    var publisher = new CapturingPublisher();
    var client = new FakePanelClient();
    var poller = Poller(catalog, client, publisher);

    PanelReading Zone(string? state, bool present = true) =>
      new(PanelFixtures.PanelName,
        [new ZoneReading(ZoneToken, ZoneName, state, present)]);
    client.Read = _ => Task.FromResult<PanelReading?>(Zone(FireStates.Norm));
    await poller.SweepAsync(panel, default);
    Assert.Empty(publisher.Events);

    client.Read = _ => Task.FromResult<PanelReading?>(Zone(FireStates.FireAlarm));
    await poller.SweepAsync(panel, default);

    // The transition comes before the snapshot it was derived from.
    Assert.Equal(["snapshot", "event", "snapshot"], publisher.Order);
    var alarm = Assert.Single(publisher.Events);
    Assert.Equal(PanelProtocol.Kind, alarm.Kind);
    Assert.Equal(panel.DeviceId, alarm.DeviceId);
    Assert.Equal(PanelProtocol.ZonePart, alarm.PartKind);
    Assert.Equal(ZoneToken, alarm.Token);
    Assert.Equal(FireStates.FireAlarm, alarm.State);

    // An unknown state and a vanished zone (or a zone reported as not present) are not NORM:
    // neither emits a transition and the stable previous condition stays FIRE_ALARM.
    client.Read = _ => Task.FromResult<PanelReading?>(Zone("supervisory"));
    await poller.SweepAsync(panel, default);
    client.Read = _ => Task.FromResult<PanelReading?>(new PanelReading(
      PanelFixtures.PanelName, []));
    await poller.SweepAsync(panel, default);
    client.Read = _ => Task.FromResult<PanelReading?>(Zone(FireStates.Norm, present: false));
    await poller.SweepAsync(panel, default);
    Assert.Single(publisher.Events);

    // The panel's NORM is the clear: one transition from the last stable condition.
    client.Read = _ => Task.FromResult<PanelReading?>(Zone(FireStates.Norm));
    await poller.SweepAsync(panel, default);
    var normal = publisher.Events.Last();
    Assert.Equal(FireStates.Norm, normal.State);
    Assert.Equal(2, publisher.Events.Count);

    // A repeated snapshot of the same condition is not a transition, including after a restart
    // of the poller whose first snapshot is the same NORM (no initial NORM event).
    await poller.SweepAsync(panel, default);
    Assert.Equal(2, publisher.Events.Count);
    var restartedPublisher = new CapturingPublisher();
    var restarted = Poller(catalog, client, restartedPublisher);
    await restarted.SweepAsync(panel, default);
    Assert.Empty(restartedPublisher.Events);
    Assert.Single(restartedPublisher.Snapshots);
  }

  [Fact]
  public async Task NormAlarmNormAcrossConnectionsKeepsOneStableCondition()
  {
    var catalog = PanelFixtures.Catalog();
    var device = PanelFixtures.Device();
    catalog.Apply([device]);
    var panel = PanelFixtures.Panel(device);
    var publisher = new CapturingPublisher();
    var client = new FakePanelClient();
    var poller = Poller(catalog, client, publisher);

    PanelReading Zone(string state, bool present = true) =>
      new(PanelFixtures.PanelName,
        [new ZoneReading(ZoneToken, ZoneName, state, present)]);
    async Task OutageAsync()
    {
      client.Read = _ => throw new IOException("panel unreachable");
      for (var attempt = 1; attempt <= PanelPoller.FailureThreshold; attempt++)
        await poller.SweepAsync(panel, default);
    }

    client.Read = _ => Task.FromResult<PanelReading?>(Zone(FireStates.Norm));
    await poller.SweepAsync(panel, default);
    Assert.Empty(publisher.Events);

    // The panel alarms, the connection drops, and it reports the alarm again on reconnect: the
    // stable previous condition survived the outage, so no second transition is emitted.
    client.Read = _ => Task.FromResult<PanelReading?>(Zone(FireStates.FireAlarm));
    await poller.SweepAsync(panel, default);
    await OutageAsync();
    Assert.False(publisher.Snapshots.Last().Reachable);
    Assert.Equal(FireStates.FireAlarm, Assert.Single(publisher.Events).State);

    client.Read = _ => Task.FromResult<PanelReading?>(Zone(FireStates.FireAlarm));
    await poller.SweepAsync(panel, default);
    Assert.Single(publisher.Events);
    Assert.True(publisher.Snapshots.Last().Reachable);

    // Another outage and the NORM after reconnect clear the alarm once; a repeated NORM is quiet.
    await OutageAsync();
    client.Read = _ => Task.FromResult<PanelReading?>(Zone(FireStates.Norm));
    await poller.SweepAsync(panel, default);
    Assert.Equal(2, publisher.Events.Count);
    Assert.Equal(FireStates.Norm, publisher.Events.Last().State);
    await poller.SweepAsync(panel, default);
    Assert.Equal(2, publisher.Events.Count);
  }

  [Fact]
  public async Task AFailedTransitionDeliveryKeepsTheStablePreviousForTheNextSweep()
  {
    var catalog = PanelFixtures.Catalog();
    var device = PanelFixtures.Device();
    catalog.Apply([device]);
    var panel = PanelFixtures.Panel(device);
    var publisher = new FlakyPublisher();
    var client = new FakePanelClient
    {
      Read = _ => Task.FromResult<PanelReading?>(new PanelReading(
        PanelFixtures.PanelName,
        [new ZoneReading(ZoneToken, ZoneName, FireStates.Norm, Present: true)])),
    };
    var poller = Poller(catalog, client, publisher);
    await poller.SweepAsync(panel, default);
    Assert.Single(publisher.Snapshots);

    client.Read = _ => Task.FromResult<PanelReading?>(new PanelReading(
      PanelFixtures.PanelName,
      [new ZoneReading(ZoneToken, ZoneName, FireStates.FireAlarm, Present: true)]));
    publisher.Fail = true;
    await poller.SweepAsync(panel, default);
    Assert.Equal(1, publisher.FailedAttempts);
    Assert.Single(publisher.Snapshots);

    publisher.Fail = false;
    await poller.SweepAsync(panel, default);
    Assert.Equal(2, publisher.Snapshots.Count);
    Assert.Equal(FireStates.FireAlarm, publisher.Snapshots[1].Parts.Single().State);
  }
}
