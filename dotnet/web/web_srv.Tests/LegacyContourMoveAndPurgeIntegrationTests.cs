extern alias singleton;

using System.Net;
using Grpc.Core;
using Grpc.Net.Client;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Vms.Cfg;
using VmsCfg;
using VmsDb;
using web_srv.Types.Dto;
using web_srv.Controllers;
using SingletonPurgeService = singleton::VmsSingleton.DeviceHistoryPurgeService;
using SingletonHistoryOwner = singleton::VmsSingleton.IDeviceHistoryOwner;
using SingletonCfgClient = singleton::Vms.Cfg.CfgService.CfgServiceClient;

namespace web_srv.Tests;

/// <summary>
/// End-to-end checks through the web controllers, VmsCfg's gRPC service and VmsSingleton's purge
/// service. The shared-configuration contours (dev without TAVMS_ROLE and legacy standalone)
/// keep working without an autonomous Node: a camera move completes and a purge finishes. A new
/// Site profile never bypasses the barrier, so an unreachable Node neither switches the camera
/// nor purges it.
/// </summary>
[Collection("VmsCfgPostgres")]
public class LegacyContourMoveAndPurgeIntegrationTests
{
  private const string NodeA = "node-a";
  private const string NodeB = "node-b";
  private const string OnvifSuffix = "-onvif";
  private const string FsSuffix = "-fs";
  private const string Kind = "camera";
  private const string Integration = "onvif";
  private const string CameraHall = "hall";
  private const string CameraYard = "yard";
  private const string StreamName = "main";
  private static readonly TimeSpan WaitTimeout = TimeSpan.FromSeconds(10);
  private static readonly string? Dsn = Environment.GetEnvironmentVariable("VMS_CFG_TEST_DSN");

  // null is the dev stack without TAVMS_ROLE; "standalone" is the legacy installer contour.
  [Theory]
  [InlineData(null)]
  [InlineData("standalone")]
  public async Task LegacyContourMovesACameraBetweenRegisteredServers(string? role)
  {
    if (Dsn is null) return;
    var profile = DeploymentProfile.FromRole(role, null);
    await using var fixture = await Fixture.CreateAsync(profile);
    var cameraId = Guid.NewGuid().ToString("D");
    await fixture.CreateCameraAsync(cameraId, NodeA, CameraHall);

    var response = await fixture.Live.ChangeCameraParent(
      cameraId,
      new CameraSetupDto
      {
        CameraId = cameraId,
        Name = CameraHall,
        ServerId = NodeB,
        Streams = [new CameraStreamDto { StreamName = StreamName, Recordable = true }],
      },
      CancellationToken.None);

    Assert.True(fixture.Created(response));
    Assert.Equal(NodeB, await fixture.CameraServerAsync(cameraId));
    Assert.Equal(0L, await fixture.CountAsync(
      "SELECT count(*) FROM camera_move_operation WHERE camera_id = $1::uuid;", cameraId));
    Assert.Contains(NodeA, fixture.MediaCalls);
  }

  [Theory]
  [InlineData(null)]
  [InlineData("standalone")]
  public async Task LegacyContourPurgeCompletesWithoutANodeConfirmation(string? role)
  {
    if (Dsn is null) return;
    var profile = DeploymentProfile.FromRole(role, null);
    await using var fixture = await Fixture.CreateAsync(profile);
    var cameraId = Guid.NewGuid().ToString("D");
    await fixture.CreateCameraAsync(cameraId, NodeA, CameraYard);

    await fixture.Devices.Trash(cameraId, CancellationToken.None);
    await fixture.Devices.Purge(cameraId, CancellationToken.None);

    await fixture.Purge.RunUntilAsync(async () =>
      await fixture.CountAsync("SELECT count(*) FROM device WHERE id = $1::uuid;", cameraId) == 0);

    Assert.True(fixture.Owner.Called);
    Assert.Equal(0L, await fixture.CountAsync(
      "SELECT count(*) FROM device WHERE id = $1::uuid;", cameraId));
  }

  [Fact]
  public async Task SiteProfileWithAnUnreachableNodeNeitherSwitchesNorPurgesTheCamera()
  {
    if (Dsn is null) return;
    await using var fixture = await Fixture.CreateAsync(
      DeploymentProfile.FromRole("site", null));

    // A move waits for the old Node's executors, which never report from the unreachable Node.
    var movingId = Guid.NewGuid().ToString("D");
    await fixture.CreateCameraAsync(movingId, NodeA, CameraHall);
    var moveResponse = await fixture.Live.ChangeCameraParent(
      movingId,
      new CameraSetupDto
      {
        CameraId = movingId,
        Name = CameraHall,
        ServerId = NodeB,
        Streams = [new CameraStreamDto { StreamName = StreamName, Recordable = true }],
      },
      CancellationToken.None);
    Assert.True(fixture.Created(moveResponse));
    Assert.Equal(NodeA, await fixture.CameraServerAsync(movingId));
    Assert.Equal(CameraMovePhases.StoppingOld, await fixture.ScalarAsync(
      "SELECT phase FROM camera_move_operation WHERE camera_id = $1::uuid;", movingId) as string);

    // A purge stays deleting until the Node's history owners confirm the stop.
    var purgingId = Guid.NewGuid().ToString("D");
    await fixture.CreateCameraAsync(purgingId, NodeA, CameraYard);
    await fixture.Devices.Trash(purgingId, CancellationToken.None);
    await fixture.Devices.Purge(purgingId, CancellationToken.None);

    await fixture.Purge.RunPassUntilSettledAsync();

    Assert.False(fixture.Owner.Called);
    Assert.Equal(DeviceStatuses.Deleting, await fixture.ScalarAsync(
      "SELECT status FROM device WHERE id = $1::uuid;", purgingId) as string);
    Assert.Equal(0L, await fixture.CountAsync(
      "SELECT count(*) FROM camera_move_operation WHERE camera_id = $1::uuid AND phase = 'completed';",
      movingId));
  }

  private sealed class RecordingHistoryOwner : SingletonHistoryOwner
  {
    private int _called;
    public string Name => "map";
    public bool Called => Volatile.Read(ref _called) > 0;
    public List<(string Kind, string Id)> Calls { get; } = [];

    public Task<bool> PurgeBatchAsync(
      string kind, string id, int batchSize, CancellationToken ct)
    {
      lock (Calls)
      {
        Calls.Add((kind, id));
        Interlocked.Increment(ref _called);
      }
      return Task.FromResult(false);
    }
  }

  private sealed class RecordingInvokerFactory : VmsLog.IServiceInvokerFactory
  {
    public List<string> Apps { get; } = [];
    public CallInvoker Get(string appId)
    {
      lock (Apps)
        Apps.Add(appId);
      return new SilentCallInvoker();
    }
  }

  private sealed class SilentCallInvoker : CallInvoker
  {
    public override AsyncUnaryCall<TResponse> AsyncUnaryCall<TRequest, TResponse>(
      Method<TRequest, TResponse> method, string? host, CallOptions options, TRequest request)
    {
      var response = Activator.CreateInstance<TResponse>()!;
      return new AsyncUnaryCall<TResponse>(
        Task.FromResult(response),
        Task.FromResult(new Metadata()),
        () => Status.DefaultSuccess,
        () => new Metadata(),
        () => { });
    }

    public override TResponse BlockingUnaryCall<TRequest, TResponse>(
      Method<TRequest, TResponse> method, string? host, CallOptions options, TRequest request) =>
      Activator.CreateInstance<TResponse>()!;

    public override AsyncClientStreamingCall<TRequest, TResponse> AsyncClientStreamingCall<TRequest, TResponse>(
      Method<TRequest, TResponse> method, string? host, CallOptions options) =>
      throw new NotSupportedException();

    public override AsyncServerStreamingCall<TResponse> AsyncServerStreamingCall<TRequest, TResponse>(
      Method<TRequest, TResponse> method, string? host, CallOptions options, TRequest request) =>
      throw new NotSupportedException();

    public override AsyncDuplexStreamingCall<TRequest, TResponse> AsyncDuplexStreamingCall<TRequest, TResponse>(
      Method<TRequest, TResponse> method, string? host, CallOptions options) =>
      throw new NotSupportedException();
  }

  private sealed class SignallingCfgClient(CallInvoker invoker) : SingletonCfgClient(invoker)
  {
    private int _pendingCalls;
    public int PendingCalls => Volatile.Read(ref _pendingCalls);

    public override AsyncUnaryCall<singleton::Vms.Cfg.ListDevicesPendingPurgeResponse> ListDevicesPendingPurgeAsync(
      singleton::Vms.Cfg.ListDevicesPendingPurgeRequest request, CallOptions options)
    {
      var inner = base.ListDevicesPendingPurgeAsync(request, options);
      var response = Respond(inner);
      return new AsyncUnaryCall<singleton::Vms.Cfg.ListDevicesPendingPurgeResponse>(
        response, inner.ResponseHeadersAsync, () => inner.GetStatus(), () => inner.GetTrailers(),
        inner.Dispose);
    }

    private async Task<singleton::Vms.Cfg.ListDevicesPendingPurgeResponse> Respond(
      AsyncUnaryCall<singleton::Vms.Cfg.ListDevicesPendingPurgeResponse> inner)
    {
      var result = await inner.ResponseAsync.ConfigureAwait(false);
      Interlocked.Increment(ref _pendingCalls);
      return result;
    }
  }

  private sealed class PurgeDriver(
    SignallingCfgClient cfgClient, SingletonHistoryOwner serviceOwner)
  {
    private readonly SingletonPurgeService _service = new(
      cfgClient, [serviceOwner], NullLogger<SingletonPurgeService>.Instance);

    public async Task RunUntilAsync(Func<Task<bool>> condition)
    {
      await _service.StartAsync(CancellationToken.None);
      try
      {
        var deadline = DateTime.UtcNow + WaitTimeout;
        while (!await condition() && DateTime.UtcNow < deadline)
          await Task.Delay(20);
      }
      finally
      {
        await _service.StopAsync(CancellationToken.None);
        _service.Dispose();
      }
    }

    public async Task RunPassUntilSettledAsync()
    {
      await _service.StartAsync(CancellationToken.None);
      try
      {
        var deadline = DateTime.UtcNow + WaitTimeout;
        while (cfgClient.PendingCalls < 2 && DateTime.UtcNow < deadline)
          await Task.Delay(20);
      }
      finally
      {
        await _service.StopAsync(CancellationToken.None);
        _service.Dispose();
      }
    }
  }

  private sealed class RecordingOwnerAdapter : SingletonHistoryOwner
  {
    public RecordingOwnerAdapter(RecordingHistoryOwner inner) => Inner = inner;
    public RecordingHistoryOwner Inner { get; }
    public string Name => Inner.Name;
    public Task<bool> PurgeBatchAsync(string kind, string id, int batchSize, CancellationToken ct) =>
      Inner.PurgeBatchAsync(kind, id, batchSize, ct);
  }

  private sealed class Fixture : IAsyncDisposable
  {
    private readonly string _databaseName;
    private readonly NpgsqlConnectionStringBuilder _adminBuilder;
    private readonly WebApplication _server;
    private readonly NpgsqlDataSource _source;
    private readonly GrpcChannel _channel;
    private readonly CfgService.CfgServiceClient _webCfg;

    private Fixture(
      string databaseName,
      NpgsqlConnectionStringBuilder adminBuilder,
      NpgsqlDataSource source,
      WebApplication server,
      GrpcChannel channel,
      CfgService.CfgServiceClient webCfg,
      LiveController live,
      DevicesController devices,
      RecordingInvokerFactory invokers,
      RecordingHistoryOwner owner,
      PurgeDriver purge)
    {
      _databaseName = databaseName;
      _adminBuilder = adminBuilder;
      _source = source;
      _server = server;
      _channel = channel;
      _webCfg = webCfg;
      Live = live;
      Devices = devices;
      Invokers = invokers;
      Owner = owner;
      Purge = purge;
    }

    public LiveController Live { get; }
    public DevicesController Devices { get; }
    public RecordingInvokerFactory Invokers { get; }
    public RecordingHistoryOwner Owner { get; }
    public PurgeDriver Purge { get; }
    public IReadOnlyList<string> MediaCalls => Invokers.Apps;

    public static async Task<Fixture> CreateAsync(DeploymentProfile profile)
    {
      EnsureCacheEnvironment();
      var baseBuilder = new NpgsqlConnectionStringBuilder(Dsn!);
      var databaseName = "ta_integration_test_" + Guid.NewGuid().ToString("N")[..12];
      var adminBuilder = new NpgsqlConnectionStringBuilder(baseBuilder.ConnectionString)
      {
        Database = "postgres",
        Pooling = false,
      };
      await using (var admin = new NpgsqlConnection(adminBuilder.ConnectionString))
      {
        await admin.OpenAsync();
        await using var create = new NpgsqlCommand($"CREATE DATABASE {databaseName};", admin);
        await create.ExecuteNonQueryAsync();
      }
      var connectionString = new NpgsqlConnectionStringBuilder(baseBuilder.ConnectionString)
      {
        Database = databaseName,
        Pooling = false,
      }.ConnectionString;
      await using (var migrationSource = new NpgsqlDataSourceBuilder(connectionString).Build())
      {
        await new VmsDbMigrator(
          migrationSource, "VmsCfgTest", AppContext.BaseDirectory,
          "hashtext('ta_vms_schema_migrations')").MigrateAsync();
      }

      var source = new NpgsqlDataSourceBuilder(connectionString).Build();
      var options = new DbContextOptionsBuilder<VmsCfgDbContext>().UseNpgsql(source).Options;
      var factory = new PooledDbContextFactory<VmsCfgDbContext>(options);

      var dapr = new Dapr.Client.DaprClientBuilder()
        .UseHttpEndpoint("http://127.0.0.1:1").Build();
      var settings = new VmsCfgBusSettings("orderpubsub", "statestore");
      var scheduleDb = new ScheduleDb(factory);
      var scheduleCache = new ScheduleCache(scheduleDb, dapr, NullLogger<ScheduleCache>.Instance);
      var streamStats = new StreamStatsCache(dapr, NullLogger<StreamStatsCache>.Instance);
      var storage = new CameraStorage(
        source, factory, scheduleCache, streamStats, NullLogger<CameraStorage>.Instance, profile);
      var nodes = new NodeRegistry(factory, storage, NullLogger<NodeRegistry>.Instance);
      var storageDb = new StorageDb(factory);
      var integrations = new IntegrationRegistry(
        source, factory, NullLogger<IntegrationRegistry>.Instance);
      await integrations.EnsureBuiltinAsync(CancellationToken.None);
      await SeedNodesAsync(source, factory);
      var deviceNotifier = new SilentDeviceNotifier();
      var runtimeNotifier = new SilentRuntimeNotifier();
      var cameraConfig = new CameraConfigService(
        storage, nodes, storageDb, factory, deviceNotifier,
        NullLogger<CameraConfigService>.Instance, profile);
      var registry = new DeviceRegistryStorage(source, factory);
      var devices = new DeviceLifecycleService(
        registry,
        factory,
        integrations,
        [
          new CameraLifecycleHandler(cameraConfig, storage),
          new ManifestDeviceLifecycleHandler(registry),
        ],
        deviceNotifier,
        new SilentPurgeNotifier(),
        NullLogger<DeviceLifecycleService>.Instance,
        profile);
      var moves = new CameraMoveService(
        factory, deviceNotifier, NullLogger<CameraMoveService>.Instance);
      var cfgService = new CfgServiceImpl(
        storage,
        nodes,
        new CameraDeviceSettingsStorage(factory),
        new AlarmDefinitionStorage(factory),
        new EventSubscriptionStorage(factory),
        scheduleDb,
        scheduleCache,
        dapr,
        settings,
        deviceNotifier,
        runtimeNotifier,
        cameraConfig,
        null!,
        null!,
        integrations,
        devices,
        NullLogger<CfgServiceImpl>.Instance,
        cameraMoves: moves,
        devicePurges: new DevicePurgeBarrierService(factory),
        profile: profile);

      var serverBuilder = WebApplication.CreateBuilder();
      serverBuilder.WebHost.ConfigureKestrel(o =>
        o.Listen(IPAddress.Loopback, 0, l => l.Protocols = HttpProtocols.Http2));
      serverBuilder.Services.AddGrpc();
      serverBuilder.Services.AddSingleton(cfgService);
      var app = serverBuilder.Build();
      app.MapGrpcService<CfgServiceImpl>();
      await app.StartAsync();
      var address = app.Services.GetRequiredService<IServer>()
        .Features.Get<IServerAddressesFeature>()!.Addresses.First();

      var channel = GrpcChannel.ForAddress(address);
      var webCfg = new CfgService.CfgServiceClient(channel);
      var singletonCfg = new SignallingCfgClient(channel.CreateCallInvoker());
      var invokers = new RecordingInvokerFactory();
      var registry_ = new ServerPairRegistry(
        webCfg, NullLogger<ServerPairRegistry>.Instance, invokers);
      var manager = new CameraManager(webCfg, NullLogger<CameraManager>.Instance);
      var live = new LiveController(manager, registry_, null!, null!, profile);
      var devicesController = new DevicesController(webCfg, null!);
      var owner = new RecordingHistoryOwner();
      var purge = new PurgeDriver(singletonCfg, new RecordingOwnerAdapter(owner));

      return new Fixture(
        databaseName, adminBuilder, source, app, channel, webCfg, live, devicesController,
        invokers, owner, purge);
    }

    private static void EnsureCacheEnvironment()
    {
      if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("PUBSUB_NAME")))
        Environment.SetEnvironmentVariable("PUBSUB_NAME", "orderpubsub");
      if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DAPR_STATE_STORE_NAME")))
        Environment.SetEnvironmentVariable("DAPR_STATE_STORE_NAME", "statestore");
    }

    private static async Task SeedNodesAsync(
      NpgsqlDataSource source, IDbContextFactory<VmsCfgDbContext> factory)
    {
      foreach (var server in new[] { NodeA, NodeB })
      {
        await using (var command = source.CreateCommand("""
          INSERT INTO media_server_node (server_id, fs_id, onvif_id, logger_id, name)
          VALUES ($1, $2, $3, $4, $1)
          ON CONFLICT (server_id) DO NOTHING;
          """))
        {
          command.Parameters.AddWithValue(server);
          command.Parameters.AddWithValue(server + FsSuffix);
          command.Parameters.AddWithValue(server + OnvifSuffix);
          command.Parameters.AddWithValue(server + "-logger");
          await command.ExecuteNonQueryAsync();
        }
        await using (var storage = source.CreateCommand("""
          INSERT INTO storage (storage_id, root_path, reserved_bytes, disabled, owner_server_id, local_storage_id)
          VALUES ($1::uuid, $2, 1000, false, $3, $4::uuid);
          """))
        {
          storage.Parameters.AddWithValue(Guid.NewGuid().ToString());
          storage.Parameters.AddWithValue("/data/" + server + "-" + Guid.NewGuid().ToString("N"));
          storage.Parameters.AddWithValue(server);
          storage.Parameters.AddWithValue(Guid.NewGuid().ToString());
          await storage.ExecuteNonQueryAsync();
        }
        var appId = server + OnvifSuffix;
        await using (var instance = source.CreateCommand("""
          INSERT INTO integration_instance (
            integration_id, app_id, display_name, desired_state, managed_by)
          VALUES ('onvif', $1, $2, 'running', 'builtin');
          """))
        {
          instance.Parameters.AddWithValue(appId);
          instance.Parameters.AddWithValue(server);
          await instance.ExecuteNonQueryAsync();
        }
        await using (var placement = source.CreateCommand("""
          INSERT INTO integration_instance_placement (app_id, deployment_node)
          VALUES ($1, $2);
          """))
        {
          placement.Parameters.AddWithValue(appId);
          placement.Parameters.AddWithValue(server);
          await placement.ExecuteNonQueryAsync();
        }
      }
    }

    public async Task CreateCameraAsync(string cameraId, string serverId, string name)
    {
      await _webCfg.CreateDeviceAsync(new CreateDeviceRequest
      {
        Id = cameraId,
        Kind = Kind,
        Integration = Integration,
        Name = name,
        Camera = new CameraSetup
        {
          CameraId = cameraId,
          Name = name,
          ServerId = serverId,
          Streams = { new CameraStream { StreamName = StreamName, Recordable = true } },
        },
      });
    }

    public bool Created(Microsoft.AspNetCore.Mvc.IActionResult response)
    {
      var ok = Assert.IsType<Microsoft.AspNetCore.Mvc.OkObjectResult>(response);
      var payload = Assert.IsType<ApiResponse>(ok.Value);
      return payload.Success;
    }

    public async Task<string?> CameraServerAsync(string cameraId) =>
      await ScalarAsync(
        "SELECT server_id FROM camera_setup WHERE camera_id = $1::uuid;", cameraId) as string;

    public async Task<object?> ScalarAsync(string sql, params object[] values)
    {
      await using var command = _source.CreateCommand(sql);
      foreach (var value in values)
        command.Parameters.AddWithValue(value);
      return await command.ExecuteScalarAsync();
    }

    public async Task<long> CountAsync(string sql, params object[] values) =>
      Convert.ToInt64(await ScalarAsync(sql, values) ?? 0L);

    public async ValueTask DisposeAsync()
    {
      await _server.StopAsync();
      await _server.DisposeAsync();
      _channel.Dispose();
      await _source.DisposeAsync();
      await using var admin = new NpgsqlConnection(_adminBuilder.ConnectionString);
      await admin.OpenAsync();
      await using var drop = new NpgsqlCommand(
        $"DROP DATABASE IF EXISTS {_databaseName} WITH (FORCE);", admin);
      await drop.ExecuteNonQueryAsync();
    }
  }

  private sealed class SilentDeviceNotifier : IDeviceConfigNotifier
  {
    public Task NotifyAsync(
      string kind, string integration, IReadOnlyList<string> deviceIds,
      IReadOnlyList<string> containerIds, CancellationToken ct) => Task.CompletedTask;

    public Task NotifyCameraConfigAsync(
      IReadOnlyList<string> cameraIds,
      IReadOnlyDictionary<string, string>? oldServerIdsByCamera,
      CancellationToken ct) => Task.CompletedTask;
  }

  private sealed class SilentRuntimeNotifier : IRuntimeConfigNotifier
  {
    public Task<bool> NotifyCamerasAsync(IReadOnlyList<string> cameraIds, CancellationToken ct) =>
      Task.FromResult(true);
  }

  private sealed class SilentPurgeNotifier : IDevicePurgeNotifier
  {
    public Task NotifyAsync(string kind, string id, CancellationToken ct) => Task.CompletedTask;
  }
}
