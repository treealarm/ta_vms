using Google.Protobuf.WellKnownTypes;
using Microsoft.Extensions.Logging.Abstractions;
using OnvifLib;
using Vms.Integration;
using VmsIntegration.Contracts;
using web_srv.Types.Actors;

namespace VmsOnvif.Tests;

// The camera adapter's contract surface: typed config is VmsCfg's, probing reports reachability
// without inventing capabilities or device facts, objects come passively from the I/O presence
// cache, and health does not turn red because one camera is offline.
public sealed class CameraIntegrationServiceTests
{
  private const string CameraId = "camera-1";
  private const string OtherCameraId = "camera-2";
  private const string RelayToken = "relay-1";
  private const string InputToken = "input-1";

  private sealed class FakeConnections : ICameraConnectionSource
  {
    public CameraConnData? Data { get; set; } = Connected();

    public int Calls;

    public Task<CameraConnData?> GetAsync(string cameraId, CancellationToken ct)
    {
      Interlocked.Increment(ref Calls);
      return Task.FromResult(Data);
    }
  }

  private sealed class FakeReachabilityReader : IReachabilityReader
  {
    public bool Answers { get; set; } = true;

    public Task<bool> AnswersAsync(CameraConnInfo conn, CancellationToken ct) =>
      Task.FromResult(Answers);
  }

  private sealed class FakeNetworkProbe : INetworkProbe
  {
    public bool Accepts { get; set; }

    public Task<bool> AcceptsConnectionAsync(CameraConnInfo conn, CancellationToken ct) =>
      Task.FromResult(Accepts);
  }

  private sealed class ManualTime : TimeProvider
  {
    public DateTimeOffset Now { get; set; } = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    public override DateTimeOffset GetUtcNow() => Now;
  }

  private sealed class FakeWatcher : IDeviceIoWatcher
  {
    public event Action<DeviceIoState>? StateChanged
    {
      add { }
      remove { }
    }

    public IReadOnlyCollection<DeviceIoState> States => [];

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
  }

  private sealed class FakeWatcherFactory : IDeviceIoWatcherFactory
  {
    public Task<IDeviceIoWatcher?> CreateAsync(CameraConnInfo conn) =>
      Task.FromResult<IDeviceIoWatcher?>(new FakeWatcher());
  }

  private sealed class FakeCommander : IRelayCommander
  {
    public Task SetRelayOutputStateAsync(
      string cameraId, string token, bool active, CancellationToken ct) => Task.CompletedTask;
  }

  private sealed class Fixture : IAsyncDisposable
  {
    public FakeConnections Connections { get; } = new();
    public FakeReachabilityReader Reader { get; } = new();
    public FakeNetworkProbe Network { get; } = new();
    public ManualTime Clock { get; } = new();
    public DeviceIdentityCache Identities { get; } = new();
    public DeviceIoStateService Presence { get; }
    public CameraIntegrationService Service { get; }

    public Fixture()
    {
      var probe = new CameraReachabilityProbe(
        Connections, Reader, Network, Clock, NullLogger<CameraReachabilityProbe>.Instance);
      Presence = new DeviceIoStateService(
        Connections, new FakeWatcherFactory(), new FakeCommander(), Clock,
        NullLogger<DeviceIoStateService>.Instance);
      var options = new VmsIntegrationOptions
      {
        IntegrationId = VmsOnvifHost.IntegrationId,
        AppId = "vmsonvif",
        CfgAppId = "vmscfg",
        Version = VmsOnvifHost.Version,
        ManifestPath = "manifest.yml",
      };
      Service = new CameraIntegrationService(
        probe, Presence, Identities, options, Clock, NullLogger<CameraIntegrationService>.Instance);
    }

    public DeviceRef CameraRef(string deviceId = CameraId) => new()
    {
      DeviceId = deviceId,
      Kind = "camera",
      Integration = VmsOnvifHost.IntegrationId,
    };

    public Task Report(DeviceIoKind kind, params DeviceDescriptor[] devices) =>
      Presence.ReportDevicesAsync(CameraId, kind, devices, Presence.ListVersion(CameraId, kind));

    public ValueTask DisposeAsync() => Presence.DisposeAsync();
  }

  private static CameraConnData Connected() =>
    new(new CameraConnInfo("10.0.0.1", 80, "user", "pass", "", "srv"), []);

  [Fact]
  public async Task AnAnsweringCameraIsReachableWithOnlyConfirmedFeatures()
  {
    await using var f = new Fixture();
    // The cache holds the kind's declared feature set, which is not a fact about this camera.
    f.Identities.Set(CameraId, new DeviceIdentity("gen-1", 1, ["video_stream", "ptz", "telemetry"]));

    var response = await f.Service.ProbeDevice(
      new ProbeDeviceRequest { Device = f.CameraRef() }, TestCallContext.Instance);

    Assert.True(response.Reachable);
    Assert.Equal(f.Clock.Now.UtcDateTime, response.ObservedAt.ToDateTime());
    Assert.Empty(response.Features);
    Assert.Null(response.Device);
  }

  [Fact]
  public async Task ACameraNotYetDiscoveredIsStillProbedFromConfiguration()
  {
    await using var f = new Fixture();
    Assert.Equal(0, f.Identities.Count);

    var response = await f.Service.ProbeDevice(
      new ProbeDeviceRequest { Device = f.CameraRef() }, TestCallContext.Instance);

    Assert.True(response.Reachable);
  }

  [Fact]
  public async Task AnUnresponsiveCameraIsUnreachable()
  {
    await using var f = new Fixture();
    f.Reader.Answers = false;
    f.Network.Accepts = false;

    var response = await f.Service.ProbeDevice(
      new ProbeDeviceRequest { Device = f.CameraRef() }, TestCallContext.Instance);

    Assert.False(response.Reachable);
    Assert.Null(response.ObservedAt);
    Assert.Empty(response.Features);
  }

  [Fact]
  public async Task ACameraWithoutOnvifIsUnreachable()
  {
    await using var f = new Fixture();
    f.Connections.Data = new CameraConnData(null, []);

    var response = await f.Service.ProbeDevice(
      new ProbeDeviceRequest { Device = f.CameraRef() }, TestCallContext.Instance);

    Assert.False(response.Reachable);
    Assert.Null(response.ObservedAt);
  }

  [Fact]
  public async Task AnUnresolvedCameraConfigurationIsUnreachable()
  {
    await using var f = new Fixture();
    f.Connections.Data = null;

    var response = await f.Service.ProbeDevice(
      new ProbeDeviceRequest { Device = f.CameraRef() }, TestCallContext.Instance);

    Assert.False(response.Reachable);
  }

  [Fact]
  public async Task AMissingDeviceIdIsUnreachable()
  {
    await using var f = new Fixture();

    var response = await f.Service.ProbeDevice(
      new ProbeDeviceRequest { Device = new DeviceRef() }, TestCallContext.Instance);

    Assert.False(response.Reachable);
    Assert.Equal(0, f.Connections.Calls);
  }

  [Fact]
  public async Task ValidateConfigAcceptsAnEmptyConfig()
  {
    await using var f = new Fixture();

    var response = await f.Service.ValidateConfig(
      new ValidateConfigRequest { Device = f.CameraRef(), Config = new Struct() },
      TestCallContext.Instance);

    Assert.True(response.Valid);
    Assert.Empty(response.Errors);
  }

  [Fact]
  public async Task ValidateConfigRejectsAnyGenericField()
  {
    await using var f = new Fixture();
    var config = new Struct();
    config.Fields["address"] = Value.ForString("10.0.0.1");

    var response = await f.Service.ValidateConfig(
      new ValidateConfigRequest { Device = f.CameraRef(), Config = config },
      TestCallContext.Instance);

    Assert.False(response.Valid);
    var error = Assert.Single(response.Errors);
    Assert.Equal("address", error.Field);
    Assert.Equal("unknown_field", error.Code);
  }

  [Fact]
  public async Task GetObjectsReturnsTheCachedRelaysAndInputs()
  {
    await using var f = new Fixture();
    await f.Report(DeviceIoKind.Relay, new DeviceDescriptor(RelayToken, "closed"));
    await f.Report(DeviceIoKind.DigitalInput, new DeviceDescriptor(InputToken, "open"));
    f.Identities.Set(CameraId, new DeviceIdentity("gen-1", 1, ["video_stream", "ptz"]));

    var callsBefore = f.Connections.Calls;
    var response = await f.Service.GetObjects(
      new GetObjectsRequest { Device = f.CameraRef() }, TestCallContext.Instance);

    Assert.Equal(callsBefore, f.Connections.Calls);
    Assert.Empty(response.Features);
    Assert.Equal(2, response.Parts.Count);

    var relay = Assert.Single(response.Parts, part => part.Kind == "relay");
    Assert.Equal(RelayToken, relay.Token);
    Assert.Equal(RelayToken, relay.Name);
    Assert.True(relay.Present);

    var input = Assert.Single(response.Parts, part => part.Kind == "digital_input");
    Assert.Equal(InputToken, input.Token);
    Assert.Equal(InputToken, input.Name);
    Assert.True(input.Present);
  }

  [Fact]
  public async Task GetObjectsForACameraWithoutIoIsEmpty()
  {
    await using var f = new Fixture();
    await f.Report(DeviceIoKind.Relay);
    await f.Report(DeviceIoKind.DigitalInput);

    var response = await f.Service.GetObjects(
      new GetObjectsRequest { Device = f.CameraRef() }, TestCallContext.Instance);

    Assert.Empty(response.Parts);
  }

  [Fact]
  public async Task GetObjectsForAnUnknownCameraIsEmpty()
  {
    await using var f = new Fixture();

    var response = await f.Service.GetObjects(
      new GetObjectsRequest { Device = f.CameraRef(OtherCameraId) }, TestCallContext.Instance);

    Assert.Empty(response.Parts);
    Assert.Empty(response.Features);
  }

  [Fact]
  public async Task GetObjectsDropsAPartAfterTheCameraNoLongerReportsIt()
  {
    await using var f = new Fixture();
    await f.Report(DeviceIoKind.Relay, new DeviceDescriptor(RelayToken, "closed"));
    var before = await f.Service.GetObjects(
      new GetObjectsRequest { Device = f.CameraRef() }, TestCallContext.Instance);
    Assert.Single(before.Parts);

    await f.Report(DeviceIoKind.Relay);
    var after = await f.Service.GetObjects(
      new GetObjectsRequest { Device = f.CameraRef() }, TestCallContext.Instance);

    Assert.Empty(after.Parts);
  }

  [Fact]
  public async Task NoCommandIsAccepted()
  {
    await using var f = new Fixture();

    var response = await f.Service.ExecuteCommand(new ExecuteCommandRequest
    {
      Device = f.CameraRef(),
      CommandId = "reboot",
    }, TestCallContext.Instance);

    Assert.False(response.Accepted);
    Assert.Contains("reboot", response.Error);
  }

  [Fact]
  public async Task HealthCountsKnownCamerasAndStaysOkWhenOneIsOffline()
  {
    await using var f = new Fixture();
    f.Identities.Set(CameraId, new DeviceIdentity("gen-1", 1, ["video_stream"]));
    f.Identities.Set(OtherCameraId, new DeviceIdentity("gen-2", 1, ["video_stream"]));
    f.Reader.Answers = false;
    f.Network.Accepts = false;

    var probe = await f.Service.ProbeDevice(
      new ProbeDeviceRequest { Device = f.CameraRef() }, TestCallContext.Instance);
    Assert.False(probe.Reachable);

    var health = await f.Service.Health(new HealthRequest(), TestCallContext.Instance);
    Assert.True(health.Ok);
    Assert.Equal(VmsOnvifHost.Version, health.Version);
    Assert.Equal(2u, health.ActiveDevices);
    Assert.Empty(health.LastError);
    Assert.Empty(health.InvalidConfigs);

    f.Identities.ForgetNotIn(new HashSet<string> { CameraId });
    health = await f.Service.Health(new HealthRequest(), TestCallContext.Instance);
    Assert.Equal(1u, health.ActiveDevices);
    Assert.True(health.Ok);
  }
}
