using System.Text.Json;

namespace VmsCfg.Tests;

// The wire shape of device-config-changed is part of the contract: snake_case keys, and device_ids
// and container_ids are addressing, not state. The topic belongs to the more than one service; a
// renamed key would be dropped in silence by every subscriber.
public class DeviceConfigNotifierTests
{
  [Fact]
  public void ThePayloadUsesSnakeCaseAndNamesBothEndsOfAHandover()
  {
    var payload = DeviceConfigNotifier.Payload(
      "camera", "onvif", ["camera-1"], ["node-a", "node-b"]);

    Assert.Equal(
      """{"kind":"camera","integration":"onvif","device_ids":["camera-1"],"container_ids":["node-a","node-b"]}""",
      JsonSerializer.Serialize(payload));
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
