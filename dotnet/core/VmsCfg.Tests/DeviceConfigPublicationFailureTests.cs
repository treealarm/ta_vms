using Google.Protobuf.WellKnownTypes;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Vms.Cfg;
using VmsDb;

namespace VmsCfg.Tests;

/// <summary>
/// PostgreSQL is the source of truth: a notification that fails after the commit must not undo the
/// configuration nor fail the call. The version key and the periodic resync recover a missed
/// signal, and repeating the same write is a no-op. Needs PostgreSQL.
/// </summary>
public class DeviceConfigPublicationFailureTests
{
  private const string IntegrationId = "d1pub";
  private const string Kind = "d1_pub_sensor";
  private const string LabelField = "label";

  private static readonly string? Dsn = Environment.GetEnvironmentVariable("VMS_CFG_TEST_DSN");

  private sealed class ThrowingNotifier : IDeviceConfigNotifier
  {
    public int Calls { get; private set; }

    public Task NotifyAsync(
      string kind, string integration,
      IReadOnlyList<string> deviceIds, IReadOnlyList<string> containerIds,
      CancellationToken ct)
    {
      Calls++;
      throw new InvalidOperationException("the bus is down");
    }

    public Task NotifyCameraConfigAsync(
      IReadOnlyList<string> cameraIds,
      IReadOnlyDictionary<string, string>? oldServerIdsByCamera,
      CancellationToken ct)
    {
      Calls++;
      throw new InvalidOperationException("the bus is down");
    }
  }

  private sealed class Fixture : IAsyncDisposable
  {
    public required NpgsqlDataSource Source { get; init; }
    public required DeviceLifecycleService Devices { get; init; }
    public required ThrowingNotifier Notifier { get; init; }

    public async ValueTask DisposeAsync() => await Source.DisposeAsync();
  }

  private const string Manifest = """
    {
      "integration": { "id": "d1pub", "api_version": 1 },
      "kinds": [{
        "kind": "d1_pub_sensor",
        "title_key": "deviceKind.d1PubSensor",
        "icon": "sensor",
        "container": "root",
        "config_storage": "generic",
        "config_schema_version": 1,
        "connection_loss_state": "OFFLINE",
        "identity": { "rule": "server" },
        "config": [{ "name": "label", "type": "string", "required": true }],
        "features": [],
        "capabilities": [],
        "extensions": [],
        "states": [],
        "object_types": [{ "kind": "probe", "title_key": "deviceObject.probe" }],
        "map": { "placeable": false, "children_placeable": false },
        "commands": []
      }]
    }
    """;

  private static async Task<Fixture?> OpenAsync()
  {
    if (string.IsNullOrWhiteSpace(Dsn))
      return null;

    await using (var migrationSource = new NpgsqlDataSourceBuilder(Dsn).Build())
    {
      await new VmsDbMigrator(
        migrationSource, "VmsCfgTest", AppContext.BaseDirectory,
        "hashtext('ta_vms_schema_migrations')").MigrateAsync();
    }

    var source = new NpgsqlDataSourceBuilder(Dsn).Build();
    var options = new DbContextOptionsBuilder<VmsCfgDbContext>().UseNpgsql(source).Options;
    var factory = new PooledDbContextFactory<VmsCfgDbContext>(options);
    var storage = new DeviceRegistryStorage(source, factory);
    var integrations = new IntegrationRegistry(source, factory, NullLogger<IntegrationRegistry>.Instance);
    await integrations.EnsureBuiltinAsync(default);
    await integrations.RegisterAsync(new RegisterIntegrationRequest
    {
      IntegrationId = IntegrationId,
      AppId = "d1pub-adapter",
      ApiVersion = 1,
      Version = "0.1.0",
      ManifestJson = Manifest,
    }, "d1pub-adapter", default);

    var notifier = new ThrowingNotifier();
    var devices = new DeviceLifecycleService(
      storage,
      factory,
      integrations,
      [new ManifestDeviceLifecycleHandler(storage)],
      notifier,
      new NoPurgeNotifier(),
      NullLogger<DeviceLifecycleService>.Instance,
      DeploymentProfile.FromRole("site", null));

    return new Fixture { Source = source, Devices = devices, Notifier = notifier };
  }

  private static CreateDeviceRequest Create(string label) => new()
  {
    Kind = Kind,
    Integration = IntegrationId,
    Name = "sensor",
    Generic = new GenericConfig
    {
      Fields = new Struct { Fields = { [LabelField] = Value.ForString(label) } },
    },
  };

  private static UpdateDeviceRequest Update(string id, string label) => new()
  {
    Id = id,
    Generic = new GenericConfig
    {
      Fields = new Struct { Fields = { [LabelField] = Value.ForString(label) } },
    },
  };

  [Fact]
  public async Task AFailedAnnouncementLeavesTheCommittedConfigurationReadable()
  {
    var f = await OpenAsync();
    if (f is null)
      return;
    await using var fixture = f;

    var created = await fixture.Devices.CreateAsync(Create("sensor-a"), default);
    var id = created.Device.Summary.Id;
    Assert.Equal(1u, created.Device.Summary.ConfigRevision);

    var updated = await fixture.Devices.UpdateAsync(Update(id, "sensor-b"), default);
    Assert.Equal(2u, updated.Device.Summary.ConfigRevision);
    Assert.True(fixture.Notifier.Calls >= 2);

    var fetched = await fixture.Devices.GetAsync(id, default);
    Assert.True(fetched.Found);
    Assert.Equal("sensor-b", fetched.Device.Generic.Fields.Fields[LabelField].StringValue);
  }

  [Fact]
  public async Task RepeatingTheSameWriteDoesNotMoveTheRevisionAgain()
  {
    var f = await OpenAsync();
    if (f is null)
      return;
    await using var fixture = f;

    var created = await fixture.Devices.CreateAsync(Create("sensor-a"), default);
    var id = created.Device.Summary.Id;

    var repeated = await fixture.Devices.UpdateAsync(Update(id, "sensor-a"), default);
    Assert.Equal(created.Device.Summary.ConfigRevision, repeated.Device.Summary.ConfigRevision);
  }
}
