using System.Text.Json;

namespace VmsCfg.Tests;

// The wire shape of the purge signal is only addressing: the orchestrator scans VmsCfg for the
// authoritative deleting list, so the payload carries the kind and id and nothing else.
public class DevicePurgeNotifierTests
{
  private const string Kind = "camera";
  private const string DeviceId = "11111111-1111-1111-1111-111111111111";

  [Fact]
  public void ThePurgeRequestCarriesKindAndIdInSnakeCase()
  {
    var json = JsonSerializer.Serialize(DevicePurgeNotifier.Payload(Kind, DeviceId));

    using var document = JsonDocument.Parse(json);
    var root = document.RootElement;
    Assert.Equal(2, root.EnumerateObject().Count());
    Assert.Equal(Kind, root.GetProperty("kind").GetString());
    Assert.Equal(DeviceId, root.GetProperty("id").GetString());
  }
}
