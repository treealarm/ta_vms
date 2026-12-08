using System.Text.Json;

namespace VmsBacnet;

/// <summary>
/// One configured BACnet panel. <c>NetworkKey</c> is a logical identity, not the BACnet network
/// number: changing the router or DNET must not create a new device in the map, while changing the
/// key deliberately does. <c>Network</c> and <c>Address</c> are only the route to the panel.
/// </summary>
public sealed record PanelConfig
{
  public string Name { get; init; } = string.Empty;
  public string NetworkKey { get; init; } = string.Empty;
  public uint DeviceInstance { get; init; }
  public ushort Network { get; init; }
  public string Address { get; init; } = string.Empty;
  public string Host { get; init; } = string.Empty;
  public int Port { get; init; } = 47808;

  public byte[] AddressBytes() => Convert.FromHexString(Address);

  public static IReadOnlyList<PanelConfig> Load(string path)
  {
    if (string.IsNullOrWhiteSpace(path))
      throw new InvalidOperationException("BACNET_PANELS_FILE must name a panel configuration file");
    if (!File.Exists(path))
      throw new InvalidOperationException($"BACnet panels file '{path}' does not exist");

    var json = File.ReadAllText(path);
    List<PanelConfig>? panels;
    try
    {
      panels = JsonSerializer.Deserialize<List<PanelConfig>>(json, Options);
    }
    catch (JsonException ex)
    {
      throw new InvalidOperationException($"BACnet panels file '{path}' is not valid JSON: {ex.Message}", ex);
    }

    if (panels is null)
      throw new InvalidOperationException($"BACnet panels file '{path}' must contain a JSON array");

    foreach (var panel in panels)
      Validate(panel);

    var duplicate = panels
      .GroupBy(panel => (panel.NetworkKey, panel.DeviceInstance))
      .FirstOrDefault(group => group.Count() > 1);
    if (duplicate is not null)
    {
      throw new InvalidOperationException(
        $"BACnet panels '{duplicate.Key.NetworkKey}' / device {duplicate.Key.DeviceInstance} "
        + "is configured more than once");
    }

    return panels;
  }

  private static void Validate(PanelConfig panel)
  {
    if (string.IsNullOrWhiteSpace(panel.Name))
      throw new InvalidOperationException("A BACnet panel needs a name");
    if (string.IsNullOrWhiteSpace(panel.NetworkKey))
      throw new InvalidOperationException($"BACnet panel '{panel.Name}' needs a network_key");
    if (panel.DeviceInstance > 4194302)
      throw new InvalidOperationException($"BACnet panel '{panel.Name}' has an invalid device_instance");
    if (panel.Network is < 1 or > 65534)
      throw new InvalidOperationException($"BACnet panel '{panel.Name}' has an invalid network");
    if (panel.Port is < 1 or > 65535)
      throw new InvalidOperationException($"BACnet panel '{panel.Name}' has an invalid port");
    if (string.IsNullOrWhiteSpace(panel.Host))
      throw new InvalidOperationException($"BACnet panel '{panel.Name}' needs a host");
    if (string.IsNullOrWhiteSpace(panel.Address) || panel.Address.Length % 2 != 0)
      throw new InvalidOperationException($"BACnet panel '{panel.Name}' has an invalid address");
    try
    {
      _ = Convert.FromHexString(panel.Address);
    }
    catch (FormatException)
    {
      throw new InvalidOperationException($"BACnet panel '{panel.Name}' has an invalid address");
    }
  }

  private static readonly JsonSerializerOptions Options = new()
  {
    PropertyNameCaseInsensitive = true,
    PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
  };
}
