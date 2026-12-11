using System.Text.RegularExpressions;
using Google.Protobuf.WellKnownTypes;
using Vms.Cfg;
using Vms.Integration;

namespace VmsBacnet;

/// <summary>
/// One BACnet panel as VmsCfg stores it. <c>NetworkKey</c> is a logical identity, not the BACnet
/// network number: changing the router or DNET must not create a new device in the map, while
/// changing the key deliberately does. <c>Network</c> and <c>Address</c> are only the route to the
/// panel.
/// </summary>
public sealed record PanelConfig
{
  public const int DefaultPort = 47808;

  public string Name { get; init; } = string.Empty;
  public string DeviceId { get; init; } = string.Empty;
  public string NetworkKey { get; init; } = string.Empty;
  public uint DeviceInstance { get; init; }
  public ushort Network { get; init; }
  public string Address { get; init; } = string.Empty;
  public string Host { get; init; } = string.Empty;
  public int Port { get; init; } = DefaultPort;
  public string Generation { get; init; } = string.Empty;
  public ulong ConfigRevision { get; init; }

  public byte[] AddressBytes() => Convert.FromHexString(Address);

  /// <summary>
  /// Builds one panel from the registry's summary and its generic configuration. A panel whose
  /// values do not parse is not polled at all: the catalog keeps the reason for <c>Health</c> and
  /// the log instead of turning it into a series of connection failures.
  /// </summary>
  public static bool TryFrom(
    DeviceSummary summary,
    Struct? fields,
    out PanelConfig panel,
    out IReadOnlyList<ConfigError> errors)
  {
    panel = null!;
    if (!TryRead(fields, out var values, out errors))
      return false;

    if (string.IsNullOrWhiteSpace(summary.Id) || !Guid.TryParse(summary.Id, out _))
    {
      errors = [Invalid("id", "the registry id is not a UUID")];
      return false;
    }

    if (string.IsNullOrWhiteSpace(summary.Generation) || !Guid.TryParse(summary.Generation, out _))
    {
      errors = [Invalid("generation", "the registry generation is not a UUID")];
      return false;
    }

    panel = new PanelConfig
    {
      Name = summary.Name,
      DeviceId = summary.Id,
      NetworkKey = values.NetworkKey,
      DeviceInstance = values.DeviceInstance,
      Network = values.Network,
      Address = values.Address,
      Host = values.Host,
      Port = values.Port,
      Generation = summary.Generation,
      ConfigRevision = summary.ConfigRevision,
    };
    return true;
  }

  // One parser for the poller and for ValidateConfig: the schema in the manifest already rejects
  // these values before the registry stores them, so this is the adapter's own verdict on what it
  // can actually poll, not a second copy of the schema.
  internal static bool TryRead(
    Struct? fields, out PanelValues values, out IReadOnlyList<ConfigError> errors)
  {
    var found = new List<ConfigError>();
    values = default;

    var map = fields?.Fields;
    if (map is not null)
    {
      foreach (var name in map.Keys.Where(name => !KnownFields.Contains(name)))
        found.Add(Error(name, "unknown_field", $"field '{name}' is not declared by this kind"));
    }

    var networkKey = RequiredText(map, NetworkKeyField, found);
    if (networkKey is not null && !NetworkKeyPattern.IsMatch(networkKey))
      found.Add(Error(NetworkKeyField, "pattern", "network_key has an unsupported character"));

    var deviceInstance = RequiredInteger(map, DeviceInstanceField, 0, 4194302, found);
    var network = RequiredInteger(map, NetworkField, 1, 65534, found);

    var address = RequiredText(map, AddressField, found);
    if (address is not null)
    {
      try
      {
        if (address.Length == 0 || address.Length % 2 != 0)
          throw new FormatException();
        _ = Convert.FromHexString(address);
      }
      catch (FormatException)
      {
        found.Add(Error(AddressField, "pattern", "address must be an even number of hex digits"));
        address = null;
      }
    }

    var host = RequiredText(map, HostField, found);
    if (host is not null && !IsHost(host))
    {
      found.Add(Error(HostField, "pattern", "host must be a DNS name or an IPv4 address"));
      host = null;
    }

    var port = OptionalInteger(map, PortField, DefaultPort, 1, 65535, found);

    errors = found;
    if (found.Count > 0)
      return false;

    values = new PanelValues(
      networkKey!,
      (uint)deviceInstance!.Value,
      (ushort)network!.Value,
      address!,
      host!,
      (int)port);
    return true;
  }

  // The BACnet/IP stack carries IPv4 only: an IPv6 literal is rejected here instead of failing
  // every sweep. A syntactically valid name that does not resolve later is a connection problem,
  // which is what it honestly is.
  private static bool IsHost(string host) =>
    host.Length <= 255
    && Uri.CheckHostName(host) is UriHostNameType.Dns or UriHostNameType.IPv4;

  private static string? RequiredText(
    IReadOnlyDictionary<string, Value>? map, string name, List<ConfigError> errors)
  {
    if (map is null || !map.TryGetValue(name, out var value))
    {
      errors.Add(Error(name, "required", $"{name} is required"));
      return null;
    }

    if (value.KindCase != Value.KindOneofCase.StringValue || string.IsNullOrEmpty(value.StringValue))
    {
      errors.Add(Error(name, "type", $"{name} must be a non-empty string"));
      return null;
    }

    return value.StringValue;
  }

  private static long? RequiredInteger(
    IReadOnlyDictionary<string, Value>? map,
    string name,
    long min,
    long max,
    List<ConfigError> errors)
  {
    if (map is null || !map.ContainsKey(name))
    {
      errors.Add(Error(name, "required", $"{name} is required"));
      return null;
    }

    var value = Integer(map, name, errors);
    if (value is not null && (value < min || value > max))
    {
      errors.Add(Error(name, "range", $"{name} must be between {min} and {max}"));
      return null;
    }

    return value;
  }

  private static long OptionalInteger(
    IReadOnlyDictionary<string, Value>? map,
    string name,
    long defaultValue,
    long min,
    long max,
    List<ConfigError> errors)
  {
    if (map is null || !map.ContainsKey(name))
      return defaultValue;

    var value = Integer(map, name, errors);
    if (value is null)
      return defaultValue;

    if (value < min || value > max)
    {
      errors.Add(Error(name, "range", $"{name} must be between {min} and {max}"));
      return defaultValue;
    }

    return value.Value;
  }

  private static long? Integer(
    IReadOnlyDictionary<string, Value> map, string name, List<ConfigError> errors)
  {
    if (!map.TryGetValue(name, out var value))
      return null;

    if (value.KindCase != Value.KindOneofCase.NumberValue
        || !double.IsFinite(value.NumberValue)
        || Math.Floor(value.NumberValue) != value.NumberValue
        || value.NumberValue < long.MinValue
        || value.NumberValue > long.MaxValue)
    {
      errors.Add(Error(name, "type", $"{name} must be an integer"));
      return null;
    }

    return (long)value.NumberValue;
  }

  private static ConfigError Error(string field, string code, string message) => new()
  {
    Field = field,
    Code = code,
    Message = message,
  };

  private static ConfigError Invalid(string field, string message) => Error(field, "invalid", message);

  private const string NetworkKeyField = "network_key";
  private const string DeviceInstanceField = "device_instance";
  private const string NetworkField = "network";
  private const string AddressField = "address";
  private const string HostField = "host";
  private const string PortField = "port";

  private static readonly HashSet<string> KnownFields = new(StringComparer.Ordinal)
  {
    NetworkKeyField, DeviceInstanceField, NetworkField, AddressField, HostField, PortField,
  };

  private static readonly Regex NetworkKeyPattern = new(
    @"\A[A-Za-z0-9._:-]{1,64}\z",
    RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
}

/// <summary>The panel values the manifest declares, already parsed and range-checked.</summary>
internal readonly record struct PanelValues(
  string NetworkKey,
  uint DeviceInstance,
  ushort Network,
  string Address,
  string Host,
  int Port);
