using VmsBacnet;

namespace VmsBacnet.Tests;

// The panel file is required configuration: a missing, malformed or duplicate entry must stop the
// service rather than quietly produce no panels or two pollers for one device.
public class PanelConfigTests
{
  private const string EmptyArray = "[]";
  private const string ValidPanel = """
    [
      {
        "name": "fire panel",
        "network_key": "bench",
        "device_instance": 1002,
        "network": 100,
        "address": "01",
        "host": "bacnetsim",
        "port": 47808
      }
    ]
    """;
  private const string DuplicatePanel = """
    [
      { "name": "one", "network_key": "bench", "device_instance": 1002,
        "network": 100, "address": "01", "host": "s1", "port": 47808 },
      { "name": "two", "network_key": "bench", "device_instance": 1002,
        "network": 100, "address": "02", "host": "s2", "port": 47808 }
    ]
    """;
  private const string MissingKey = """
    [
      { "name": "panel", "device_instance": 1002, "network": 100,
        "address": "01", "host": "s", "port": 47808 }
    ]
    """;

  private static string Write(string json)
  {
    var path = Path.Combine(Path.GetTempPath(), $"panels-{Guid.NewGuid():N}.json");
    File.WriteAllText(path, json);
    return path;
  }

  private static void Delete(string path) => File.Delete(path);

  [Fact]
  public void AnEmptyArrayIsAQuietConfiguration()
  {
    var path = Write(EmptyArray);
    try
    {
      Assert.Empty(PanelConfig.Load(path));
    }
    finally
    {
      Delete(path);
    }
  }

  [Fact]
  public void ThePanelFieldsSurviveTheFile()
  {
    var path = Write(ValidPanel);
    try
    {
      var panel = Assert.Single(PanelConfig.Load(path));

      Assert.Equal("fire panel", panel.Name);
      Assert.Equal("bench", panel.NetworkKey);
      Assert.Equal(1002u, panel.DeviceInstance);
      Assert.Equal((ushort)100, panel.Network);
      Assert.Equal(new byte[] { 0x01 }, panel.AddressBytes());
      Assert.Equal("bacnetsim", panel.Host);
      Assert.Equal(47808, panel.Port);
    }
    finally
    {
      Delete(path);
    }
  }

  [Fact]
  public void TheSameLogicalPanelTwiceIsAConfigurationError()
  {
    var path = Write(DuplicatePanel);
    try
    {
      Assert.Throws<InvalidOperationException>(() => PanelConfig.Load(path));
    }
    finally
    {
      Delete(path);
    }
  }

  [Fact]
  public void ANetworkKeyIsRequired()
  {
    var path = Write(MissingKey);
    try
    {
      Assert.Throws<InvalidOperationException>(() => PanelConfig.Load(path));
    }
    finally
    {
      Delete(path);
    }
  }

  [Fact]
  public void AMissingOrMalformedFileIsAnError()
  {
    Assert.Throws<InvalidOperationException>(() => PanelConfig.Load("/does/not/exist.json"));

    var path = Write("{ not json");
    try
    {
      Assert.Throws<InvalidOperationException>(() => PanelConfig.Load(path));
    }
    finally
    {
      Delete(path);
    }
  }
}
