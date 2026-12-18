using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;

namespace VmsCfg.Tests;

// The wire shape of device-config-changed is part of the contract: snake_case keys, and device_ids
// and container_ids are addressing, not state. The topic belongs to the more than one service; a
// renamed key would be dropped in silence by every subscriber.
public class DeviceConfigNotifierTests
{
  private const string OldNode = "node-a";
  private const string NewNode = "node-b";
  private const string Camera = "camera-1";
  private const string OtherCamera = "camera-2";
  private const string PubSubName = "pubsub";
  private const string StateStoreName = "statestore";

  [Fact]
  public void ThePayloadUsesSnakeCaseAndNamesBothEndsOfAHandover()
  {
    var payload = DeviceConfigNotifier.Payload(
      "camera", "onvif", [Camera], [OldNode, NewNode]);

    Assert.Equal(
      $$"""{"kind":"camera","integration":"onvif","device_ids":["{{Camera}}"],"container_ids":["{{OldNode}}","{{NewNode}}"]}""",
      JsonSerializer.Serialize(payload));
  }

  [Fact]
  public void AHandoverNamesTheNewContainerAndTheOneItLeft()
  {
    Assert.Equal([NewNode], DeviceConfigNotifier.Containers(null, NewNode));
    Assert.Equal([NewNode], DeviceConfigNotifier.Containers(NewNode, NewNode));
    Assert.Equal([OldNode, NewNode], DeviceConfigNotifier.Containers(OldNode, NewNode));
    Assert.Empty(DeviceConfigNotifier.Containers(OldNode, string.Empty));
  }

  [Fact]
  public void AnEmptyPayloadMeansEverything()
  {
    var payload = DeviceConfigNotifier.Payload("", "", [], []);

    Assert.Equal(
      """{"kind":"","integration":"","device_ids":[],"container_ids":[]}""",
      JsonSerializer.Serialize(payload));
  }

  [Fact]
  public void TheRuntimePayloadUsesSnakeCase()
  {
    var payload = RuntimeConfigNotifier.Payload(OldNode, [Camera]);

    Assert.Equal(
      $$"""{"server_id":"{{OldNode}}","camera_ids":["{{Camera}}"]}""",
      JsonSerializer.Serialize(payload));
  }

  [Fact]
  public void AnEmptyRuntimePayloadMeansEverything()
  {
    var payload = RuntimeConfigNotifier.Payload("", []);

    Assert.Equal(
      """{"server_id":"","camera_ids":[]}""",
      JsonSerializer.Serialize(payload));
  }

  [Fact]
  public void ACameraConfigEventNamesItsNode()
  {
    var events = DeviceConfigNotifier.CameraConfigEvents(
      [Camera], new Dictionary<string, string> { [Camera] = OldNode }, null);

    var single = Assert.Single(events);
    Assert.Equal([Camera], single.DeviceIds);
    Assert.Equal([OldNode], single.ContainerIds);
  }

  [Fact]
  public void AMoveNamesTheOldNodeAndTheNewOne()
  {
    var events = DeviceConfigNotifier.CameraConfigEvents(
      [Camera],
      new Dictionary<string, string> { [Camera] = NewNode },
      new Dictionary<string, string> { [Camera] = OldNode });

    var single = Assert.Single(events);
    Assert.Equal([Camera], single.DeviceIds);
    Assert.Equal([OldNode, NewNode], single.ContainerIds);
  }

  [Fact]
  public void ADeletedCameraStillNamesTheNodeItLeft()
  {
    var events = DeviceConfigNotifier.CameraConfigEvents(
      [Camera],
      new Dictionary<string, string>(),
      new Dictionary<string, string> { [Camera] = OldNode });

    var single = Assert.Single(events);
    Assert.Equal([Camera], single.DeviceIds);
    Assert.Equal([OldNode], single.ContainerIds);
  }

  [Fact]
  public void ADeletedCameraWithNoOldNodeIsUnscopedRatherThanLost()
  {
    var events = DeviceConfigNotifier.CameraConfigEvents(
      [Camera], new Dictionary<string, string>(), null);

    var single = Assert.Single(events);
    Assert.Equal([Camera], single.DeviceIds);
    Assert.Empty(single.ContainerIds);
  }

  [Fact]
  public void ABatchGroupsByContainerSet()
  {
    var otherCamera = OtherCamera;
    var events = DeviceConfigNotifier.CameraConfigEvents(
      [Camera, otherCamera],
      new Dictionary<string, string> { [Camera] = NewNode, [otherCamera] = OldNode },
      new Dictionary<string, string> { [Camera] = OldNode });

    Assert.Equal(2, events.Count);
    Assert.Equal([Camera], events[0].DeviceIds);
    Assert.Equal([OldNode, NewNode], events[0].ContainerIds);
    Assert.Equal([otherCamera], events[1].DeviceIds);
    Assert.Equal([OldNode], events[1].ContainerIds);
  }

  [Fact]
  public async Task PublishingAnEventWritesTheVersionAndSendsThePayload()
  {
    var notifier = new RecordingNotifier(scheduleDb: null!);

    await notifier.NotifyAsync("camera", "onvif", [], [], default);

    Assert.Equal(1, notifier.VersionWrites);
    var published = Assert.Single(notifier.Published);
    Assert.Equal("camera", published.Kind);
    Assert.Equal("onvif", published.Integration);
    Assert.Empty(published.DeviceIds);
    Assert.Empty(published.ContainerIds);
  }

  [Fact]
  public async Task AFailedPublishOrVersionWriteIsReportedAsWarnAndNotThrown()
  {
    var notifier = new RecordingNotifier(scheduleDb: null!)
    {
      FailVersion = true,
      FailPublish = true,
    };

    await notifier.NotifyAsync("camera", "onvif", [Camera], [OldNode], default);

    Assert.Empty(notifier.Published);
  }

  private sealed class RecordingNotifier(ScheduleDb scheduleDb)
    : DeviceConfigNotifier(
      scheduleDb,
      null!,
      new VmsCfgBusSettings(PubSubName, StateStoreName),
      NullLogger<DeviceConfigNotifier>.Instance)
  {
    public List<DeviceConfigChanged> Published { get; } = [];
    public int VersionWrites { get; private set; }
    public bool FailVersion { get; set; }
    public bool FailPublish { get; set; }

    protected override Task WriteVersionAsync(CancellationToken ct)
    {
      if (FailVersion)
        throw new InvalidOperationException("state store down");
      VersionWrites++;
      return Task.CompletedTask;
    }

    protected override Task PublishEventAsync(DeviceConfigChanged payload, CancellationToken ct)
    {
      if (FailPublish)
        throw new InvalidOperationException("bus down");
      Published.Add(payload);
      return Task.CompletedTask;
    }
  }
}
