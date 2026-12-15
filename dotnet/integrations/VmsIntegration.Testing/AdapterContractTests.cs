using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using Vms.Cfg;
using Vms.Integration;
using VmsIntegration.Manifest;
using Xunit;

namespace VmsIntegration.Testing;

// The set every adapter inherits. It checks the shape of the contract, not an adapter's domain:
// that registration names the right instance, that the instance stays alive, and that each
// required method answers with internally consistent data rather than UNIMPLEMENTED.
//
// A concrete adapter subclasses this, builds its host against the fake CfgService and shortens
// the heartbeat interval.
public abstract class AdapterContractTests : IAsyncLifetime
{
  protected FakeCfgHost Cfg { get; private set; } = null!;
  protected AdapterUnderTest Adapter { get; private set; } = null!;

  protected abstract string IntegrationId { get; }
  protected abstract string AppId { get; }

  // The adapter's test supplies its own host, already wired to Cfg.Client.
  protected abstract Task<AdapterUnderTest> StartAdapterAsync(FakeCfgHost cfg);

  public async Task InitializeAsync()
  {
    Cfg = FakeCfgHost.Start();
    Adapter = await StartAdapterAsync(Cfg);
  }

  public async Task DisposeAsync()
  {
    await Adapter.DisposeAsync();
    Cfg.Dispose();
  }

  [Fact]
  public async Task RegistrationNamesTheIntegrationTheInstanceAndItsManifest()
  {
    var request = await FirstRegistrationAsync();

    Assert.Equal(IntegrationId, request.IntegrationId);
    Assert.Equal(AppId, request.AppId);
    Assert.False(string.IsNullOrEmpty(request.Version));
    Assert.True(ManifestParser.TryParse(request.ManifestJson, out var manifest, out var errors),
      string.Join("; ", errors.Select(e => $"{e.Path}: {e.Message}")));
    Assert.Equal(IntegrationId, manifest!.Integration.Id);
  }

  [Fact]
  public async Task HeartbeatsKeepTheInstanceAlive()
  {
    await Wait.UntilAsync(() => Cfg.Service.Heartbeats.Count >= 2);

    Assert.All(Cfg.Service.Heartbeats, heartbeat =>
    {
      Assert.Equal(IntegrationId, heartbeat.IntegrationId);
      Assert.Equal(AppId, heartbeat.AppId);
    });
  }

  [Fact]
  public async Task ALostRegistrationIsRepeated()
  {
    await FirstRegistrationAsync();
    var before = Cfg.Service.Registrations.Count;

    // The registry answers NotFound when it no longer knows the instance; the SDK must not just
    // keep heartbeating into the void.
    Cfg.Service.HeartbeatFailures.Enqueue(StatusCode.NotFound);

    await Wait.UntilAsync(() => Cfg.Service.Registrations.Count > before);
  }

  [Fact]
  public async Task EveryRequiredMethodAnswersWithACoherentStructure()
  {
    var manifest = await RegisteredManifestAsync();
    var kind = manifest.Kinds[0];
    var device = new DeviceRef
    {
      DeviceId = "contract-device",
      Kind = kind.Kind!,
      Integration = IntegrationId,
    };

    var validation = await Adapter.Client.ValidateConfigAsync(new ValidateConfigRequest
    {
      Device = device,
      Config = new Struct(),
    });
    if (!validation.Valid)
    {
      Assert.NotEmpty(validation.Errors);
      Assert.All(validation.Errors, error =>
      {
        Assert.False(string.IsNullOrEmpty(error.Field));
        Assert.False(string.IsNullOrEmpty(error.Code));
      });
    }

    var probe = await Adapter.Client.ProbeDeviceAsync(new ProbeDeviceRequest { Device = device });
    if (probe.Reachable)
    {
      Assert.NotNull(probe.ObservedAt);
    }

    var objects = await Adapter.Client.GetObjectsAsync(new GetObjectsRequest { Device = device });
    Assert.All(objects.Parts, part =>
    {
      Assert.False(string.IsNullOrEmpty(part.Kind));
      Assert.False(string.IsNullOrEmpty(part.Token));
    });

    var commandId = kind.Commands.FirstOrDefault()?.Id ?? "ping";
    var command = await Adapter.Client.ExecuteCommandAsync(new ExecuteCommandRequest
    {
      Device = device,
      CommandId = commandId,
      RequestId = Guid.NewGuid().ToString(),
    });
    if (!command.Accepted)
    {
      Assert.False(string.IsNullOrEmpty(command.Error));
    }

    var health = await Adapter.Client.HealthAsync(new HealthRequest());
    Assert.False(string.IsNullOrEmpty(health.Version));
  }

  [Fact]
  public async Task DiscoverAnswersWhenTheManifestDeclaresIt()
  {
    var manifest = await RegisteredManifestAsync();
    // The capability may be declared by any kind, not necessarily the first one.
    var kind = manifest.Kinds.FirstOrDefault(k =>
      k.Capabilities.Any(capability => capability.Id == "discovery"));

    if (kind is null)
    {
      return;
    }

    var discovered = await Adapter.Client.DiscoverAsync(new DiscoverRequest
    {
      Kind = kind.Kind,
      Integration = IntegrationId,
    });

    Assert.All(discovered.Devices, device => Assert.NotNull(device.Fields));
  }

  private async Task<RegisterIntegrationRequest> FirstRegistrationAsync()
  {
    await Wait.UntilAsync(() => !Cfg.Service.Registrations.IsEmpty);
    return Cfg.Service.Registrations.First();
  }

  private async Task<ManifestDocument> RegisteredManifestAsync()
  {
    var request = await FirstRegistrationAsync();
    Assert.True(ManifestParser.TryParse(request.ManifestJson, out var manifest, out var errors),
      string.Join("; ", errors.Select(e => $"{e.Path}: {e.Message}")));
    return manifest!;
  }
}
