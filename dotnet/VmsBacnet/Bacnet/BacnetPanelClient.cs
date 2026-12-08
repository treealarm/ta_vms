using System.Globalization;
using System.IO.BACnet;

namespace VmsBacnet.Bacnet;

/// <summary>
/// The production BACnet/IP client: one started stack for the process, a routed address per panel.
/// It reads only — object list, zone names and Present_Value. Writing, reset and DCC belong to the
/// test bench, never to this client.
/// </summary>
internal sealed class BacnetPanelClient : IBacnetPanelClient
{
  // The stack's own UDP port. It must not be 47808: that is the simulator's published port on the
  // same host during the bench.
  private const int LocalPort = 0xBAC1;

  private readonly BacnetClient _client;
  private readonly ILogger<BacnetPanelClient> _logger;

  public BacnetPanelClient(string? localEndpointIp, ILogger<BacnetPanelClient> logger)
  {
    _logger = logger;
    // A host with several interfaces cannot let the stack guess; BACNET_LOCAL_IP names the one.
    // A container with a single interface leaves it unset and the stack picks it.
    var transport = new BacnetIpUdpProtocolTransport(
      LocalPort, localEndpointIp: localEndpointIp);
    _client = new BacnetClient(transport) { Timeout = 5000, Retries = 1 };
    _client.Start();
  }

  public async Task<PanelReading?> ReadAsync(PanelConfig panel, CancellationToken ct)
  {
    var address = new BacnetAddress(
      BacnetAddressTypes.IP, panel.Host, (ushort)panel.Port)
    {
      RoutedSource = new BacnetAddress(
        BacnetAddressTypes.None, panel.Network, panel.AddressBytes()),
    };
    var device = new BacnetObjectId(
      BacnetObjectTypes.OBJECT_DEVICE, panel.DeviceInstance);

    var objectList = await _client.ReadPropertyAsync(
      address, device, BacnetPropertyIds.PROP_OBJECT_LIST, 0, uint.MaxValue, ct);

    var zones = new List<ZoneReading>();
    foreach (var value in objectList)
    {
      if (value.Value is not BacnetObjectId id
          || id.Type != BacnetObjectTypes.OBJECT_LIFE_SAFETY_ZONE)
      {
        continue;
      }

      // Any failed read fails the whole sweep: a partial manifest must never mark the missing
      // zones absent.
      var name = await _client.ReadPropertyAsync(
        address, id, BacnetPropertyIds.PROP_OBJECT_NAME, 0, uint.MaxValue, ct);
      var present = await _client.ReadPropertyAsync(
        address, id, BacnetPropertyIds.PROP_PRESENT_VALUE, 0, uint.MaxValue, ct);

      var zoneName = (name.Count > 0 ? name[0].Value : null) as string
                     ?? $"Zone-{id.Instance}";
      zones.Add(new ZoneReading(
        id.Instance.ToString(CultureInfo.InvariantCulture),
        zoneName,
        StateOf(present.Count > 0 ? present[0].Value : null),
        Present: true));
    }

    _logger.LogDebug(
      "Read BACnet panel {Panel} device {Instance}: {Zones} zone(s)",
      panel.Name, panel.DeviceInstance, zones.Count);
    return new PanelReading(panel.Name, zones);
  }

  // The bench profile: quiet, preAlarm, alarm, fault. Other Life Safety values are carried as
  // their number; the map's translator leaves a value it does not know alone.
  private static string? StateOf(object? value) => value is null
    ? null
    : Convert.ToUInt32(value, CultureInfo.InvariantCulture) switch
    {
      0 => "quiet",
      1 => "pre-alarm",
      2 => "alarm",
      3 => "fault",
      var other => other.ToString(CultureInfo.InvariantCulture),
    };
}
