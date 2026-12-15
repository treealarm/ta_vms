using Google.Protobuf.WellKnownTypes;
using Microsoft.Extensions.Logging.Abstractions;
using Vms.Integration;
using VmsBacnet.Bacnet;
using VmsIntegration.Contracts;

namespace VmsBacnet.Tests;

// The adapter's contract surface: the configuration verdict is the poller's own parser, probing
// reads the panel it was asked about, there is no command, and Health separates a broken
// configuration from a lost connection.
public class PanelIntegrationServiceTests
{
  private const string UnknownDevice = "99999999-9999-9999-9999-999999999999";
  private const string ZoneToken = "1";
  private const string ZoneName = "zone 101";

  private sealed record Services(
    PanelIntegrationService Service,
    PanelCatalog Catalog,
    PanelPoller Poller,
    FakePanelClient Client);

  private static Services Create()
  {
    var catalog = PanelFixtures.Catalog();
    var client = new FakePanelClient();
    var publisher = new CapturingPublisher();
    var poller = new PanelPoller(
      catalog, client, publisher, TimeSpan.FromMilliseconds(10),
      NullLogger<PanelPoller>.Instance);
    var service = new PanelIntegrationService(
      catalog, poller, client,
      new VmsIntegrationOptions { Version = BacnetHost.Version },
      NullLogger<PanelIntegrationService>.Instance);
    return new Services(service, catalog, poller, client);
  }

  private static PanelReading Reading() => new(
    PanelFixtures.PanelName,
    [new ZoneReading(ZoneToken, ZoneName, FireStates.FireAlarm, Present: true)]);

  [Fact]
  public async Task ValidateConfigAcceptsTheDeclaredFields()
  {
    var s = Create();

    var response = await s.Service.ValidateConfig(new ValidateConfigRequest
    {
      Device = new DeviceRef { DeviceId = PanelFixtures.DeviceId },
      Config = PanelFixtures.Fields(),
    }, TestCallContext.Instance);

    Assert.True(response.Valid);
    Assert.Empty(response.Errors);
  }

  [Fact]
  public async Task ValidateConfigReportsAnUnpollableHost()
  {
    var s = Create();

    var response = await s.Service.ValidateConfig(new ValidateConfigRequest
    {
      Device = new DeviceRef { DeviceId = PanelFixtures.DeviceId },
      Config = PanelFixtures.Fields(host: "////"),
    }, TestCallContext.Instance);

    Assert.False(response.Valid);
    Assert.Contains(response.Errors, error =>
      error.Field == "host" && error.Code == "pattern");
  }

  [Fact]
  public async Task ProbingAnUnknownDeviceAnswersUnreachable()
  {
    var s = Create();

    var response = await s.Service.ProbeDevice(
      new ProbeDeviceRequest { Device = new DeviceRef { DeviceId = UnknownDevice } }, TestCallContext.Instance);

    Assert.False(response.Reachable);
  }

  [Fact]
  public async Task ProbingAKnownPanelReadsIt()
  {
    var s = Create();
    s.Catalog.Apply([PanelFixtures.Device()]);
    Assert.Single(s.Catalog.Current);
    s.Client.Read = _ => Task.FromResult<PanelReading?>(Reading());

    var response = await s.Service.ProbeDevice(
      new ProbeDeviceRequest { Device = new DeviceRef { DeviceId = PanelFixtures.DeviceId } },
      TestCallContext.Instance);

    Assert.True(response.Reachable);
    Assert.NotNull(response.ObservedAt);
    Assert.Contains(PanelProtocol.TelemetryFeature, response.Features);
    Assert.Equal(
      PanelFixtures.Host, response.Device.Fields["host"].StringValue);
  }

  [Fact]
  public async Task GetObjectsReturnsTheZones()
  {
    var s = Create();
    s.Catalog.Apply([PanelFixtures.Device()]);
    s.Client.Read = _ => Task.FromResult<PanelReading?>(Reading());

    var response = await s.Service.GetObjects(
      new GetObjectsRequest { Device = new DeviceRef { DeviceId = PanelFixtures.DeviceId } },
      TestCallContext.Instance);

    var part = Assert.Single(response.Parts);
    Assert.Equal(PanelProtocol.ZonePart, part.Kind);
    Assert.Equal(ZoneToken, part.Token);
    Assert.Equal(ZoneName, part.Name);
  }

  [Fact]
  public async Task GetObjectsForAnUnknownDeviceIsEmpty()
  {
    var s = Create();

    var response = await s.Service.GetObjects(
      new GetObjectsRequest { Device = new DeviceRef { DeviceId = UnknownDevice } }, TestCallContext.Instance);

    Assert.Empty(response.Parts);
  }

  [Fact]
  public async Task NoCommandIsAccepted()
  {
    var s = Create();

    var response = await s.Service.ExecuteCommand(new ExecuteCommandRequest
    {
      Device = new DeviceRef { DeviceId = PanelFixtures.DeviceId },
      CommandId = "reset",
    }, TestCallContext.Instance);

    Assert.False(response.Accepted);
    Assert.Contains("reset", response.Error);
  }

  [Fact]
  public async Task HealthCountsPanelsAndReportsInvalidConfigurations()
  {
    var s = Create();
    s.Catalog.Apply(
    [
      PanelFixtures.Device(),
      PanelFixtures.Device(deviceId: PanelFixtures.ThirdDeviceId, host: "////"),
    ]);

    var response = await s.Service.Health(new HealthRequest(), TestCallContext.Instance);

    Assert.True(response.Ok);
    Assert.Equal(BacnetHost.Version, response.Version);
    Assert.Equal(1u, response.ActiveDevices);
    var invalid = Assert.Single(response.InvalidConfigs);
    Assert.Equal(PanelFixtures.ThirdDeviceId, invalid.DeviceId);
    Assert.Contains(invalid.Errors, error => error.Field == "host");
  }

  [Fact]
  public async Task HealthReportsTheLastPollError()
  {
    var s = Create();
    var device = PanelFixtures.Device();
    s.Catalog.Apply([device]);
    s.Client.Read = _ => throw new IOException("no answer");

    await s.Poller.SweepAsync(PanelFixtures.Panel(device), default);
    var response = await s.Service.Health(new HealthRequest(), TestCallContext.Instance);

    Assert.Contains("no answer", response.LastError);
  }
}
