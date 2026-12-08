using System.Globalization;
using System.IO.BACnet;
using System.Net;
using System.Net.Sockets;

namespace VmsBacnet.Bacnet;

/// <summary>
/// The production BACnet/IP client: a routed address per panel, and a complete reading or nothing.
/// It reads only — object list, zone names and Present_Value. Writing, reset and DCC belong to the
/// test bench, never to this client.
/// </summary>
internal sealed class BacnetPanelClient : IBacnetPanelClient
{
  private readonly IBacnetPropertyReader _reader;
  private readonly ILogger<BacnetPanelClient> _logger;

  public BacnetPanelClient(string? localEndpointIp, ILogger<BacnetPanelClient> logger)
    : this(new BacnetStackReader(localEndpointIp), logger)
  {
  }

  internal BacnetPanelClient(IBacnetPropertyReader reader, ILogger<BacnetPanelClient> logger)
  {
    _reader = reader ?? throw new ArgumentNullException(nameof(reader));
    _logger = logger ?? throw new ArgumentNullException(nameof(logger));
  }

  public async Task<PanelReading?> ReadAsync(PanelConfig panel, CancellationToken ct)
  {
    var address = await AddressOfAsync(panel, ct);
    var device = new BacnetObjectId(
      BacnetObjectTypes.OBJECT_DEVICE, panel.DeviceInstance);

    var objectList = await _reader.ReadAsync(
      address, device, BacnetPropertyIds.PROP_OBJECT_LIST, ct);

    // The device lists itself, so an empty list is an incomplete read, not a panel without zones.
    // A partial manifest must never mark the missing zones absent.
    if (objectList.Count == 0)
      throw new InvalidDataException(
        $"BACnet panel {panel.Name} returned an empty object list");

    var zones = new List<ZoneReading>();
    foreach (var value in objectList)
    {
      if (value.Value is not BacnetObjectId id
          || id.Type != BacnetObjectTypes.OBJECT_LIFE_SAFETY_ZONE)
      {
        continue;
      }

      // Any failed read fails the whole sweep.
      var name = await _reader.ReadAsync(
        address, id, BacnetPropertyIds.PROP_OBJECT_NAME, ct);
      var present = await _reader.ReadAsync(
        address, id, BacnetPropertyIds.PROP_PRESENT_VALUE, ct);

      zones.Add(InterpretZone(id, name, present));
    }

    _logger.LogDebug(
      "Read BACnet panel {Panel} device {Instance}: {Zones} zone(s)",
      panel.Name, panel.DeviceInstance, zones.Count);
    return new PanelReading(panel.Name, zones);
  }

  /// <summary>
  /// The UDP destination of one panel. <c>host</c> may be a service name, as the compose bench
  /// config uses; the BACnet/IP address itself carries an IPv4 literal, so the name is resolved
  /// here. The port travels inside the address string: the third constructor argument is the
  /// BACnet network number, not the UDP port.
  /// </summary>
  internal static async Task<BacnetAddress> AddressOfAsync(
    PanelConfig panel, CancellationToken ct)
  {
    var host = await ResolveHostAsync(panel, ct);
    return new BacnetAddress(BacnetAddressTypes.IP, $"{host}:{panel.Port}")
    {
      RoutedSource = new BacnetAddress(
        BacnetAddressTypes.None, panel.Network, panel.AddressBytes()),
    };
  }

  // BACnet/IP carries IPv4 only: an IPv6 answer cannot be encoded, so it fails the sweep instead
  // of silently reaching the wrong place.
  private static async Task<string> ResolveHostAsync(PanelConfig panel, CancellationToken ct)
  {
    if (IPAddress.TryParse(panel.Host, out var literal))
    {
      return literal.AddressFamily == AddressFamily.InterNetwork
        ? literal.ToString()
        : throw new InvalidOperationException(
            $"BACnet panel {panel.Name} host '{panel.Host}' is not an IPv4 address");
    }

    var addresses = await Dns.GetHostAddressesAsync(panel.Host, ct);
    var ipv4 = addresses.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork);
    return ipv4 is not null
      ? ipv4.ToString()
      : throw new InvalidOperationException(
          $"BACnet panel {panel.Name} host '{panel.Host}' resolved to no IPv4 address");
  }

  // A zone without a Present_Value is a broken sweep, not a zone in an unknown state: reporting
  // it present would hide the failure, and the poller would reset its error counter on it.
  internal static ZoneReading InterpretZone(
    BacnetObjectId id, IList<BacnetValue> name, IList<BacnetValue> present)
  {
    if (present.Count == 0)
      throw new InvalidDataException(
        $"BACnet life-safety zone {id.Instance} returned no Present_Value");

    var zoneName = (name.Count > 0 ? name[0].Value : null) as string
                   ?? $"Zone-{id.Instance}";
    return new ZoneReading(
      id.Instance.ToString(CultureInfo.InvariantCulture),
      zoneName,
      StateOf(present[0].Value),
      Present: true);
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
