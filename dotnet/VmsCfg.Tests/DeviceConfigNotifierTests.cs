using System.Text.Json;

namespace VmsCfg.Tests;

// The wire shape of device-config-changed is part of the contract: snake_case keys, and device_ids
// and container_ids are addressing, not state. The topic belongs to the more than one service; a
// renamed key would be dropped in silence by every subscriber.
public class DeviceConfigNotifierTests
{
  private const string OldNode = "node-a";
  private const string NewNode = "node-b";

  [Fact]
  public void ThePayloadUsesSnakeCaseAndNamesBothEndsOfAHandover()
  {
    var payload = DeviceConfigNotifier.Payload(
      "camera", "onvif", ["camera-1"], [OldNode, NewNode]);

    Assert.Equal(
      $$"""{"kind":"camera","integration":"onvif","device_ids":["camera-1"],"container_ids":["{{OldNode}}","{{NewNode}}"]}""",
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
}
