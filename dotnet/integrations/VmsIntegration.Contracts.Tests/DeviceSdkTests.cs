using System.Text.Json;
using Google.Protobuf.WellKnownTypes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Vms.Cfg;
using VmsIntegration.Contracts;
using VmsIntegration.Testing;
using Xunit;

namespace VmsIntegration.Contracts.Tests;

// The SDK's two device-facing pieces: reading the registry through its own integration filter,
// and publishing a snapshot/event in the envelope the map reads.
public class DeviceSdkTests
{
  private const string IntegrationId = "test";
  private const string OtherIntegration = "other";
  private const string AppId = "vmstestsensor";
  private const string OtherInstanceAppId = "vmstestsensor-2";
  private const string Kind = "test_sensor";
  private const string FirstDevice = "11111111-1111-1111-1111-111111111111";
  private const string SecondDevice = "22222222-2222-2222-2222-222222222222";
  private const string ForeignDevice = "33333333-3333-3333-3333-333333333333";
  private const string OtherInstanceDevice = "66666666-6666-6666-6666-666666666666";
  private const string FirstLabel = "roof";
  private const string SecondLabel = "cellar";
  private const string ThresholdField = "threshold";
  private const long Threshold = 25;

  private static Device Device(string id, string integration, string label) => new()
  {
    Summary = new DeviceSummary
    {
      Id = id,
      Kind = Kind,
      Integration = integration,
      Name = label,
      Enabled = true,
      Generation = "44444444-4444-4444-4444-444444444444",
      ConfigRevision = 3,
    },
    Generic = new GenericConfig
    {
      Fields = new Struct
      {
        Fields =
        {
          ["label"] = Value.ForString(label),
          [ThresholdField] = Value.ForNumber(Threshold),
        },
      },
    },
  };

  private static VmsIntegrationOptions Options() => new()
  {
    IntegrationId = IntegrationId,
    AppId = AppId,
    CfgAppId = "vmscfg",
    Version = "1.0.0",
    ManifestPath = "manifest.yml",
    DevicePollInterval = TimeSpan.FromMilliseconds(50),
  };

  [Fact]
  public async Task TheSourceReadsOnlyItsOwnInstancesDevices()
  {
    using var cfg = FakeCfgHost.Start();
    cfg.Service.Devices[FirstDevice] = Device(FirstDevice, IntegrationId, FirstLabel);
    cfg.Service.Devices[SecondDevice] = Device(SecondDevice, IntegrationId, SecondLabel);
    cfg.Service.Devices[ForeignDevice] = Device(ForeignDevice, OtherIntegration, "foreign");
    cfg.Service.Devices[OtherInstanceDevice] =
      Device(OtherInstanceDevice, IntegrationId, "another instance");

    cfg.Service.Assignments[FirstDevice] = AppId;
    cfg.Service.Assignments[SecondDevice] = AppId;
    cfg.Service.Assignments[ForeignDevice] = AppId;
    cfg.Service.Assignments[OtherInstanceDevice] = OtherInstanceAppId;

    var source = new IntegrationDeviceSource(
      new ServiceCollection().BuildServiceProvider(), cfg.Client, Options(),
      NullLogger<IntegrationDeviceSource>.Instance);

    var devices = await source.ListAsync(default);

    Assert.Equal([FirstDevice, SecondDevice], devices.Select(device => device.Summary.Id));
    var first = devices[0];
    Assert.Equal(FirstLabel, first.Fields.Fields["label"].StringValue);
    Assert.Equal(Threshold, (long)first.Fields.Fields[ThresholdField].NumberValue);
  }

  [Theory]
  [InlineData(null, true)]
  [InlineData("", true)]
  [InlineData(IntegrationId, true)]
  [InlineData(OtherIntegration, false)]
  public void TheConfigurationSignalIsFilteredByIntegration(string? integration, bool addressed)
  {
    Assert.Equal(addressed, IntegrationDeviceSource.Addresses(integration, IntegrationId));
  }

  [Fact]
  public async Task ASnapshotCarriesTheFieldsTheMapReads()
  {
    var bus = new CapturingPublisher();
    var publisher = new DeviceStatePublisher(
      bus, new VmsIntegrationOptions { PubSubName = "pubsub" },
      NullLogger<DeviceStatePublisher>.Instance);

    await publisher.PublishSnapshotAsync(new DeviceSnapshotReport(
      Kind, FirstDevice, Reachable: true,
      Parts:
      [
        new DeviceStatePart("probe", "p1", Name: FirstLabel, State: "TEST_SENSOR_OPEN"),
        new DeviceStatePart("probe_child", "c1", ParentToken: "p1", State: "TEST_SENSOR_OK"),
      ],
      Features: ["telemetry"],
      Generation: "55555555-5555-5555-5555-555555555555",
      ConfigRevision: 9), default);

    var (topic, payload) = Assert.Single(bus.Published);
    Assert.Equal(DeviceStatePublisher.SnapshotTopic, topic);
    Assert.Equal(Kind, payload.GetProperty("source_kind").GetString());
    Assert.Equal(FirstDevice, payload.GetProperty("source_id").GetString());
    Assert.Equal("55555555-5555-5555-5555-555555555555", payload.GetProperty("generation").GetString());
    Assert.Equal(9ul, payload.GetProperty("config_revision").GetUInt64());
    Assert.Equal("telemetry", payload.GetProperty("features")[0].GetString());

    var parts = payload.GetProperty("parts");
    Assert.Equal("TEST_SENSOR_OPEN", parts[0].GetProperty("state").GetString());
    Assert.Equal("p1", parts[1].GetProperty("parent_token").GetString());
  }

  [Fact]
  public async Task EventsOfOnePartCarryOneEpochAndGrowingSequences()
  {
    var bus = new CapturingPublisher();
    var publisher = new DeviceStatePublisher(
      bus, new VmsIntegrationOptions { PubSubName = "pubsub" },
      NullLogger<DeviceStatePublisher>.Instance);

    await publisher.PublishEventAsync(
      new DeviceEventReport(Kind, FirstDevice, "probe", "p1", "TEST_SENSOR_OPEN"), default);
    await publisher.PublishEventAsync(
      new DeviceEventReport(Kind, FirstDevice, "probe", "p1", "TEST_SENSOR_OK"), default);

    var events = bus.Published.ToList();
    Assert.All(events, item => Assert.Equal(DeviceStatePublisher.EventTopic, item.Topic));
    Assert.Equal(1, events[0].Payload.GetProperty("seq").GetInt64());
    Assert.Equal(2, events[1].Payload.GetProperty("seq").GetInt64());
    Assert.Equal(
      events[0].Payload.GetProperty("epoch").GetString(),
      events[1].Payload.GetProperty("epoch").GetString());
    Assert.Equal("TEST_SENSOR_OK", events[1].Payload.GetProperty("state").GetString());
  }

  private sealed class CapturingPublisher : IEventPublisher
  {
    public List<(string Topic, JsonElement Payload)> Published { get; } = [];

    public Task PublishAsync(
      string pubSubName, string topic, JsonElement data, CancellationToken ct)
    {
      Published.Add((topic, data));
      return Task.CompletedTask;
    }
  }
}
