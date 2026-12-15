using Google.Protobuf.WellKnownTypes;
using Vms.Cfg;
using Vms.Integration;
using VmsIntegration.Contracts;

namespace VmsTestSensor.Tests;

// The adapter is also the reference example: its own behaviour is stated here, while the
// contract-wide shape is covered by AdapterContractTests.
public class TestSensorServiceTests
{
  private const string DeviceId = "sensor-1";
  private const string ThresholdField = "threshold";
  private const string AlarmThresholdField = "alarm_threshold";
  private const string ValueField = "value";
  private const string DefaultThreshold = "10";
  private const string DefaultAlarmThreshold = "500";

  [Fact]
  public async Task ValidateConfigRequiresALabel()
  {
    var service = CreateService();

    var response = await service.ValidateConfig(new ValidateConfigRequest
    {
      Device = Device(),
      Config = new Struct(),
    }, null!);

    Assert.False(response.Valid);
    Assert.Contains(response.Errors, e => e.Field == "label" && e.Code == "required");
  }

  [Fact]
  public async Task ValidateConfigChecksBothThresholdsAndRejectsUnknownFields()
  {
    var service = CreateService();

    var response = await service.ValidateConfig(new ValidateConfigRequest
    {
      Device = Device(),
      Config = new Struct
      {
        Fields =
        {
          ["label"] = Value.ForString("sensor"),
          [ThresholdField] = Value.ForNumber(1001),
          [AlarmThresholdField] = Value.ForNumber(1001),
          ["unexpected"] = Value.ForBool(true),
        },
      },
    }, null!);

    Assert.False(response.Valid);
    Assert.Contains(response.Errors, e => e.Field == ThresholdField && e.Code == "range");
    Assert.Contains(response.Errors, e => e.Field == AlarmThresholdField && e.Code == "range");
    Assert.Contains(response.Errors, e => e.Field == "unexpected" && e.Code == "unknown_field");
  }

  [Fact]
  public async Task PingIsIdempotentAndAnUnknownCommandIsRefused()
  {
    var service = CreateService();

    var first = await service.ExecuteCommand(Command("ping", "request-1"), null!);
    var second = await service.ExecuteCommand(Command("ping", "request-2"), null!);

    Assert.True(first.Accepted);
    Assert.True(second.Accepted);
    Assert.True(first.Result.Fields["pong"].BoolValue);

    var unknown = await service.ExecuteCommand(Command("explode", "request-3"), null!);
    Assert.False(unknown.Accepted);
    Assert.False(string.IsNullOrEmpty(unknown.Error));
  }

  [Fact]
  public async Task ARepeatedRequestIdReturnsTheFirstResultWithoutTouchingState()
  {
    var service = CreateService();

    var first = await service.ExecuteCommand(
      ThresholdCommand("request-1", 50), null!);
    Assert.True(first.Accepted);

    // The second call has the same identity but different parameters: the first execution's
    // answer is returned and the device keeps the value it was given.
    var repeated = await service.ExecuteCommand(
      ThresholdCommand("request-1", 900), null!);

    Assert.Equal(first.Result, repeated.Result);
    Assert.Equal(50, repeated.Result.Fields["threshold"].NumberValue);

    var probe = await service.ProbeDevice(new ProbeDeviceRequest { Device = Device() }, null!);
    Assert.Equal(50, probe.Device.Fields["threshold"].NumberValue);
  }

  [Fact]
  public async Task ConcurrentRequestsWithTheSameRequestIdExecuteOnce()
  {
    var service = CreateService();
    const int callers = 8;

    // Task.Run rather than a plain task list: the call itself must run on several threads for
    // the check-execute-store sequence to race.
    var responses = await Task.WhenAll(Enumerable.Range(1, callers).Select(index =>
      Task.Run(() => service.ExecuteCommand(
        ThresholdCommand("request-1", index * 10), null!))));

    var first = responses.First();
    Assert.All(responses, response => Assert.Equal(first.Result, response.Result));

    var probe = await service.ProbeDevice(new ProbeDeviceRequest { Device = Device() }, null!);
    Assert.Equal(
      first.Result.Fields["threshold"].NumberValue,
      probe.Device.Fields["threshold"].NumberValue);
  }

  [Fact]
  public async Task DiscoverReturnsTheDeclaredCandidateFields()
  {
    var service = CreateService();

    var response = await service.Discover(new DiscoverRequest
    {
      Kind = "test_sensor",
      Integration = "test",
    }, null!);

    Assert.NotEmpty(response.Devices);
    Assert.All(response.Devices, device =>
    {
      Assert.True(device.Fields.Fields.ContainsKey("label"));
      Assert.True(device.Fields.Fields.ContainsKey("threshold"));
    });
  }

  [Fact]
  public async Task TheReadingMovesTheStateThroughTheDeclaredCodes()
  {
    var service = CreateService();
    var changes = new List<string>();
    service.StateChanged += changes.Add;

    var open = await service.ExecuteCommand(ValueCommand("request-1", 10), null!);
    var alarm = await service.ExecuteCommand(ValueCommand("request-2", 500), null!);

    Assert.True(open.Accepted);
    Assert.Equal(TestSensorService.OpenState, open.Result.Fields["state"].StringValue);
    Assert.Equal(TestSensorService.AlarmState, alarm.Result.Fields["state"].StringValue);
    Assert.Equal([DeviceId, DeviceId], changes);
  }

  [Fact]
  public async Task TheConfigurationNamesTheDeviceAndItsThresholds()
  {
    var service = CreateService();

    service.ApplyConfiguration([Configured(DeviceId, "roof", threshold: 7, alarmThreshold: 30)]);

    var probe = await service.ProbeDevice(new ProbeDeviceRequest { Device = Device() }, null!);
    Assert.Equal("roof", probe.Device.Fields["label"].StringValue);
    Assert.Equal(7, probe.Device.Fields[ThresholdField].NumberValue);
    Assert.Equal(30, probe.Device.Fields[AlarmThresholdField].NumberValue);

    service.ApplyConfiguration([]);
    var health = await service.Health(new HealthRequest(), null!);
    Assert.Equal(0u, health.ActiveDevices);
  }

  private static ExecuteCommandRequest ValueCommand(string requestId, double value) => new()
  {
    Device = Device(),
    CommandId = "set_value",
    RequestId = requestId,
    Params = new Struct { Fields = { [ValueField] = Value.ForNumber(value) } },
  };

  private static IntegrationDevice Configured(
    string deviceId, string label, double threshold, double alarmThreshold) => new(
    new DeviceSummary
    {
      Id = deviceId,
      Kind = TestSensorHost.Kind,
      Integration = TestSensorHost.IntegrationId,
      Name = label,
      Enabled = true,
    },
    new Struct
    {
      Fields =
      {
        ["label"] = Value.ForString(label),
        [ThresholdField] = Value.ForNumber(threshold),
        [AlarmThresholdField] = Value.ForNumber(alarmThreshold),
      },
    });

  private static TestSensorService CreateService() => new(new VmsIntegrationOptions
  {
    IntegrationId = TestSensorHost.IntegrationId,
    AppId = "vmstestsensor",
    CfgAppId = "vmscfg",
    Version = TestSensorHost.Version,
    ManifestPath = "manifest.yml",
  });

  private static DeviceRef Device() => new()
  {
    DeviceId = DeviceId,
    Kind = "test_sensor",
    Integration = TestSensorHost.IntegrationId,
  };

  private static ExecuteCommandRequest Command(string commandId, string requestId) => new()
  {
    Device = Device(),
    CommandId = commandId,
    RequestId = requestId,
  };

  private static ExecuteCommandRequest ThresholdCommand(string requestId, double threshold) => new()
  {
    Device = Device(),
    CommandId = "set_threshold",
    RequestId = requestId,
    Params = new Struct
    {
      Fields = { ["threshold"] = Value.ForNumber(threshold) },
    },
  };
}
