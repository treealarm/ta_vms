using Microsoft.Extensions.Logging.Abstractions;
using VmsBacnet;
using VmsBacnet.Bacnet;

namespace VmsBacnet.Tests;

// Three complete failed sweeps make a panel offline; a complete sweep brings it back. A partial
// read is a failed sweep, never an empty manifest.
public class PanelPollerTests
{
  private const string PanelName = "fire panel";
  private const string NetworkKey = "bench";
  private const uint DeviceInstance = 1002;
  private const string ZoneToken = "1";
  private const string ZoneName = "zone 101";
  private const string AlarmState = "alarm";

  private static readonly PanelConfig Panel = new()
  {
    Name = PanelName,
    NetworkKey = NetworkKey,
    DeviceInstance = DeviceInstance,
    Network = 100,
    Address = "01",
    Host = "bacnetsim",
    Port = 47808,
  };

  private sealed class FakeClient : IBacnetPanelClient
  {
    public Func<PanelConfig, Task<PanelReading?>> Read { get; set; } =
      _ => Task.FromResult<PanelReading?>(null);

    public Task<PanelReading?> ReadAsync(PanelConfig panel, CancellationToken ct) => Read(panel);
  }

  private sealed class FakeSink : IDeviceSnapshotSink
  {
    public List<DeviceSnapshotPayload> Snapshots { get; } = [];

    public Task PublishAsync(DeviceSnapshotPayload snapshot)
    {
      Snapshots.Add(snapshot);
      return Task.CompletedTask;
    }
  }

  private static PanelPoller Poller(FakeClient client, FakeSink sink) =>
    new([Panel], client, sink, TimeSpan.Zero, NullLogger<PanelPoller>.Instance);

  private static PanelReading Reading() =>
    new(PanelName, [new ZoneReading(ZoneToken, ZoneName, AlarmState, Present: true)]);

  [Fact]
  public async Task ACompleteSweepPublishesTheZones()
  {
    var client = new FakeClient { Read = _ => Task.FromResult<PanelReading?>(Reading()) };
    var sink = new FakeSink();

    await Poller(client, sink).SweepAsync(Panel, default);

    var snapshot = Assert.Single(sink.Snapshots);
    Assert.True(snapshot.Reachable);
    Assert.Equal(PanelProtocol.SourceKind, snapshot.SourceKind);
    Assert.Equal(BacnetIdentity.For(NetworkKey, DeviceInstance).ToString(), snapshot.SourceId);
    var part = Assert.Single(snapshot.Parts);
    Assert.Equal(PanelProtocol.ZonePart, part.Kind);
    Assert.Equal(ZoneToken, part.Token);
    Assert.Equal(ZoneName, part.Name);
    Assert.Equal(AlarmState, part.State);
  }

  [Fact]
  public async Task ThreeFailuresPublishAnEmptyOfflineSnapshot()
  {
    var client = new FakeClient
    {
      Read = _ => throw new IOException("no answer"),
    };
    var sink = new FakeSink();
    var poller = Poller(client, sink);

    for (var attempt = 1; attempt <= PanelPoller.FailureThreshold; attempt++)
      await poller.SweepAsync(Panel, default);

    var snapshot = Assert.Single(sink.Snapshots);
    Assert.False(snapshot.Reachable);
    Assert.Empty(snapshot.Parts);
  }

  [Fact]
  public async Task ASuccessAfterFailuresResetsTheCounterAndRecovers()
  {
    var client = new FakeClient
    {
      Read = _ => throw new IOException("no answer"),
    };
    var sink = new FakeSink();
    var poller = Poller(client, sink);

    for (var attempt = 1; attempt <= PanelPoller.FailureThreshold; attempt++)
      await poller.SweepAsync(Panel, default);

    client.Read = _ => Task.FromResult<PanelReading?>(Reading());
    await poller.SweepAsync(Panel, default);

    Assert.Equal(2, sink.Snapshots.Count);
    Assert.False(sink.Snapshots[0].Reachable);
    Assert.True(sink.Snapshots[1].Reachable);
    Assert.Single(sink.Snapshots[1].Parts);
  }

  [Fact]
  public async Task ANullReadingCountsAsAFailure()
  {
    var client = new FakeClient { Read = _ => Task.FromResult<PanelReading?>(null) };
    var sink = new FakeSink();
    var poller = Poller(client, sink);

    for (var attempt = 1; attempt <= PanelPoller.FailureThreshold; attempt++)
      await poller.SweepAsync(Panel, default);

    var snapshot = Assert.Single(sink.Snapshots);
    Assert.False(snapshot.Reachable);
  }
}
