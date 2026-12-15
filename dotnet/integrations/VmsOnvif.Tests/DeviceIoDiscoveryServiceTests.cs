using System.Collections.Concurrent;
using Microsoft.Extensions.Logging.Abstractions;
using OnvifLib;
using VmsOnvif;

namespace VmsOnvif.Tests;

// Discovery is the manifest and the reconciliation: one snapshot per camera, and nothing at all
// from an answer that was not a list. The gRPC camera listing is not involved — the sweep of one
// camera is driven directly, which is the part with the decisions in it.
public class DeviceIoDiscoveryServiceTests
{
  private const string CameraId = "cam1";

  private static DeviceIoDiscoveryService Service(
    FakeReader reader, FakeSink sink, FakePublisher publisher) =>
    new(cfg: null!, reader, sink, publisher, "srv1", TimeSpan.FromMinutes(5),
        NullLogger<DeviceIoDiscoveryService>.Instance);

  [Fact]
  public async Task ADiscoveredCameraIsOneSnapshotWithEveryPart()
  {
    var reader = new FakeReader
    {
      Relays = [new OnvifRelayOutput("relay1", "bistable", "closed", 0)],
      Inputs = [new OnvifDigitalInput("input1", "open"), new OnvifDigitalInput("input2", "closed")],
      Device = new OnvifDeviceInfo("OnvifSim", "Simulated fixed camera", "0.1.0", "sn", "hw"),
    };
    var sink = new FakeSink();
    sink.Snapshots[("cam1", DeviceIoKind.Relay, "relay1")] =
      new DeviceIoSnapshot(DeviceIoKind.Relay, "relay1", true, "closed", null, Pending: false);
    sink.Snapshots[("cam1", DeviceIoKind.DigitalInput, "input1")] =
      new DeviceIoSnapshot(DeviceIoKind.DigitalInput, "input1", true, "open", "closed", Pending: false);
    var publisher = new FakePublisher();

    await Service(reader, sink, publisher).SweepCameraAsync(CameraId, default);

    var snapshot = Assert.Single(publisher.Snapshots);
    Assert.Equal(CameraId, snapshot.SourceId);
    Assert.True(snapshot.Reachable);
    Assert.Equal(3, snapshot.Parts.Count);

    var relay = Assert.Single(snapshot.Parts, p => p.Kind == "relay");
    Assert.Equal(true, relay.Active);

    var input = Assert.Single(snapshot.Parts, p => p.Token == "input1");
    Assert.Equal("closed", input.Contact);

    // Both lists were reported, which is what opens the watcher without an operator.
    Assert.Equal(2, sink.Reports.Count);

    // The model travels with the manifest: a diagram template is matched by it.
    Assert.Equal(
      new DeviceInfoPayload("OnvifSim", "Simulated fixed camera", "0.1.0"), snapshot.Device);
  }

  // The sweep is the only place a relay's mode and delay enter the presence, and the list
  // endpoint serves them from there: losing them would show every relay as monostable with no
  // delay, on a screen that looks perfectly healthy.
  [Fact]
  public async Task ADiscoveredRelayKeepsItsModeAndDelay()
  {
    var reader = new FakeReader
    {
      Relays = [new OnvifRelayOutput("relay1", "monostable", "open", 1500)],
    };
    var sink = new FakeSink();

    await Service(reader, sink, new FakePublisher()).SweepCameraAsync(CameraId, default);

    var report = Assert.Single(sink.Reports, r => r.Kind == DeviceIoKind.Relay);
    Assert.Equal(
      new DeviceDescriptor("relay1", "open", "monostable", 1500),
      Assert.Single(report.Devices));
  }

  [Fact]
  public async Task AnUnansweredDeviceInformationStillPublishesTheParts()
  {
    var reader = new FakeReader
    {
      Relays = [new OnvifRelayOutput("relay1", "bistable", "closed", 0)],
      Inputs = [new OnvifDigitalInput("input1", "open")],
      DeviceThrow = true,
    };
    var publisher = new FakePublisher();

    await Service(reader, new FakeSink(), publisher).SweepCameraAsync(CameraId, default);

    // The model is not part of the manifest: losing it must not take the parts away with it — and
    // null is "not asked", so the map keeps the model it already knows.
    var snapshot = Assert.Single(publisher.Snapshots);
    Assert.Equal(2, snapshot.Parts.Count);
    Assert.Null(snapshot.Device);
  }

  [Fact]
  public async Task AFailedInputReadPublishesNoSnapshotAndLeavesTheInputsAlone()
  {
    var reader = new FakeReader
    {
      Relays = [new OnvifRelayOutput("relay1", "bistable", "closed", 0)],
      InputsThrow = true,
    };
    var sink = new FakeSink();
    var publisher = new FakePublisher();

    await Service(reader, sink, publisher).SweepCameraAsync(CameraId, default);

    // A snapshot from a partial read would say the inputs are gone; they are not, the camera just
    // did not answer.
    Assert.Empty(publisher.Snapshots);
    var report = Assert.Single(sink.Reports);
    Assert.Equal(DeviceIoKind.Relay, report.Kind);
  }

  [Fact]
  public async Task ARecoveredCameraIsReachableAgain()
  {
    var reader = new FakeReader { InputsThrow = true };
    var sink = new FakeSink();
    var publisher = new FakePublisher();
    var service = Service(reader, sink, publisher);

    await service.SweepCameraAsync(CameraId, default);
    await service.SweepCameraAsync(CameraId, default);
    await service.SweepCameraAsync(CameraId, default);
    Assert.False(publisher.Snapshots.Single().Reachable);

    reader.InputsThrow = false;
    await service.SweepCameraAsync(CameraId, default);

    Assert.True(publisher.Snapshots.Last().Reachable);
  }

  [Fact]
  public async Task ThreeFailedSweepsReportTheCameraUnreachableWithoutParts()
  {
    var reader = new FakeReader { RelaysThrow = true, InputsThrow = true };
    var sink = new FakeSink();
    var publisher = new FakePublisher();
    var service = Service(reader, sink, publisher);

    await service.SweepCameraAsync(CameraId, default);
    await service.SweepCameraAsync(CameraId, default);
    Assert.Empty(publisher.Snapshots);

    await service.SweepCameraAsync(CameraId, default);

    var snapshot = Assert.Single(publisher.Snapshots);
    Assert.False(snapshot.Reachable);
    // Empty on purpose: only a successful answer may say a part is absent.
    Assert.Empty(snapshot.Parts);
    Assert.Empty(sink.Reports);
  }

  [Fact]
  public async Task TheSnapshotCarriesTheCatalogIdentityTheMapGateChecks()
  {
    const string Generation = "33333333-3333-3333-3333-333333333333";
    const ulong Revision = 7;
    const string TelemetryFeature = "telemetry";

    var identities = new DeviceIdentityCache();
    identities.Set(CameraId, new DeviceIdentity(Generation, Revision, [TelemetryFeature]));
    var publisher = new FakePublisher();
    var service = new DeviceIoDiscoveryService(
      cfg: null!, new FakeReader(), new FakeSink(), publisher, "srv1", TimeSpan.FromMinutes(5),
      NullLogger<DeviceIoDiscoveryService>.Instance, identities);

    await service.SweepCameraAsync(CameraId, default);

    var snapshot = Assert.Single(publisher.Snapshots);
    Assert.Equal(Generation, snapshot.Generation);
    Assert.Equal(Revision, snapshot.ConfigRevision);
    Assert.Equal([TelemetryFeature], snapshot.Features);
  }

  private sealed class FakeReader : IDeviceIoReader
  {
    public List<OnvifRelayOutput> Relays { get; init; } = [];
    public List<OnvifDigitalInput> Inputs { get; init; } = [];
    public OnvifDeviceInfo Device { get; init; } =
      new("OnvifSim", "Simulated fixed camera", "0.1.0", "sn", "hw");
    public bool RelaysThrow { get; set; }
    public bool InputsThrow { get; set; }
    public bool DeviceThrow { get; set; }

    public Task<List<OnvifRelayOutput>> GetRelayOutputsAsync(string cameraId, CancellationToken ct) =>
      RelaysThrow ? throw new TimeoutException("no answer") : Task.FromResult(Relays);

    public Task<List<OnvifDigitalInput>> GetDigitalInputsAsync(string cameraId, CancellationToken ct) =>
      InputsThrow ? throw new TimeoutException("no answer") : Task.FromResult(Inputs);

    public Task<OnvifDeviceInfo?> GetDeviceInfoAsync(string cameraId, CancellationToken ct) =>
      DeviceThrow ? throw new TimeoutException("no answer") : Task.FromResult<OnvifDeviceInfo?>(Device);
  }

  private sealed class FakeSink : IDeviceIoPresence
  {
    public List<(DeviceIoKind Kind, IReadOnlyList<DeviceDescriptor> Devices)> Reports { get; } = [];
    public Dictionary<(string, DeviceIoKind, string), DeviceIoSnapshot> Snapshots { get; } = [];

    public long ListVersion(string cameraId, DeviceIoKind kind) => 0;

    public Task ReportDevicesAsync(
      string cameraId, DeviceIoKind kind, IReadOnlyList<DeviceDescriptor> devices, long readVersion)
    {
      Reports.Add((kind, devices));
      return Task.CompletedTask;
    }

    public DeviceIoSnapshot? TryGetSnapshot(string cameraId, DeviceIoKind kind, string token) =>
      Snapshots.GetValueOrDefault((cameraId, kind, token));

    public IReadOnlyList<DeviceDescriptor>? TryGetDevices(string cameraId, DeviceIoKind kind) => null;

    public Task EnsureWatchingAsync(string cameraId) => Task.CompletedTask;

    public Task RecordSettingsAsync(string cameraId, DeviceIoKind kind, DeviceDescriptor device) =>
      Task.CompletedTask;

    public Task ForgetCamerasNotIn(IReadOnlySet<string> cameras) => Task.CompletedTask;
  }

  private sealed class FakePublisher : IDeviceSnapshotPublisher
  {
    public ConcurrentQueue<DeviceSnapshotPayload> Snapshots { get; } = new();

    public Task PublishAsync(DeviceSnapshotPayload snapshot)
    {
      Snapshots.Enqueue(snapshot);
      return Task.CompletedTask;
    }
  }
}
