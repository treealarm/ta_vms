using Google.Protobuf.WellKnownTypes;
using Vms.Cfg;

namespace VmsBacnet.Tests;

// The registry's values are the panel; the adapter's parser is the verdict on what it can poll.
// A value the schema accepted but this parser rejects must become an invalid_configs entry, not a
// series of connection failures.
public class PanelConfigTests
{
  private const string DeviceId = "11111111-1111-1111-1111-111111111111";
  private const string Generation = "22222222-2222-2222-2222-222222222222";
  private const string PanelName = "fire panel";
  private const string NetworkKey = "bench";
  private const long DeviceInstance = 1002;
  private const long Network = 100;
  private const string Address = "01";
  private const string Host = "192.0.2.10";
  private const long Port = 47808;

  private static DeviceSummary Summary(string generation = Generation) => new()
  {
    Id = DeviceId,
    Kind = PanelProtocol.Kind,
    Integration = BacnetHost.IntegrationId,
    Name = PanelName,
    Enabled = true,
    Generation = generation,
    ConfigRevision = 3,
  };

  private static Struct Fields(
    long? deviceInstance = DeviceInstance,
    string networkKey = NetworkKey,
    long? network = Network,
    string address = Address,
    string host = Host,
    long? port = Port)
  {
    var fields = new Struct();
    fields.Fields["network_key"] = Value.ForString(networkKey);
    if (deviceInstance is { } instance)
      fields.Fields["device_instance"] = Value.ForNumber(instance);
    if (network is { } networkNumber)
      fields.Fields["network"] = Value.ForNumber(networkNumber);
    fields.Fields["address"] = Value.ForString(address);
    fields.Fields["host"] = Value.ForString(host);
    if (port is { } portNumber)
      fields.Fields["port"] = Value.ForNumber(portNumber);
    return fields;
  }

  [Fact]
  public void TheRegistryValuesBecomeThePanel()
  {
    Assert.True(PanelConfig.TryFrom(Summary(), Fields(), out var panel, out var errors));

    Assert.Empty(errors);
    Assert.Equal(PanelName, panel.Name);
    Assert.Equal(DeviceId, panel.DeviceId);
    Assert.Equal(NetworkKey, panel.NetworkKey);
    Assert.Equal(DeviceInstance, panel.DeviceInstance);
    Assert.Equal(Network, panel.Network);
    Assert.Equal(new byte[] { 0x01 }, panel.AddressBytes());
    Assert.Equal(Host, panel.Host);
    Assert.Equal(Port, panel.Port);
    Assert.Equal(Generation, panel.Generation);
    Assert.Equal(3ul, panel.ConfigRevision);
  }

  [Fact]
  public void APlaceholderPortDefaultsToTheBacnetPort()
  {
    Assert.True(PanelConfig.TryFrom(Summary(), Fields(port: null), out var panel, out _));

    Assert.Equal(PanelConfig.DefaultPort, panel.Port);
  }

  [Fact]
  public void AMissingRequiredFieldIsReportedByName()
  {
    var fields = Fields();
    fields.Fields.Remove("network_key");

    Assert.False(PanelConfig.TryFrom(Summary(), fields, out _, out var errors));
    Assert.Contains(errors, error =>
      error.Field == "network_key" && error.Code == "required");
  }

  [Fact]
  public void AWrongTypeIsReported()
  {
    var fields = Fields();
    fields.Fields["device_instance"] = Value.ForString("1002");

    Assert.False(PanelConfig.TryFrom(Summary(), fields, out _, out var errors));
    Assert.Contains(errors, error =>
      error.Field == "device_instance" && error.Code == "type");
  }

  [Fact]
  public void AnOutOfRangeNetworkOrPortIsReported()
  {
    Assert.False(PanelConfig.TryFrom(Summary(), Fields(network: 0), out _, out var networkErrors));
    Assert.Contains(networkErrors, error =>
      error.Field == "network" && error.Code == "range");

    Assert.False(PanelConfig.TryFrom(Summary(), Fields(port: 70000), out _, out var portErrors));
    Assert.Contains(portErrors, error =>
      error.Field == "port" && error.Code == "range");
  }

  [Theory]
  [InlineData("00")]
  [InlineData("0102")]
  public void AHexAddressIsAccepted(string address)
  {
    Assert.True(PanelConfig.TryFrom(Summary(), Fields(address: address), out _, out var errors));
    Assert.Empty(errors);
  }

  [Theory]
  [InlineData("1")]
  [InlineData("ZZ")]
  public void AMalformedAddressIsReported(string address)
  {
    Assert.False(PanelConfig.TryFrom(Summary(), Fields(address: address), out _, out var errors));
    Assert.Contains(errors, error =>
      error.Field == "address" && error.Code == "pattern");
  }

  [Fact]
  public void AnEmptyAddressIsReported()
  {
    Assert.False(PanelConfig.TryFrom(Summary(), Fields(address: ""), out _, out var errors));
    Assert.Contains(errors, error => error.Field == "address");
  }

  [Theory]
  [InlineData("bacnetsim")]
  [InlineData("127.0.0.1")]
  [InlineData("fire-panel.local")]
  public void AHostnameOrIpv4AddressIsAccepted(string host)
  {
    Assert.True(PanelConfig.TryFrom(Summary(), Fields(host: host), out _, out var errors));
    Assert.Empty(errors);
  }

  [Theory]
  [InlineData("////")]
  [InlineData("not a host")]
  [InlineData("host?")]
  [InlineData("::1")]
  public void AMalformedOrIpv6HostIsReported(string host)
  {
    Assert.False(PanelConfig.TryFrom(Summary(), Fields(host: host), out _, out var errors));
    Assert.Contains(errors, error =>
      error.Field == "host" && error.Code == "pattern");
  }

  [Fact]
  public void AnUndeclaredFieldIsReported()
  {
    var fields = Fields();
    fields.Fields["baud"] = Value.ForNumber(9600);

    Assert.False(PanelConfig.TryFrom(Summary(), fields, out _, out var errors));
    Assert.Contains(errors, error =>
      error.Field == "baud" && error.Code == "unknown_field");
  }

  [Fact]
  public void ARegistryGenerationThatIsNotAUuidIsReported()
  {
    Assert.False(
      PanelConfig.TryFrom(Summary(generation: "not-a-uuid"), Fields(), out _, out var errors));
    Assert.Contains(errors, error => error.Field == "generation");
  }
}
