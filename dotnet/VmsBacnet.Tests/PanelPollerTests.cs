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
    PanelCatalog catalog, FakePanelClient client, CapturingPublisher publisher) =>
    new(catalog, client, publisher, TimeSpan.FromMilliseconds(10),
      NullLogger<PanelPoller>.Instance);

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
}
