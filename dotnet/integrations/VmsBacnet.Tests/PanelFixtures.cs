using Dapr.Client;
using Google.Protobuf.WellKnownTypes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Vms.Cfg;
using VmsBacnet.Bacnet;
using VmsIntegration.Contracts;

namespace VmsBacnet.Tests;

internal sealed class FakePanelClient : IBacnetPanelClient
{
  public Func<PanelConfig, Task<PanelReading?>> Read { get; set; } =
    _ => Task.FromResult<PanelReading?>(null);

  public Task<PanelReading?> ReadAsync(PanelConfig panel, CancellationToken ct) => Read(panel);
}

internal sealed class CapturingPublisher : IDeviceStatePublisher
{
  public List<DeviceSnapshotReport> Snapshots { get; } = [];
  public List<DeviceEventReport> Events { get; } = [];
  public List<string> Order { get; } = [];

  public Task PublishSnapshotAsync(DeviceSnapshotReport snapshot, CancellationToken ct)
  {
    Snapshots.Add(snapshot);
    Order.Add("snapshot");
    return Task.CompletedTask;
  }

  public Task PublishEventAsync(DeviceEventReport evt, CancellationToken ct)
  {
    Events.Add(evt);
    Order.Add("event");
    return Task.CompletedTask;
  }
}

internal static class PanelFixtures
{
  public const string DeviceId = "11111111-1111-1111-1111-111111111111";
  public const string SecondDeviceId = "33333333-3333-3333-3333-333333333333";
  public const string ThirdDeviceId = "44444444-4444-4444-4444-444444444444";
  public const string Generation = "22222222-2222-2222-2222-222222222222";
  public const string PanelName = "fire panel";
  public const string NetworkKey = "bench";
  public const uint DeviceInstance = 1002;
  public const ushort Network = 100;
  public const string Address = "01";
  public const string Host = "127.0.0.1";
  public const int Port = 47808;

  public static DeviceSummary Summary(
    string deviceId = DeviceId,
    string generation = Generation,
    ulong revision = 3,
    bool enabled = true) => new()
  {
    Id = deviceId,
    Kind = PanelProtocol.Kind,
    Integration = BacnetHost.IntegrationId,
    Name = PanelName,
    Enabled = enabled,
    Generation = generation,
    ConfigRevision = revision,
  };

  public static Struct Fields(string host = Host) => new()
  {
    Fields =
    {
      ["network_key"] = Value.ForString(NetworkKey),
      ["device_instance"] = Value.ForNumber(DeviceInstance),
      ["network"] = Value.ForNumber(Network),
      ["address"] = Value.ForString(Address),
      ["host"] = Value.ForString(host),
      ["port"] = Value.ForNumber(Port),
    },
  };

  public static IntegrationDevice Device(
    string deviceId = DeviceId,
    ulong revision = 3,
    bool enabled = true,
    string host = Host)
  {
    var summary = Summary(deviceId: deviceId, revision: revision, enabled: enabled);
    return new IntegrationDevice(summary, Fields(host));
  }

  public static PanelConfig Panel(IntegrationDevice device)
  {
    Assert.True(
      PanelConfig.TryFrom(device.Summary, device.Fields, out var panel, out var errors),
      string.Join("; ", errors.Select(error => $"{error.Field}: {error.Message}")));
    return panel;
  }

  // The registry client is never called here: these tests apply the catalog directly, and the
  // device source is not started. A dummy invoker keeps the object graph honest without a sidecar.
  public static PanelCatalog Catalog()
  {
    var source = new IntegrationDeviceSource(
      new ServiceCollection().BuildServiceProvider(),
      new CfgService.CfgServiceClient(DaprClient.CreateInvocationInvoker("vmscfg")),
      new VmsIntegrationOptions
      {
        IntegrationId = BacnetHost.IntegrationId,
        AppId = "vmsbacnet",
        CfgAppId = "vmscfg",
        Version = BacnetHost.Version,
        ManifestPath = "manifest.yml",
        DevicePollInterval = TimeSpan.FromSeconds(10),
      },
      NullLogger<IntegrationDeviceSource>.Instance);

    return new PanelCatalog(source, NullLogger<PanelCatalog>.Instance);
  }
}
