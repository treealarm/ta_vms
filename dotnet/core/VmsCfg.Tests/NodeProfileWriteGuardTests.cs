using Grpc.Core;
using Grpc.Core.Interceptors;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Vms.Cfg;
using VmsDb;

namespace VmsCfg.Tests;

/// <summary>
/// On a Node the local VmsCfg serves reads and the narrow runtime API; administrative writes and
/// Site-only operations are refused before reaching the service.
/// </summary>
[Collection("VmsCfgPostgres")]
public sealed class NodeProfileWriteGuardTests
{
  private const string ListDevices = "/vms.cfg.CfgService/ListDevices";
  private const string GetDevice = "/vms.cfg.CfgService/GetDevice";
  private const string GetCamState = "/vms.cfg.CfgService/GetCamState";
  private const string ListStorages = "/vms.cfg.StorageService/ListStorages";
  private const string GetCameraStorages = "/vms.cfg.StorageService/GetCameraStorages";
  private const string ResolveIntegrationRoute = "/vms.cfg.CfgService/ResolveIntegrationRoute";
  private const string ActivateAlarmOverride = "/vms.cfg.CfgService/ActivateAlarmOverride";
  private const string ExpireAlarmOverrides = "/vms.cfg.CfgService/ExpireAlarmOverrides";
  private const string AcknowledgeAlarmOverrideExpiry =
    "/vms.cfg.CfgService/AcknowledgeAlarmOverrideExpiry";
  private const string NotifyCameraRuntimeChanged = "/vms.cfg.CfgService/NotifyCameraRuntimeChanged";
  private const string RecordLinkSession = "/vms.cfg.CfgService/RecordLinkSession";
  private const string RegisterIntegration = "/vms.cfg.CfgService/RegisterIntegration";
  private const string Heartbeat = "/vms.cfg.CfgService/Heartbeat";
  private const string ReportNodeConfigConsumer = "/vms.cfg.CfgService/ReportNodeConfigConsumer";
  private const string ReportCameraAssignmentStop = "/vms.cfg.CfgService/ReportCameraAssignmentStop";
  private const string ReportDevicePurgeStop = "/vms.cfg.CfgService/ReportDevicePurgeStop";
  private const string ListCameraAssignmentStops = "/vms.cfg.CfgService/ListCameraAssignmentStops";
  private const string ReportCameraAssignmentTailDrained =
    "/vms.cfg.CfgService/ReportCameraAssignmentTailDrained";
  private const string ListCameraAssignmentTails = "/vms.cfg.CfgService/ListCameraAssignmentTails";
  private const string GetNodeConfigApplyState = "/vms.cfg.CfgService/GetNodeConfigApplyState";
  private const string GetNodeConfigCommandAdmission = "/vms.cfg.CfgService/GetNodeConfigCommandAdmission";
  private const string ApplyNodeConfigArtifact = "/vms.cfg.CfgService/ApplyNodeConfigArtifact";
  private const string PublishState = "/vms.state.OutboundStateSource/PublishState";
  private const string PullStateChanges = "/vms.state.OutboundStateSource/PullStateChanges";
  private const string BeginStateSnapshot = "/vms.state.OutboundStateSource/BeginStateSnapshot";
  private const string PullStateSnapshotPage =
    "/vms.state.OutboundStateSource/PullStateSnapshotPage";

  private static readonly DeploymentProfile NodeProfile = DeploymentProfile.FromRole("node", null);
  private static readonly DeploymentProfile SiteProfile = DeploymentProfile.FromRole("site", "standalone");

  [Fact]
  public async Task Node_profile_allows_reads_and_the_narrow_runtime_api()
  {
    var guard = new NodeProfileWriteGuard(NodeProfile);
    var allowed = new[]
    {
      ListDevices, GetDevice, GetCamState, ListStorages, GetCameraStorages,
      ResolveIntegrationRoute, ActivateAlarmOverride, ExpireAlarmOverrides,
      AcknowledgeAlarmOverrideExpiry, NotifyCameraRuntimeChanged,
      RecordLinkSession, RegisterIntegration,
      Heartbeat, ReportNodeConfigConsumer, GetNodeConfigApplyState, GetNodeConfigCommandAdmission,
      ReportCameraAssignmentStop, ListCameraAssignmentStops,
      ReportCameraAssignmentTailDrained, ListCameraAssignmentTails,
      ReportDevicePurgeStop, PublishState, PullStateChanges, BeginStateSnapshot,
      PullStateSnapshotPage,
    };
    foreach (var method in allowed)
    {
      var response = await guard.UnaryServerHandler(
        "request", new RoutedContext(method),
        (string request, ServerCallContext _) => Task.FromResult(request + ":ok"));
      Assert.Equal("request:ok", response);
    }
  }

  [Fact]
  public async Task Node_profile_refuses_administrative_writes_and_site_only_operations()
  {
    var guard = new NodeProfileWriteGuard(NodeProfile);
    var denied = new[]
    {
      "/vms.cfg.CfgService/UpsertRecordingProfile",
      "/vms.cfg.CfgService/SetCameraContinuousRecording",
      "/vms.cfg.CfgService/SetStreamOverride",
      "/vms.cfg.CfgService/EnrollNode",
      "/vms.cfg.CfgService/ReserveLinkSession",
      "/vms.cfg.CfgService/PrepareNodeConfigArtifact",
      "/vms.cfg.CfgService/InstallDemo",
      "/vms.cfg.CfgService/SetCamArmed",
      "/vms.cfg.CfgService/ReportNodeConfigStatus",
      "/vms.cfg.CfgService/BeginCameraMove",
      "/vms.cfg.CfgService/CancelCameraMove",
      "/vms.cfg.CfgService/GetCameraMove",
      "/vms.cfg.StorageService/AddStorage",
      "/vms.cfg.StorageService/SetCameraStorages",
    };
    foreach (var method in denied)
    {
      var error = await Assert.ThrowsAsync<RpcException>(() => guard.UnaryServerHandler(
        "request", new RoutedContext(method),
        (string request, ServerCallContext _) => Task.FromResult(request)));
      Assert.Equal(StatusCode.FailedPrecondition, error.StatusCode);
      Assert.Contains("not allowed on a Node", error.Status.Detail);
    }
  }

  [Fact]
  public async Task Node_profile_allows_local_client_streaming_artifact_apply()
  {
    var guard = new NodeProfileWriteGuard(NodeProfile);
    var response = await guard.ClientStreamingServerHandler(
      new NoopStreamReader<string>(), new RoutedContext(ApplyNodeConfigArtifact),
      (IAsyncStreamReader<string> _, ServerCallContext _) => Task.FromResult("applied"));
    Assert.Equal("applied", response);
  }

  [Fact]
  public async Task Node_profile_refuses_streaming_artifact_fetch()
  {
    var guard = new NodeProfileWriteGuard(NodeProfile);
    var error = await Assert.ThrowsAsync<RpcException>(() => guard.ServerStreamingServerHandler(
      "request", new NoopStreamWriter<string>(),
      new RoutedContext("/vms.cfg.CfgService/FetchNodeConfigArtifact"),
      (string request, IServerStreamWriter<string> _, ServerCallContext _) => Task.CompletedTask));
    Assert.Equal(StatusCode.FailedPrecondition, error.StatusCode);
  }

  [PostgresFact]
  public async Task Node_profile_runs_device_purge_stop_through_interceptor_and_handler_only_for_required_executors()
  {
    PostgresFactAttribute.RequireDsn();
    await using var database = await TempDatabase.CreateAsync();
    const string serverId = "node-guard";
    const string fsId = "node-guard-fs";
    const string deviceId = "55555555-5555-5555-5555-555555555555";
    const string deviceGeneration = "66666666-6666-6666-6666-666666666666";
    await database.ExecAsync("""
      UPDATE node_config_state
      SET status = 'applied', active_server_id = $1, active_generation = 1, active_sha256 = '00'
      WHERE id = 1;
      """, serverId);
    await database.ExecAsync("""
      INSERT INTO node_device_purge_tombstone (
        device_id, kind, device_generation, assignment_revision, required_executors)
      VALUES ($1::uuid, 'camera', $2::uuid, 1, ARRAY[$3, $4]);
      """, deviceId, deviceGeneration, serverId, fsId);

    var service = new CfgServiceImpl(
      null!, null!, null!, null!, null!, null!, null!, null!,
      new VmsCfgBusSettings("orderpubsub", "statestore"),
      null!, null!, null!, null!, null!, null!, null!,
      NullLogger<CfgServiceImpl>.Instance,
      profile: DeploymentProfile.FromRole("node", null),
      nodeDevicePurges: new NodeDevicePurgeService(database.Factory));
    var guard = new NodeProfileWriteGuard(NodeProfile);
    UnaryServerMethod<ReportDevicePurgeStopRequest, OperationStatus> handler =
      (request, context) => service.ReportDevicePurgeStop(request, context);

    var foreign = await guard.UnaryServerHandler(
      new ReportDevicePurgeStopRequest
      {
        ServerId = serverId,
        DeviceId = deviceId,
        ExecutorId = "foreign-executor",
        Error = string.Empty,
      }, new RoutedContext(ReportDevicePurgeStop), handler);
    Assert.False(foreign.Success);
    Assert.Contains("not required", foreign.Message);
    Assert.Equal(0L, await database.CountAsync(
      "SELECT count(*) FROM node_device_purge_stop WHERE device_id = $1::uuid;", deviceId));

    foreach (var executor in new[] { serverId, fsId })
    {
      var accepted = await guard.UnaryServerHandler(
        new ReportDevicePurgeStopRequest
        {
          ServerId = serverId,
          DeviceId = deviceId,
          ExecutorId = executor,
          Error = string.Empty,
        }, new RoutedContext(ReportDevicePurgeStop), handler);
      Assert.True(accepted.Success);
    }
    Assert.Equal(2L, await database.CountAsync(
      "SELECT count(*) FROM node_device_purge_stop WHERE device_id = $1::uuid;", deviceId));

    // The runtime exception does not open any administrative write on the Node profile.
    var denied = await Assert.ThrowsAsync<RpcException>(() => guard.UnaryServerHandler(
      new ReportDevicePurgeStopRequest(), new RoutedContext("/vms.cfg.CfgService/ReportNodeConfigStatus"),
      handler));
    Assert.Equal(StatusCode.FailedPrecondition, denied.StatusCode);
  }

  [Fact]
  public async Task Site_profile_keeps_every_operation()
  {
    var guard = new NodeProfileWriteGuard(SiteProfile);
    foreach (var method in new[]
    {
      "/vms.cfg.CfgService/UpsertRecordingProfile",
      "/vms.cfg.CfgService/PrepareNodeConfigArtifact",
      "/vms.cfg.StorageService/AddStorage",
    })
    {
      var response = await guard.UnaryServerHandler(
        "request", new RoutedContext(method),
        (string request, ServerCallContext _) => Task.FromResult(request + ":ok"));
      Assert.Equal("request:ok", response);
    }
  }

  private sealed class RoutedContext(string method) : ServerCallContext
  {
    protected override string MethodCore => method;
    protected override string HostCore => "localhost";
    protected override string PeerCore => "ipv4:127.0.0.1:1";
    protected override DateTime DeadlineCore => DateTime.UtcNow.AddMinutes(1);
    protected override Metadata RequestHeadersCore { get; } = [];
    protected override CancellationToken CancellationTokenCore => default;
    protected override Metadata ResponseTrailersCore { get; } = [];
    protected override Status StatusCore { get; set; }
    protected override WriteOptions? WriteOptionsCore { get; set; }
    protected override AuthContext AuthContextCore => null!;
    protected override ContextPropagationToken CreatePropagationTokenCore(
      ContextPropagationOptions? options) => throw new NotSupportedException();
    protected override Task WriteResponseHeadersAsyncCore(Metadata responseHeaders) => Task.CompletedTask;
  }

  private sealed class NoopStreamWriter<T> : IServerStreamWriter<T>
  {
    public WriteOptions? WriteOptions { get; set; }
    public Task WriteAsync(T message) => Task.CompletedTask;
  }

  private sealed class NoopStreamReader<T> : IAsyncStreamReader<T>
  {
    public T Current => default!;
    public Task<bool> MoveNext(CancellationToken cancellationToken) => Task.FromResult(false);
  }

  private sealed class TempDatabase : IAsyncDisposable
  {
    private TempDatabase(string name, string connectionString, NpgsqlDataSource source,
      IDbContextFactory<VmsCfgDbContext> factory)
    {
      Name = name;
      ConnectionString = connectionString;
      Source = source;
      Factory = factory;
    }

    public string Name { get; }
    public string ConnectionString { get; }
    public NpgsqlDataSource Source { get; }
    public IDbContextFactory<VmsCfgDbContext> Factory { get; }

    public static async Task<TempDatabase> CreateAsync()
    {
      var builder = new NpgsqlConnectionStringBuilder(
        Environment.GetEnvironmentVariable(PostgresFactAttribute.DsnVariable)!);
      var name = "ta_guard_test_" + Guid.NewGuid().ToString("N")[..12];
      var adminBuilder = new NpgsqlConnectionStringBuilder(builder.ConnectionString)
      {
        Database = "postgres", Pooling = false,
      };
      await using (var admin = new NpgsqlConnection(adminBuilder.ConnectionString))
      {
        await admin.OpenAsync();
        await using var create = new NpgsqlCommand($"CREATE DATABASE {name};", admin);
        await create.ExecuteNonQueryAsync();
      }
      var dbBuilder = new NpgsqlConnectionStringBuilder(builder.ConnectionString)
      {
        Database = name, Pooling = false,
      };
      await using (var migrationSource = new NpgsqlDataSourceBuilder(dbBuilder.ConnectionString).Build())
      {
        await new VmsDbMigrator(migrationSource, "VmsCfgTest", AppContext.BaseDirectory,
          "hashtext('ta_vms_schema_migrations')").MigrateAsync();
      }
      var source = new NpgsqlDataSourceBuilder(dbBuilder.ConnectionString).Build();
      var options = new DbContextOptionsBuilder<VmsCfgDbContext>().UseNpgsql(source).Options;
      return new TempDatabase(name, dbBuilder.ConnectionString, source,
        new PooledDbContextFactory<VmsCfgDbContext>(options));
    }

    public async Task ExecAsync(string sql, params object[] values)
    {
      await using var command = Source.CreateCommand(sql);
      for (var i = 0; i < values.Length; i++)
        command.Parameters.AddWithValue(values[i]);
      await command.ExecuteNonQueryAsync();
    }

    public async Task<long> CountAsync(string sql, params object[] values)
    {
      await using var command = Source.CreateCommand(sql);
      for (var i = 0; i < values.Length; i++)
        command.Parameters.AddWithValue(values[i]);
      var value = await command.ExecuteScalarAsync();
      return Convert.ToInt64(value);
    }

    public async ValueTask DisposeAsync()
    {
      await Source.DisposeAsync();
      var builder = new NpgsqlConnectionStringBuilder(ConnectionString)
      {
        Database = "postgres", Pooling = false,
      };
      await using var admin = new NpgsqlConnection(builder.ConnectionString);
      await admin.OpenAsync();
      await using (var terminate = new NpgsqlCommand(
        "SELECT pg_terminate_backend(pid) FROM pg_stat_activity WHERE datname = $1 AND pid <> pg_backend_pid();",
        admin))
      {
        terminate.Parameters.AddWithValue(Name);
        await terminate.ExecuteNonQueryAsync();
      }
      await using var drop = new NpgsqlCommand($"DROP DATABASE IF EXISTS {Name};", admin);
      await drop.ExecuteNonQueryAsync();
    }
  }
}
