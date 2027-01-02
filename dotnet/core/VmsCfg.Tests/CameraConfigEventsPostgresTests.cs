using Dapr.Client;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Vms.Cfg;
using VmsDb;

namespace VmsCfg.Tests;

/// <summary>
/// M1 of plan 35: declarative camera writes publish device-config-changed (with their node), runtime
/// paths publish camera-runtime-changed, recording-profile edits announce their users, and a failed
/// publication never rolls back the committed write. Needs PostgreSQL; runs when VMS_CFG_TEST_DSN
/// points at a scratch database.
/// </summary>
[Collection("VmsCfgPostgres")]
public class CameraConfigEventsPostgresTests
{
  private const string ServerA = "events-srv-a";
  private const string ServerB = "events-srv-b";
  private const string PubSubName = "pubsub";
  private const string StateStoreName = "statestore";
  private const string StreamName = "main";
  private const string StreamNameSecondary = "sub";
  private const string ScheduleTimezone = "UTC";
  private const string CameraKind = DeviceKinds.Camera;
  private const string OnvifIntegration = DeviceKinds.Onvif;

  private static readonly string? Dsn = Environment.GetEnvironmentVariable("VMS_CFG_TEST_DSN");

  private sealed class Fixture : IAsyncDisposable
  {
    public required NpgsqlDataSource Source { get; init; }
    public required IDbContextFactory<VmsCfgDbContext> DbFactory { get; init; }
    public required CfgServiceImpl Cfg { get; init; }
    public required CameraConfigService CameraConfig { get; init; }
    public required Vms.Cfg.StorageService.StorageServiceBase StorageService { get; init; }
    public required RecordingDeviceConfigNotifier DeviceNotifier { get; init; }
    public required RecordingRuntimeConfigNotifier RuntimeNotifier { get; init; }
    public required CameraStorage Storage { get; init; }

    public void ClearEvents()
    {
      DeviceNotifier.Clear();
      RuntimeNotifier.Clear();
    }

    public async ValueTask DisposeAsync() => await Source.DisposeAsync();
  }

  private sealed class RecordingDeviceConfigNotifier : DeviceConfigNotifier
  {
    public List<DeviceConfigChanged> Published { get; } = [];
    public int VersionWrites { get; private set; }
    public int VersionAttempts { get; private set; }
    public int PublishAttempts { get; private set; }
    public bool FailPublish { get; set; }
    public bool FailVersion { get; set; }

    public RecordingDeviceConfigNotifier(ScheduleDb scheduleDb, VmsCfgBusSettings settings)
      : base(scheduleDb, null!, settings, NullLogger<DeviceConfigNotifier>.Instance)
    {
    }

    public void Clear()
    {
      Published.Clear();
      VersionWrites = 0;
      VersionAttempts = 0;
      PublishAttempts = 0;
    }

    protected override Task WriteVersionAsync(CancellationToken ct)
    {
      VersionAttempts++;
      if (FailVersion)
        throw new InvalidOperationException("state store down");
      VersionWrites++;
      return Task.CompletedTask;
    }

    protected override Task PublishEventAsync(DeviceConfigChanged payload, CancellationToken ct)
    {
      PublishAttempts++;
      if (FailPublish)
        throw new InvalidOperationException("bus down");
      Published.Add(payload);
      return Task.CompletedTask;
    }
  }

  private sealed class RecordingRuntimeConfigNotifier : RuntimeConfigNotifier
  {
    public List<CameraRuntimeChanged> Published { get; } = [];
    public int Attempts { get; private set; }
    public int VersionWrites { get; private set; }
    public bool FailVersion { get; set; }
    public bool FailPublish { get; set; }

    public RecordingRuntimeConfigNotifier(ScheduleDb scheduleDb, VmsCfgBusSettings settings)
      : base(scheduleDb, null!, settings, NullLogger<RuntimeConfigNotifier>.Instance)
    {
    }

    public void Clear()
    {
      Published.Clear();
      Attempts = 0;
      VersionWrites = 0;
    }

    protected override Task WriteVersionAsync(CancellationToken ct)
    {
      if (FailVersion)
        throw new InvalidOperationException("state store down");
      VersionWrites++;
      return Task.CompletedTask;
    }

    protected override Task PublishEventAsync(CameraRuntimeChanged payload, CancellationToken ct)
    {
      Attempts++;
      if (FailPublish)
        throw new InvalidOperationException("bus down");
      Published.Add(payload);
      return Task.CompletedTask;
    }
  }

  private sealed class TestServerCallContext : ServerCallContext
  {
    public static TestServerCallContext Default { get; } = new();

    protected override string MethodCore => "test";
    protected override string HostCore => "localhost";
    protected override string PeerCore => "ipv4:127.0.0.1:1";
    protected override DateTime DeadlineCore => DateTime.MaxValue;
    protected override Metadata RequestHeadersCore { get; } = [];
    protected override CancellationToken CancellationTokenCore => default;
    protected override Metadata ResponseTrailersCore { get; } = [];
    protected override Status StatusCore { get; set; }
    protected override WriteOptions? WriteOptionsCore { get; set; }
    protected override AuthContext AuthContextCore => null!;

    protected override ContextPropagationToken CreatePropagationTokenCore(
      ContextPropagationOptions? options) => null!;

    protected override Task WriteResponseHeadersAsyncCore(Metadata responseHeaders) =>
      Task.CompletedTask;
  }

  private static async Task<Fixture?> OpenAsync(string? dsn = null)
  {
    var connectionString = dsn ?? Dsn;
    if (string.IsNullOrWhiteSpace(connectionString))
      return null;

    await using (var migrationSource = new NpgsqlDataSourceBuilder(connectionString).Build())
    {
      await new VmsDbMigrator(
        migrationSource, "VmsCfgTest", AppContext.BaseDirectory,
        "hashtext('ta_vms_schema_migrations')").MigrateAsync();
    }

    var source = new NpgsqlDataSourceBuilder(connectionString).Build();
    var options = new DbContextOptionsBuilder<VmsCfgDbContext>().UseNpgsql(source).Options;
    var factory = new PooledDbContextFactory<VmsCfgDbContext>(options);

    await EnsureServerAsync(source, ServerA);
    await EnsureServerAsync(source, ServerB);

    var settings = new VmsCfgBusSettings(PubSubName, StateStoreName);
    var siteProfile = DeploymentProfile.FromRole("site", null);
    var dapr = new DaprClientBuilder().UseHttpEndpoint("http://127.0.0.1:1").Build();
    if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("PUBSUB_NAME")))
      Environment.SetEnvironmentVariable("PUBSUB_NAME", PubSubName);
    if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DAPR_STATE_STORE_NAME")))
      Environment.SetEnvironmentVariable("DAPR_STATE_STORE_NAME", StateStoreName);
    var scheduleDb = new ScheduleDb(factory);
    var scheduleCache = new ScheduleCache(scheduleDb, dapr, NullLogger<ScheduleCache>.Instance);
    var streamStats = new StreamStatsCache(dapr, NullLogger<StreamStatsCache>.Instance);
    var generations = new NodeConfigGenerationStorage(factory, siteProfile);
    var storage = new CameraStorage(
      source, factory, scheduleCache, streamStats, NullLogger<CameraStorage>.Instance, siteProfile,
      generations);
    var nodes = new NodeRegistry(factory, storage, NullLogger<NodeRegistry>.Instance);
    var storageDb = new StorageDb(factory);
    var integrations = new IntegrationRegistry(source, factory, NullLogger<IntegrationRegistry>.Instance);
    await integrations.EnsureBuiltinAsync(default);

    var deviceNotifier = new RecordingDeviceConfigNotifier(scheduleDb, settings);
    var runtimeNotifier = new RecordingRuntimeConfigNotifier(scheduleDb, settings);
    var cameraConfig = new CameraConfigService(
      storage, nodes, storageDb, factory, deviceNotifier,
      NullLogger<CameraConfigService>.Instance, siteProfile);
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
      new NoPurgeNotifier(),
      NullLogger<DeviceLifecycleService>.Instance,
      siteProfile);
    var storageService = new StorageServiceImpl(
      storageDb, cameraConfig, dapr, NullLogger<StorageServiceImpl>.Instance);

    var cfg = new CfgServiceImpl(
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
      NullLogger<CfgServiceImpl>.Instance);

    return new Fixture
    {
      Source = source,
      DbFactory = factory,
      Cfg = cfg,
      CameraConfig = cameraConfig,
      StorageService = storageService,
      DeviceNotifier = deviceNotifier,
      RuntimeNotifier = runtimeNotifier,
      Storage = storage,
    };
  }

  private static async Task EnsureServerAsync(NpgsqlDataSource source, string serverId)
  {
    await using var command = source.CreateCommand("""
      INSERT INTO media_server_node (server_id, fs_id, onvif_id, logger_id, name)
      VALUES ($1, $2 || '-fs', $2 || '-onvif', $2 || '-logger', $1)
      ON CONFLICT (server_id) DO NOTHING;
      """);
    command.Parameters.AddWithValue(serverId);
    command.Parameters.AddWithValue(serverId);
    await command.ExecuteNonQueryAsync();
  }

  private static string NewCameraId() => Guid.NewGuid().ToString();

  private static async Task<string> CreateCameraAsync(
    Fixture fixture, string serverId = ServerA)
  {
    var cameraId = NewCameraId();
    await CameraFixtures.InsertCameraAsync(fixture.Source, cameraId, serverId);
    return cameraId;
  }

  private static async Task<CameraSetup> GetCameraSetupAsync(Fixture fixture, string cameraId)
  {
    var response = await fixture.Cfg.GetDevice(
      new GetDeviceRequest { Id = cameraId }, TestServerCallContext.Default);
    Assert.True(response.Found);
    return response.Device.Camera;
  }

  private static async Task AddStreamAsync(
    Fixture fixture,
    string cameraId,
    string streamName = StreamName,
    Guid? recordingProfileId = null,
    Guid? overrideProfileId = null,
    bool recordable = true)
  {
    await using var command = fixture.Source.CreateCommand("""
      INSERT INTO camera_stream
        (camera_id, stream_name, profile_token, path, web_rtc, recording_profile_id,
         override_profile_id, recordable)
      VALUES ($1::uuid, $2, $2, $2, true, $3, $4, $5);
      """);
    command.Parameters.AddWithValue(cameraId);
    command.Parameters.AddWithValue(streamName);
    command.Parameters.Add(new NpgsqlParameter
    {
      Value = (object?)recordingProfileId ?? DBNull.Value,
      NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Uuid,
    });
    command.Parameters.Add(new NpgsqlParameter
    {
      Value = (object?)overrideProfileId ?? DBNull.Value,
      NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Uuid,
    });
    command.Parameters.AddWithValue(recordable);
    await command.ExecuteNonQueryAsync();
  }

  private static RecordingProfile UserProfile(
    string? id = null,
    string? name = null,
    RecordingMode mode = RecordingMode.RecordingContinuous,
    uint segmentSeconds = 60,
    bool isOverridePreset = false) => new()
  {
    Id = id ?? string.Empty,
    Name = name ?? "profile-" + Guid.NewGuid().ToString("N")[..8],
    Mode = mode,
    SegmentSeconds = segmentSeconds,
    IsOverridePreset = isOverridePreset,
  };

  private static void AssertSingleCameraEvent(
    Fixture fixture,
    string cameraId,
    string containerId,
    string? kind = CameraKind,
    string? integration = OnvifIntegration)
  {
    var published = Assert.Single(fixture.DeviceNotifier.Published);
    Assert.Equal(kind, published.Kind);
    Assert.Equal(integration, published.Integration);
    Assert.Equal([cameraId], published.DeviceIds);
    Assert.Equal([containerId], published.ContainerIds);
  }

  private static async Task<long> RevisionAsync(Fixture fixture, string cameraId)
  {
    await using var command = fixture.Source.CreateCommand(
      "SELECT config_revision FROM device WHERE id = $1::uuid;");
    command.Parameters.AddWithValue(cameraId);
    return Convert.ToInt64(await command.ExecuteScalarAsync());
  }

  private static async Task<long> ScalarLongForCameraAsync(Fixture fixture, string sql, string cameraId)
  {
    await using var command = fixture.Source.CreateCommand(sql);
    command.Parameters.AddWithValue(cameraId);
    return Convert.ToInt64(await command.ExecuteScalarAsync());
  }

  private static async Task<long> ScalarLongAsync(
    Fixture fixture, string sql, string cameraId, string stream)
  {
    await using var command = fixture.Source.CreateCommand(sql);
    command.Parameters.AddWithValue(cameraId);
    command.Parameters.AddWithValue(stream);
    return Convert.ToInt64(await command.ExecuteScalarAsync());
  }

  private static async Task ClearAlarmOverrideExpiryAsync(Fixture fixture)
  {
    await using var command = fixture.Source.CreateCommand("""
      DELETE FROM alarm_override_expiry_pending;
      UPDATE camera_stream
      SET override_profile_id = NULL, alarm_override_until = NULL
      WHERE override_profile_id IS NOT NULL OR alarm_override_until IS NOT NULL;
      """);
    await command.ExecuteNonQueryAsync();
  }

  private static async Task ForceExpiredOverrideAsync(Fixture fixture, string cameraId)
  {
    await using var expire = fixture.Source.CreateCommand("""
      UPDATE camera_stream
      SET alarm_override_until = now() - interval '1 minute'
      WHERE camera_id = $1::uuid;
      """);
    expire.Parameters.AddWithValue(cameraId);
    await expire.ExecuteNonQueryAsync();
  }

  private static RecordingSchedule WeeklySchedule(string id, string name, bool includeWindow = true)
  {
    var schedule = new RecordingSchedule
    {
      Id = id,
      Name = name,
      Timezone = ScheduleTimezone,
    };
    if (includeWindow)
    {
      schedule.Windows.Add(new ScheduleWindow
      {
        Kind = ScheduleWindowKind.ScheduleWindowWeekly,
        DayOfWeek = 1,
        StartSecond = 0,
        EndSecond = 3600,
      });
    }
    return schedule;
  }

  [Fact]
  public async Task EveryCameraConfigurationRpcPublishesDeviceConfigChangedForItsNode()
  {
    var f = await OpenAsync();
    if (f is null)
      return;
    await using var fixture = f;

    var cameraId = await CreateCameraAsync(fixture);
    var masterId = await CreateCameraAsync(fixture);
    await AddStreamAsync(fixture, cameraId);
    var profile = UserProfile(id: Guid.NewGuid().ToString());
    var createdProfile = await fixture.Cfg.UpsertRecordingProfile(
      profile, TestServerCallContext.Default);
    Assert.True(createdProfile.Success);

    fixture.ClearEvents();

    var setOverride = await fixture.Cfg.SetStreamOverride(new SetStreamOverrideRequest
    {
      CameraId = cameraId,
      StreamName = StreamName,
      ProfileId = profile.Id,
    }, TestServerCallContext.Default);
    Assert.True(setOverride.Success);
    AssertSingleCameraEvent(fixture, cameraId, ServerA);

    fixture.ClearEvents();
    var clearOverride = await fixture.Cfg.ClearStreamOverride(new ClearStreamOverrideRequest
    {
      CameraId = cameraId,
      StreamName = StreamName,
    }, TestServerCallContext.Default);
    Assert.True(clearOverride.Success);
    AssertSingleCameraEvent(fixture, cameraId, ServerA);

    fixture.ClearEvents();
    var setProfile = await fixture.Cfg.SetStreamRecordingProfile(new SetStreamRecordingProfileRequest
    {
      CameraId = cameraId,
      StreamName = StreamName,
      ProfileId = profile.Id,
    }, TestServerCallContext.Default);
    Assert.True(setProfile.Success);
    AssertSingleCameraEvent(fixture, cameraId, ServerA);

    fixture.ClearEvents();
    var continuous = await fixture.Cfg.SetCameraContinuousRecording(
      new SetCameraContinuousRecordingRequest { CameraId = cameraId, On = true },
      TestServerCallContext.Default);
    Assert.True(continuous.Success);
    AssertSingleCameraEvent(fixture, cameraId, ServerA);

    fixture.ClearEvents();
    var filter = await fixture.Cfg.UpsertOnvifAlarmFilter(new OnvifAlarmFilter
    {
      CameraId = cameraId,
      FilterText = "tns1:RuleEngine/CellMotionDetector/Motion",
    }, TestServerCallContext.Default);
    AssertSingleCameraEvent(fixture, cameraId, ServerA);

    fixture.ClearEvents();
    var removedFilter = await fixture.Cfg.RemoveOnvifAlarmFilter(
      new OnvifAlarmFilterRequest { Id = filter.Id }, TestServerCallContext.Default);
    Assert.True(removedFilter.Success);
    AssertSingleCameraEvent(fixture, cameraId, ServerA);

    fixture.ClearEvents();
    await fixture.Cfg.SubscribeOnvifEvents(
      new OnvifSubscriptionRequest { CameraId = cameraId }, TestServerCallContext.Default);
    AssertSingleCameraEvent(fixture, cameraId, ServerA);

    fixture.ClearEvents();
    await fixture.Cfg.UnsubscribeOnvifEvents(
      new OnvifSubscriptionRequest { CameraId = cameraId }, TestServerCallContext.Default);
    AssertSingleCameraEvent(fixture, cameraId, ServerA);

    fixture.ClearEvents();
    await fixture.Cfg.SetOnvifSubscribed(
      new SetOnvifSubscribedRequest { CameraId = cameraId, Subscribed = true },
      TestServerCallContext.Default);
    AssertSingleCameraEvent(fixture, cameraId, ServerA);

    fixture.ClearEvents();
    await fixture.Cfg.SetOnvifPollConfig(new SetOnvifPollConfigRequest
    {
      CameraId = cameraId,
      PollTimeoutSeconds = 5,
      MessageLimit = 100,
    }, TestServerCallContext.Default);
    AssertSingleCameraEvent(fixture, cameraId, ServerA);

    fixture.ClearEvents();
    await fixture.Cfg.UpsertPtzCalibration(new UpsertPtzCalibrationRequest
    {
      Calibration = new PtzCalibration
      {
        CameraId = cameraId,
        PanDx = 1,
        PanDy = 0,
        TiltDx = 0,
        TiltDy = 1,
        Confidence = 0.9f,
        Method = PtzCalibrationMethod.PtzCalibrationAuto,
      },
    }, TestServerCallContext.Default);
    AssertSingleCameraEvent(fixture, cameraId, ServerA);

    fixture.ClearEvents();
    var removedCalibration = await fixture.Cfg.RemovePtzCalibration(
      new RemovePtzCalibrationRequest { CameraId = cameraId }, TestServerCallContext.Default);
    Assert.True(removedCalibration.Success);
    AssertSingleCameraEvent(fixture, cameraId, ServerA);

    fixture.ClearEvents();
    var policy = await fixture.Cfg.UpsertPtzTrackingPolicy(
      new UpsertPtzTrackingPolicyRequest
      {
        Policy = new PtzTrackingPolicy { CameraId = cameraId, Enabled = true },
      },
      TestServerCallContext.Default);
    Assert.True(policy.Success);
    AssertSingleCameraEvent(fixture, cameraId, ServerA);

    fixture.ClearEvents();
    var binding = await fixture.Cfg.UpsertPtzSlaveBinding(
      new UpsertPtzSlaveBindingRequest
      {
        Binding = new PtzSlaveBinding
        {
          SlaveCameraId = cameraId,
          MasterCameraId = masterId,
          Method = PtzSlaveBindingMethod.PtzSlaveBindingAbsolute,
        },
      },
      TestServerCallContext.Default);
    Assert.True(binding.Success);
    AssertSingleCameraEvent(fixture, cameraId, ServerA);

    fixture.ClearEvents();
    var removedBinding = await fixture.Cfg.RemovePtzSlaveBinding(
      new RemovePtzSlaveBindingRequest { SlaveCameraId = cameraId },
      TestServerCallContext.Default);
    Assert.True(removedBinding.Success);
    AssertSingleCameraEvent(fixture, cameraId, ServerA);

    // Resolution is read-only and never picks a default from the catalog restriction alone.
    var mediaMtxId = Guid.NewGuid().ToString();
    await using (var cmd = fixture.Source.CreateCommand("""
      INSERT INTO media_mtx_server (id, name, host, server_id)
      VALUES ($1::uuid, $2, 'localhost', $3);
      """))
    {
      cmd.Parameters.AddWithValue(mediaMtxId);
      cmd.Parameters.AddWithValue("mtx-" + mediaMtxId[..8]);
      cmd.Parameters.AddWithValue(ServerA);
      await cmd.ExecuteNonQueryAsync();
    }
    fixture.ClearEvents();
    var beforeResolve = await RevisionAsync(fixture, cameraId);
    var none = await fixture.Cfg.GetCameraMediaMtxServer(
      new SourceRequest { SourceId = cameraId }, TestServerCallContext.Default);
    Assert.False(none.Found);
    Assert.Equal(beforeResolve, await RevisionAsync(fixture, cameraId));
    Assert.Empty(fixture.DeviceNotifier.Published);

    // Configuring this isolated node's default updates its inheriting camera and nothing else.
    var node = "mtx-default-node-" + Guid.NewGuid().ToString("N")[..10];
    await EnsureServerAsync(fixture.Source, node);
    var inheritingCamera = await CreateCameraAsync(fixture, node);
    var defaultId = Guid.NewGuid().ToString();
    await using (var cmd = fixture.Source.CreateCommand("""
      INSERT INTO media_mtx_server (id, name, host, server_id)
      VALUES ($1::uuid, $2, 'localhost', $3);
      """))
    {
      cmd.Parameters.AddWithValue(defaultId);
      cmd.Parameters.AddWithValue("default-" + defaultId[..8]);
      cmd.Parameters.AddWithValue(node);
      await cmd.ExecuteNonQueryAsync();
    }
    fixture.ClearEvents();
    var setDefault = await fixture.Cfg.SetNodeMediaMtxServer(new SetNodeMediaMtxServerRequest
    {
      ServerId = node, MediaMtxServerId = defaultId,
    }, TestServerCallContext.Default);
    Assert.True(setDefault.Success);
    AssertSingleCameraEvent(fixture, inheritingCamera, node);
    fixture.ClearEvents();
    var resolved = await fixture.Cfg.GetCameraMediaMtxServer(
      new SourceRequest { SourceId = inheritingCamera }, TestServerCallContext.Default);
    Assert.True(resolved.Found);
    Assert.Equal(defaultId, resolved.Server.Id);
    Assert.Empty(fixture.DeviceNotifier.Published);
    await using (var check = fixture.Source.CreateCommand(
      "SELECT media_mtx_server_id::text FROM camera_setup WHERE camera_id = $1::uuid;"))
    {
      check.Parameters.AddWithValue(inheritingCamera);
      Assert.True(await check.ExecuteScalarAsync() is null or DBNull);
    }
  }

  [Fact]
  public async Task UnusedMediaMtxRowsDoNotAnnounceCamerasOrWriteTheVersionKey()
  {
    var f = await OpenAsync();
    if (f is null)
      return;
    await using var fixture = f;
    fixture.ClearEvents();

    var mediaMtxId = Guid.NewGuid().ToString();
    var upsert = await fixture.Cfg.UpsertMediaMtxServer(new MediaMtxServer
    {
      Id = mediaMtxId,
      Name = "mtx-" + mediaMtxId[..8],
      Host = "localhost",
      RtspPort = 8554,
      WebrtcPort = 8889,
      ApiPort = 9997,
    }, TestServerCallContext.Default);
    Assert.True(upsert.Success);
    Assert.Empty(fixture.DeviceNotifier.Published);
    Assert.Equal(0, fixture.DeviceNotifier.VersionWrites);

    var removed = await fixture.Cfg.RemoveMediaMtxServer(
      new MediaMtxServerRequest { Id = mediaMtxId }, TestServerCallContext.Default);
    Assert.True(removed.Success);
    Assert.Empty(fixture.DeviceNotifier.Published);
    Assert.Equal(0, fixture.DeviceNotifier.VersionWrites);
  }

  [Fact]
  public async Task CameraConfigNotificationCarriesTheOldNodeWhenTheCurrentLookupIsGoneOrMoved()
  {
    var f = await OpenAsync();
    if (f is null)
      return;
    await using var fixture = f;

    var cameraId = await CreateCameraAsync(fixture, ServerA);
    fixture.ClearEvents();

    // Moved: the row already says server-b, the caller knows it was on server-a.
    await using (var cmd = fixture.Source.CreateCommand(
      "UPDATE camera_setup SET server_id = $2 WHERE camera_id = $1::uuid;"))
    {
      cmd.Parameters.AddWithValue(cameraId);
      cmd.Parameters.AddWithValue(ServerB);
      await cmd.ExecuteNonQueryAsync();
    }
    await fixture.DeviceNotifier.NotifyCameraConfigAsync(
      [cameraId],
      new Dictionary<string, string> { [cameraId] = ServerA },
      default);

    var moved = Assert.Single(fixture.DeviceNotifier.Published);
    Assert.Equal([cameraId], moved.DeviceIds);
    Assert.Equal([ServerA, ServerB], moved.ContainerIds);

    // Deleted: current lookup returns nothing, the old node still has to hear.
    fixture.ClearEvents();
    await CameraFixtures.DeleteCameraAsync(fixture.Source, cameraId);
    await fixture.DeviceNotifier.NotifyCameraConfigAsync(
      [cameraId],
      new Dictionary<string, string> { [cameraId] = ServerA },
      default);

    var deleted = Assert.Single(fixture.DeviceNotifier.Published);
    Assert.Equal([cameraId], deleted.DeviceIds);
    Assert.Equal([ServerA], deleted.ContainerIds);
  }

  [Fact]
  public async Task ARuntimeAlarmOverridePublishesOnlyTheRuntimeTopicAndAnExtensionPublishesNothing()
  {
    var f = await OpenAsync();
    if (f is null)
      return;
    await using var fixture = f;

    var cameraId = await CreateCameraAsync(fixture);
    await AddStreamAsync(fixture, cameraId);
    fixture.ClearEvents();

    var until = Timestamp.FromDateTime(DateTime.UtcNow.AddMinutes(5));
    var started = await fixture.Cfg.ActivateAlarmOverride(
      new ActivateAlarmOverrideRequest { CameraId = cameraId, Until = until },
      TestServerCallContext.Default);
    Assert.True(started.Activated);

    Assert.Empty(fixture.DeviceNotifier.Published);
    var runtime = Assert.Single(fixture.RuntimeNotifier.Published);
    Assert.Equal(ServerA, runtime.ServerId);
    Assert.Equal([cameraId], runtime.CameraIds);

    fixture.ClearEvents();
    var extended = await fixture.Cfg.ActivateAlarmOverride(
      new ActivateAlarmOverrideRequest
      {
        CameraId = cameraId,
        Until = Timestamp.FromDateTime(DateTime.UtcNow.AddMinutes(10)),
      },
      TestServerCallContext.Default);
    Assert.False(extended.Activated);
    Assert.Empty(fixture.DeviceNotifier.Published);
    Assert.Empty(fixture.RuntimeNotifier.Published);
  }

  [Fact]
  public async Task GetDevicePinsScheduleAndAlarmOverridePrecedence()
  {
    var f = await OpenAsync();
    if (f is null)
      return;
    await using var fixture = f;

    var presetId = Guid.NewGuid();
    var createdPreset = await fixture.Cfg.UpsertRecordingProfile(
      UserProfile(id: presetId.ToString(), name: "prealarm-" + Guid.NewGuid().ToString("N")[..8],
        mode: RecordingMode.RecordingPrealarm, segmentSeconds: 15, isOverridePreset: true),
      TestServerCallContext.Default);
    Assert.True(createdPreset.Success);

    var cameraId = await CreateCameraAsync(fixture);
    await AddStreamAsync(fixture, cameraId);

    var scheduleId = Guid.NewGuid().ToString();
    var schedule = new RecordingSchedule
    {
      Id = scheduleId,
      Name = "active-" + Guid.NewGuid().ToString("N")[..8],
      Timezone = ScheduleTimezone,
    };
    schedule.Windows.Add(new ScheduleWindow
    {
      Kind = ScheduleWindowKind.ScheduleWindowDate,
      Date = DateOnly.FromDateTime(DateTime.UtcNow).ToString("yyyy-MM-dd"),
      StartSecond = 0,
      EndSecond = 86400,
    });
    Assert.True((await fixture.Cfg.UpsertRecordingSchedule(schedule, TestServerCallContext.Default)).Success);
    Assert.True((await fixture.Cfg.SetCameraSchedules(new SetCameraSchedulesRequest
    {
      CameraId = cameraId,
      ScheduleIds = { scheduleId },
    }, TestServerCallContext.Default)).Success);

    // An open window wins over every profile and override; the unused base stream reports neither.
    var device = await GetCameraSetupAsync(fixture, cameraId);
    Assert.True(device.ScheduleActive);
    var stream = Assert.Single(device.Streams);
    Assert.Null(stream.RecordingProfile);
    Assert.Null(stream.OverrideProfile);
    Assert.True(stream.Recordable);
    Assert.Equal(RecordingMode.RecordingContinuous, stream.EffectiveRecordingMode);
    Assert.Equal(60u, stream.EffectiveSegmentSeconds);
    Assert.Equal(device.AssignmentRevision, stream.RecordingDecisionVersion.AssignmentRevision);
    Assert.True(stream.RecordingDecisionVersion.Generation > 0);
    var scheduleActiveVersion = stream.RecordingDecisionVersion.Clone();

    // A manual override is still reported beside an open window.
    Assert.True((await fixture.Cfg.SetStreamOverride(new SetStreamOverrideRequest
    {
      CameraId = cameraId,
      StreamName = StreamName,
      ProfileId = presetId.ToString(),
    }, TestServerCallContext.Default)).Success);
    device = await GetCameraSetupAsync(fixture, cameraId);
    Assert.True(device.ScheduleActive);
    stream = Assert.Single(device.Streams);
    Assert.Equal(RecordingMode.RecordingPrealarm, stream.OverrideProfile?.Mode);
    Assert.Equal(RecordingMode.RecordingContinuous, stream.EffectiveRecordingMode);
    Assert.True(stream.RecordingDecisionVersion.RuntimeCounter
      > scheduleActiveVersion.RuntimeCounter);
    var afterManualOverride = stream.RecordingDecisionVersion.Clone();

    // The alarm lease never displaces a manual override.
    var until = DateTime.UtcNow.AddMinutes(5);
    var blocked = await fixture.Cfg.ActivateAlarmOverride(
      new ActivateAlarmOverrideRequest { CameraId = cameraId, Until = Timestamp.FromDateTime(until) },
      TestServerCallContext.Default);
    Assert.False(blocked.Activated);
    Assert.DoesNotContain(
      (await fixture.Cfg.GetActiveAlarmOverrides(new Empty(), TestServerCallContext.Default)).Overrides,
      o => o.CameraId == cameraId);

    // With the manual override cleared (base off) the alarm lease starts and is reported as the
    // built-in continuous override for legacy consumers.
    Assert.True((await fixture.Cfg.ClearStreamOverride(new ClearStreamOverrideRequest
    {
      CameraId = cameraId,
      StreamName = StreamName,
    }, TestServerCallContext.Default)).Success);
    var started = await fixture.Cfg.ActivateAlarmOverride(
      new ActivateAlarmOverrideRequest { CameraId = cameraId, Until = Timestamp.FromDateTime(until) },
      TestServerCallContext.Default);
    Assert.True(started.Activated);
    device = await GetCameraSetupAsync(fixture, cameraId);
    Assert.True(device.ScheduleActive);
    stream = Assert.Single(device.Streams);
    Assert.Equal(RecordingMode.RecordingContinuous, stream.OverrideProfile?.Mode);
    Assert.True(stream.RecordingDecisionVersion.RuntimeCounter
      > afterManualOverride.RuntimeCounter);
    var afterAlarmLease = stream.RecordingDecisionVersion.Clone();
    var active = await fixture.Cfg.GetActiveAlarmOverrides(new Empty(), TestServerCallContext.Default);
    var lease = Assert.Single(active.Overrides, o => o.CameraId == cameraId);
    Assert.Equal(cameraId, lease.CameraId);
    Assert.Equal(StreamName, lease.StreamName);
    Assert.True((lease.Until.ToDateTime() - until).Duration() < TimeSpan.FromMilliseconds(1));

    // Closing the window leaves the alarm lease in force. Removing the assignment announces a
    // runtime change, which advances the decision version before consumers re-read it.
    Assert.True((await fixture.Cfg.SetCameraSchedules(new SetCameraSchedulesRequest
    {
      CameraId = cameraId,
    }, TestServerCallContext.Default)).Success);
    device = await GetCameraSetupAsync(fixture, cameraId);
    Assert.False(device.ScheduleActive);
    stream = Assert.Single(device.Streams);
    Assert.Equal(RecordingMode.RecordingContinuous, stream.OverrideProfile?.Mode);
    Assert.Equal(RecordingMode.RecordingContinuous, stream.EffectiveRecordingMode);
    Assert.Equal(60u, stream.EffectiveSegmentSeconds);
    Assert.True(stream.RecordingDecisionVersion.RuntimeCounter
      > afterAlarmLease.RuntimeCounter);

    // recordable=false is excluded ahead of the alarm lease.
    var unrecordableCamera = await CreateCameraAsync(fixture);
    await AddStreamAsync(fixture, unrecordableCamera, recordable: false);
    var ignored = await fixture.Cfg.ActivateAlarmOverride(
      new ActivateAlarmOverrideRequest { CameraId = unrecordableCamera, Until = Timestamp.FromDateTime(until) },
      TestServerCallContext.Default);
    Assert.False(ignored.Activated);
    device = await GetCameraSetupAsync(fixture, unrecordableCamera);
    stream = Assert.Single(device.Streams);
    Assert.False(stream.Recordable);
    Assert.Null(stream.OverrideProfile);
    Assert.Equal(RecordingMode.RecordingOff, stream.EffectiveRecordingMode);
    Assert.Equal(0u, stream.EffectiveSegmentSeconds);
  }

  [Fact]
  public async Task OneCameraCombinesOffManualPrealarmAndContinuousStreamsUnderAnAlarm()
  {
    var f = await OpenAsync();
    if (f is null)
      return;
    await using var fixture = f;

    var offProfile = Guid.NewGuid();
    Assert.True((await fixture.Cfg.UpsertRecordingProfile(
      UserProfile(id: offProfile.ToString(), name: "off-" + Guid.NewGuid().ToString("N")[..8],
        mode: RecordingMode.RecordingOff, segmentSeconds: 1),
      TestServerCallContext.Default)).Success);
    var manualProfile = Guid.NewGuid();
    Assert.True((await fixture.Cfg.UpsertRecordingProfile(
      UserProfile(id: manualProfile.ToString(), name: "manual-" + Guid.NewGuid().ToString("N")[..8],
        mode: RecordingMode.RecordingPrealarm, segmentSeconds: 15, isOverridePreset: true),
      TestServerCallContext.Default)).Success);
    var prealarmProfile = Guid.NewGuid();
    Assert.True((await fixture.Cfg.UpsertRecordingProfile(
      UserProfile(id: prealarmProfile.ToString(), name: "prealarm-" + Guid.NewGuid().ToString("N")[..8],
        mode: RecordingMode.RecordingPrealarm, segmentSeconds: 20),
      TestServerCallContext.Default)).Success);
    var continuousProfile = Guid.NewGuid();
    Assert.True((await fixture.Cfg.UpsertRecordingProfile(
      UserProfile(id: continuousProfile.ToString(), name: "continuous-" + Guid.NewGuid().ToString("N")[..8],
        mode: RecordingMode.RecordingContinuous, segmentSeconds: 60),
      TestServerCallContext.Default)).Success);

    var cameraId = await CreateCameraAsync(fixture);
    const string offStream = "off";
    const string manualStream = "manual";
    const string prealarmStream = "prealarm";
    const string continuousStream = "continuous";
    await AddStreamAsync(fixture, cameraId, offStream, offProfile);
    await AddStreamAsync(fixture, cameraId, manualStream, offProfile);
    await AddStreamAsync(fixture, cameraId, prealarmStream, prealarmProfile);
    await AddStreamAsync(fixture, cameraId, continuousStream, continuousProfile);
    Assert.True((await fixture.Cfg.SetStreamOverride(new SetStreamOverrideRequest
    {
      CameraId = cameraId,
      StreamName = manualStream,
      ProfileId = manualProfile.ToString(),
    }, TestServerCallContext.Default)).Success);

    static Dictionary<string, CameraStream> ByName(CameraSetup setup) =>
      setup.Streams.ToDictionary(stream => stream.StreamName, StringComparer.Ordinal);

    // Before the alarm: off is off, the manual override and the prealarm base keep their
    // prealarm modes with their own segment lengths, and continuous stays continuous.
    var before = ByName(await GetCameraSetupAsync(fixture, cameraId));
    Assert.Equal(RecordingMode.RecordingOff, before[offStream].EffectiveRecordingMode);
    Assert.Equal(0u, before[offStream].EffectiveSegmentSeconds);
    Assert.Equal(RecordingMode.RecordingPrealarm, before[manualStream].EffectiveRecordingMode);
    Assert.Equal((uint)15, before[manualStream].EffectiveSegmentSeconds);
    Assert.Equal(RecordingMode.RecordingPrealarm, before[prealarmStream].EffectiveRecordingMode);
    Assert.Equal((uint)20, before[prealarmStream].EffectiveSegmentSeconds);
    Assert.Equal(RecordingMode.RecordingContinuous, before[continuousStream].EffectiveRecordingMode);
    Assert.Equal((uint)60, before[continuousStream].EffectiveSegmentSeconds);

    var until = DateTime.UtcNow.AddMinutes(5);
    var started = await fixture.Cfg.ActivateAlarmOverride(
      new ActivateAlarmOverrideRequest { CameraId = cameraId, Until = Timestamp.FromDateTime(until) },
      TestServerCallContext.Default);
    Assert.True(started.Activated);

    // Only the off stream is eligible for the alarm lease; the manual override, the prealarm base
    // and the continuous base are left alone.
    var active = await fixture.Cfg.GetActiveAlarmOverrides(new Empty(), TestServerCallContext.Default);
    var lease = Assert.Single(active.Overrides, entry => entry.CameraId == cameraId);
    Assert.Equal(offStream, lease.StreamName);
    Assert.Equal(1L, await ScalarLongForCameraAsync(fixture, """
      SELECT count(*) FROM camera_stream
      WHERE camera_id = $1::uuid AND alarm_override_until IS NOT NULL;
      """, cameraId));

    var during = ByName(await GetCameraSetupAsync(fixture, cameraId));
    Assert.Equal(RecordingMode.RecordingContinuous, during[offStream].EffectiveRecordingMode);
    Assert.Equal((uint)60, during[offStream].EffectiveSegmentSeconds);
    Assert.Equal("00000000-0000-0000-0000-000000000001", during[offStream].OverrideProfile?.Id);
    Assert.Equal(RecordingMode.RecordingPrealarm, during[manualStream].EffectiveRecordingMode);
    Assert.Equal((uint)15, during[manualStream].EffectiveSegmentSeconds);
    Assert.Equal(manualProfile.ToString(), during[manualStream].OverrideProfile?.Id);
    Assert.Equal(RecordingMode.RecordingPrealarm, during[prealarmStream].EffectiveRecordingMode);
    Assert.Equal((uint)20, during[prealarmStream].EffectiveSegmentSeconds);
    Assert.Null(during[prealarmStream].OverrideProfile);
    Assert.Equal(RecordingMode.RecordingContinuous, during[continuousStream].EffectiveRecordingMode);
    Assert.Equal((uint)60, during[continuousStream].EffectiveSegmentSeconds);
    Assert.Null(during[continuousStream].OverrideProfile);

    // Expiry returns only the off stream to off.
    await using (var due = fixture.Source.CreateCommand("""
      UPDATE camera_stream SET alarm_override_until = now() - interval '1 second'
      WHERE camera_id = $1::uuid AND stream_name = $2;
      """))
    {
      due.Parameters.AddWithValue(cameraId);
      due.Parameters.AddWithValue(offStream);
      await due.ExecuteNonQueryAsync();
    }
    var expired = await fixture.Cfg.ExpireAlarmOverrides(new Empty(), TestServerCallContext.Default);
    Assert.Contains(expired.Expired, entry => entry.CameraId == cameraId && entry.StreamName == offStream);
    var after = ByName(await GetCameraSetupAsync(fixture, cameraId));
    Assert.Equal(RecordingMode.RecordingOff, after[offStream].EffectiveRecordingMode);
    Assert.Equal(0u, after[offStream].EffectiveSegmentSeconds);
    Assert.Null(after[offStream].OverrideProfile);
    Assert.Equal(RecordingMode.RecordingPrealarm, after[manualStream].EffectiveRecordingMode);
    Assert.Equal((uint)15, after[manualStream].EffectiveSegmentSeconds);
    Assert.Equal(RecordingMode.RecordingPrealarm, after[prealarmStream].EffectiveRecordingMode);
    Assert.Equal((uint)20, after[prealarmStream].EffectiveSegmentSeconds);
    Assert.Equal(RecordingMode.RecordingContinuous, after[continuousStream].EffectiveRecordingMode);
    Assert.Equal((uint)60, after[continuousStream].EffectiveSegmentSeconds);
  }

  [Fact]
  public async Task ConcurrentExtensionAndExpiryNeverLeaveTheRenewedLeaseCleared()
  {
    var f = await OpenAsync();
    if (f is null)
      return;
    await using var fixture = f;

    var cameraId = await CreateCameraAsync(fixture);
    await AddStreamAsync(fixture, cameraId);
    const int races = 10;
    var future = DateTime.UtcNow.AddMinutes(5);

    for (var attempt = 0; attempt < races; attempt++)
    {
      // Start each race with a lease whose deadline has just elapsed.
      await using (var clearPending = fixture.Source.CreateCommand(
        "DELETE FROM alarm_override_expiry_pending WHERE camera_id = $1::uuid;"))
      {
        clearPending.Parameters.AddWithValue(cameraId);
        await clearPending.ExecuteNonQueryAsync();
      }
      await using (var due = fixture.Source.CreateCommand("""
        UPDATE camera_stream
        SET override_profile_id = NULL,
            alarm_override_until = now() - interval '1 second'
        WHERE camera_id = $1::uuid AND stream_name = $2;
        """))
      {
        due.Parameters.AddWithValue(cameraId);
        due.Parameters.AddWithValue(StreamName);
        await due.ExecuteNonQueryAsync();
      }

      // The alarm extension and the expiry sweep race on the same row. Either the sweep's
      // compare-and-swap sees the renewed deadline and skips the row, or the sweep clears first
      // and the activation installs a fresh future lease; in neither order is the renewed lease
      // left cleared.
      var extension = fixture.Cfg.ActivateAlarmOverride(
        new ActivateAlarmOverrideRequest
        {
          CameraId = cameraId,
          StreamName = StreamName,
          Until = Timestamp.FromDateTime(future),
        },
        TestServerCallContext.Default);
      var expiry = fixture.Cfg.ExpireAlarmOverrides(new Empty(), TestServerCallContext.Default);
      await Task.WhenAll(extension, expiry);

      var device = await GetCameraSetupAsync(fixture, cameraId);
      var stream = Assert.Single(device.Streams);
      Assert.Equal(RecordingMode.RecordingContinuous, stream.EffectiveRecordingMode);
      Assert.Equal(1L, await ScalarLongForCameraAsync(fixture, """
        SELECT count(*) FROM camera_stream
        WHERE camera_id = $1::uuid AND stream_name = 'main' AND alarm_override_until > now();
        """, cameraId));
    }

    await using (var cleanupPending = fixture.Source.CreateCommand(
      "DELETE FROM alarm_override_expiry_pending WHERE camera_id = $1::uuid;"))
    {
      cleanupPending.Parameters.AddWithValue(cameraId);
      await cleanupPending.ExecuteNonQueryAsync();
    }
    await using (var cleanupLease = fixture.Source.CreateCommand(
      "UPDATE camera_stream SET alarm_override_until = NULL WHERE camera_id = $1::uuid;"))
    {
      cleanupLease.Parameters.AddWithValue(cameraId);
      await cleanupLease.ExecuteNonQueryAsync();
    }
  }

  [Fact]
  public async Task AlarmActivationRejectsStaleFactRevisionsAndExpiredDeadlines()
  {
    var f = await OpenAsync();
    if (f is null)
      return;
    await using var fixture = f;

    var cameraId = await CreateCameraAsync(fixture);
    await AddStreamAsync(fixture, cameraId);
    var future = Timestamp.FromDateTime(DateTime.UtcNow.AddMinutes(5));

    // An already expired fact never installs a lease.
    var expired = await fixture.Cfg.ActivateAlarmOverride(
      new ActivateAlarmOverrideRequest
      {
        CameraId = cameraId,
        Until = Timestamp.FromDateTime(DateTime.UtcNow.AddMinutes(-1)),
      },
      TestServerCallContext.Default);
    Assert.False(expired.Activated);

    // A fact captured under another assignment revision is refused.
    var wrongAssignment = await fixture.Cfg.ActivateAlarmOverride(
      new ActivateAlarmOverrideRequest
      {
        CameraId = cameraId,
        Until = future,
        ExpectedAssignmentRevision = 999,
      },
      TestServerCallContext.Default);
    Assert.False(wrongAssignment.Activated);

    // Manual override changes advance override_revision; an old fact carrying the previous one
    // must not set a lease after a manual clear.
    const string stream = "main";
    var overrideRevisionsBefore = await ScalarLongAsync(fixture,
      "SELECT override_revision FROM camera_stream WHERE camera_id = $1::uuid AND stream_name = $2;",
      cameraId, stream);
    var presetId = Guid.NewGuid();
    Assert.True((await fixture.Cfg.UpsertRecordingProfile(
      UserProfile(id: presetId.ToString(), name: "preset-" + Guid.NewGuid().ToString("N")[..8],
        mode: RecordingMode.RecordingPrealarm, isOverridePreset: true),
      TestServerCallContext.Default)).Success);
    Assert.True((await fixture.Cfg.SetStreamOverride(new SetStreamOverrideRequest
    {
      CameraId = cameraId,
      StreamName = stream,
      ProfileId = presetId.ToString(),
    }, TestServerCallContext.Default)).Success);
    Assert.True((await fixture.Cfg.ClearStreamOverride(new ClearStreamOverrideRequest
    {
      CameraId = cameraId,
      StreamName = stream,
    }, TestServerCallContext.Default)).Success);
    var overrideRevisionAfter = await ScalarLongAsync(fixture,
      "SELECT override_revision FROM camera_stream WHERE camera_id = $1::uuid AND stream_name = $2;",
      cameraId, stream);
    Assert.True(overrideRevisionAfter > overrideRevisionsBefore);

    var staleFact = await fixture.Cfg.ActivateAlarmOverride(
      new ActivateAlarmOverrideRequest
      {
        CameraId = cameraId,
        StreamName = stream,
        Until = future,
        ExpectedOverrideRevisions = { [stream] = (ulong)overrideRevisionsBefore },
      },
      TestServerCallContext.Default);
    Assert.False(staleFact.Activated);

    var currentFact = await fixture.Cfg.ActivateAlarmOverride(
      new ActivateAlarmOverrideRequest
      {
        CameraId = cameraId,
        StreamName = stream,
        Until = future,
        ExpectedOverrideRevisions = { [stream] = (ulong)overrideRevisionAfter },
      },
      TestServerCallContext.Default);
    Assert.True(currentFact.Activated);
  }

  [Fact]
  public async Task RuntimeRpcPublishesGroupedRuntimeEventsAndReportsFailure()
  {
    var f = await OpenAsync();
    if (f is null)
      return;
    await using var fixture = f;

    var cameraA = await CreateCameraAsync(fixture, ServerA);
    var cameraB = await CreateCameraAsync(fixture, ServerB);
    fixture.ClearEvents();

    var ok = await fixture.Cfg.NotifyCameraRuntimeChanged(
      new NotifyCameraRuntimeChangedRequest { CameraIds = { cameraA, cameraB } },
      TestServerCallContext.Default);
    Assert.True(ok.Success);
    Assert.Empty(fixture.DeviceNotifier.Published);
    Assert.Equal(2, fixture.RuntimeNotifier.Published.Count);
    Assert.Equal(1, fixture.RuntimeNotifier.VersionWrites);
    Assert.Contains(fixture.RuntimeNotifier.Published, p => p.ServerId == ServerA && p.CameraIds.SequenceEqual([cameraA]));
    Assert.Contains(fixture.RuntimeNotifier.Published, p => p.ServerId == ServerB && p.CameraIds.SequenceEqual([cameraB]));

    fixture.ClearEvents();
    fixture.RuntimeNotifier.FailPublish = true;
    var runtimeOk = await fixture.RuntimeNotifier.NotifyCamerasAsync([cameraA], default);
    Assert.False(runtimeOk);

    var failed = await fixture.Cfg.NotifyCameraRuntimeChanged(
      new NotifyCameraRuntimeChangedRequest { CameraIds = { cameraA } },
      TestServerCallContext.Default);
    Assert.False(failed.Success);
  }

  [Fact]
  public async Task ScheduleAssignmentPublishesBothEventsAndEditingASchedulePublishesOnlyRuntime()
  {
    var f = await OpenAsync();
    if (f is null)
      return;
    await using var fixture = f;

    var cameraId = await CreateCameraAsync(fixture);
    await AddStreamAsync(fixture, cameraId);
    var scheduleName = "schedule-" + Guid.NewGuid().ToString("N")[..8];
    var scheduleId = Guid.NewGuid().ToString();
    var created = await fixture.Cfg.UpsertRecordingSchedule(
      WeeklySchedule(scheduleId, scheduleName), TestServerCallContext.Default);
    Assert.True(created.Success);

    fixture.ClearEvents();
    var setSchedules = await fixture.Cfg.SetCameraSchedules(new SetCameraSchedulesRequest
    {
      CameraId = cameraId,
      ScheduleIds = { scheduleId },
    }, TestServerCallContext.Default);
    Assert.True(setSchedules.Success);

    AssertSingleCameraEvent(fixture, cameraId, ServerA);
    var runtime = Assert.Single(fixture.RuntimeNotifier.Published);
    Assert.Equal(ServerA, runtime.ServerId);
    Assert.Equal([cameraId], runtime.CameraIds);

    fixture.ClearEvents();
    var edited = await fixture.Cfg.UpsertRecordingSchedule(
      WeeklySchedule(scheduleId, scheduleName, includeWindow: false), TestServerCallContext.Default);
    Assert.True(edited.Success);
    Assert.Empty(fixture.DeviceNotifier.Published);
    var editedRuntime = Assert.Single(fixture.RuntimeNotifier.Published);
    Assert.Equal([cameraId], editedRuntime.CameraIds);

    fixture.ClearEvents();
    var removed = await fixture.Cfg.RemoveRecordingSchedule(
      new RecordingScheduleRequest { Id = scheduleId }, TestServerCallContext.Default);
    Assert.True(removed.Success);
    Assert.Empty(fixture.DeviceNotifier.Published);
    var removedRuntime = Assert.Single(fixture.RuntimeNotifier.Published);
    Assert.Equal([cameraId], removedRuntime.CameraIds);
  }

  [Fact]
  public async Task ScheduleRpcsSurviveAFailedRuntimePublication()
  {
    var f = await OpenAsync();
    if (f is null)
      return;
    await using var fixture = f;

    var cameraId = await CreateCameraAsync(fixture);
    var scheduleId = Guid.NewGuid().ToString();
    var scheduleName = "schedule-" + Guid.NewGuid().ToString("N")[..8];
    var created = await fixture.Cfg.UpsertRecordingSchedule(
      WeeklySchedule(scheduleId, scheduleName), TestServerCallContext.Default);
    Assert.True(created.Success);

    fixture.ClearEvents();
    fixture.RuntimeNotifier.FailPublish = true;
    var setSchedules = await fixture.Cfg.SetCameraSchedules(new SetCameraSchedulesRequest
    {
      CameraId = cameraId,
      ScheduleIds = { scheduleId },
    }, TestServerCallContext.Default);
    Assert.True(setSchedules.Success);
    Assert.Equal(1, fixture.RuntimeNotifier.Attempts);

    fixture.ClearEvents();
    var edited = await fixture.Cfg.UpsertRecordingSchedule(
      WeeklySchedule(scheduleId, scheduleName, includeWindow: false), TestServerCallContext.Default);
    Assert.True(edited.Success);
    Assert.Equal(1, fixture.RuntimeNotifier.Attempts);

    fixture.ClearEvents();
    var removed = await fixture.Cfg.RemoveRecordingSchedule(
      new RecordingScheduleRequest { Id = scheduleId }, TestServerCallContext.Default);
    Assert.True(removed.Success);
    Assert.Equal(1, fixture.RuntimeNotifier.Attempts);
  }

  [Fact]
  public async Task EditingARecordingProfileAnnouncesItsBaseAndOverrideCamerasOnce()
  {
    var f = await OpenAsync();
    if (f is null)
      return;
    await using var fixture = f;

    var profileName = "profile-" + Guid.NewGuid().ToString("N")[..8];
    var profile = UserProfile(name: profileName, segmentSeconds: 60);
    var created = await fixture.Cfg.UpsertRecordingProfile(profile, TestServerCallContext.Default);
    Assert.True(created.Success);
    Assert.Empty(fixture.DeviceNotifier.Published);

    // A new explicit id is known to the test; pick it up through the listed profiles.
    var stored = (await fixture.Cfg.ListRecordingProfiles(
      new ListRecordingProfilesRequest(), TestServerCallContext.Default))
      .Profiles.Single(p => p.Name == profileName);
    var profileId = Guid.Parse(stored.Id);

    var baseCamera = await CreateCameraAsync(fixture);
    var overrideCamera = await CreateCameraAsync(fixture);
    var otherCamera = await CreateCameraAsync(fixture);
    await AddStreamAsync(fixture, baseCamera, recordingProfileId: profileId);
    await AddStreamAsync(fixture, overrideCamera, overrideProfileId: profileId);
    await AddStreamAsync(fixture, otherCamera, recordingProfileId: Guid.Parse("00000000-0000-0000-0000-000000000003"));

    fixture.ClearEvents();
    var unchanged = await fixture.Cfg.UpsertRecordingProfile(
      stored, TestServerCallContext.Default);
    Assert.True(unchanged.Success);
    Assert.Empty(fixture.DeviceNotifier.Published);

    fixture.ClearEvents();
    var edited = stored.Clone();
    edited.SegmentSeconds = 120;
    var changed = await fixture.Cfg.UpsertRecordingProfile(edited, TestServerCallContext.Default);
    Assert.True(changed.Success);

    var announced = Assert.Single(fixture.DeviceNotifier.Published);
    Assert.Equal(CameraKind, announced.Kind);
    Assert.Equal(OnvifIntegration, announced.Integration);
    Assert.Equal(
      new[] { baseCamera, overrideCamera }.OrderBy(id => id, StringComparer.Ordinal),
      announced.DeviceIds.OrderBy(id => id, StringComparer.Ordinal));
    Assert.Equal([ServerA], announced.ContainerIds);

    fixture.ClearEvents();
    var removed = await fixture.Cfg.RemoveRecordingProfile(
      new RecordingProfileRequest { Id = stored.Id }, TestServerCallContext.Default);
    Assert.True(removed.Success);

    var removedAnnouncement = Assert.Single(fixture.DeviceNotifier.Published);
    Assert.Equal(
      new[] { baseCamera, overrideCamera }.OrderBy(id => id, StringComparer.Ordinal),
      removedAnnouncement.DeviceIds.OrderBy(id => id, StringComparer.Ordinal));

    // Removing an already-removed profile announces nothing.
    fixture.ClearEvents();
    var again = await fixture.Cfg.RemoveRecordingProfile(
      new RecordingProfileRequest { Id = stored.Id }, TestServerCallContext.Default);
    Assert.False(again.Success);
    Assert.Empty(fixture.DeviceNotifier.Published);
  }

  [Fact]
  public async Task EditingABuiltinRecordingProfileIsRefusedWithoutAnEvent()
  {
    var f = await OpenAsync();
    if (f is null)
      return;
    await using var fixture = f;

    fixture.ClearEvents();
    var builtin = new RecordingProfile
    {
      Id = "00000000-0000-0000-0000-000000000001",
      Name = "Continuous",
      Mode = RecordingMode.RecordingOff,
      SegmentSeconds = 60,
    };
    var result = await fixture.Cfg.UpsertRecordingProfile(builtin, TestServerCallContext.Default);
    Assert.True(result.Success);
    Assert.Empty(fixture.DeviceNotifier.Published);
  }

  [Fact]
  public async Task AFailedNotifierDoesNotRollBackTheCommittedConfiguration()
  {
    var f = await OpenAsync();
    if (f is null)
      return;
    await using var fixture = f;

    var cameraId = await CreateCameraAsync(fixture);
    await AddStreamAsync(fixture, cameraId);
    var profile = UserProfile();
    var created = await fixture.Cfg.UpsertRecordingProfile(profile, TestServerCallContext.Default);
    Assert.True(created.Success);
    var stored = (await fixture.Cfg.ListRecordingProfiles(
      new ListRecordingProfilesRequest(), TestServerCallContext.Default))
      .Profiles.Single(p => p.Name == profile.Name);

    fixture.ClearEvents();
    fixture.DeviceNotifier.FailPublish = true;
    fixture.DeviceNotifier.FailVersion = true;
    var setOverride = await fixture.Cfg.SetStreamOverride(new SetStreamOverrideRequest
    {
      CameraId = cameraId,
      StreamName = StreamName,
      ProfileId = stored.Id,
    }, TestServerCallContext.Default);

    Assert.True(setOverride.Success);
    Assert.Empty(fixture.DeviceNotifier.Published);
    Assert.True(fixture.DeviceNotifier.VersionAttempts > 0);
    Assert.True(fixture.DeviceNotifier.PublishAttempts > 0);

    await using var db = await fixture.DbFactory.CreateDbContextAsync();
    var stream = await db.CameraStreams.SingleAsync(
      cs => cs.CameraId == cameraId && cs.StreamName == StreamName);
    Assert.Equal(Guid.Parse(stored.Id), stream.OverrideProfileId);
  }

  [Fact]
  public async Task DedicatedCameraTableWritesMoveConfigRevisionForThePeriodicResync()
  {
    var f = await OpenAsync();
    if (f is null)
      return;
    await using var fixture = f;

    var cameraId = await CreateCameraAsync(fixture);
    var otherCamera = await CreateCameraAsync(fixture);
    await AddStreamAsync(fixture, cameraId);
    var revision = await RevisionAsync(fixture, cameraId);

    var profile = UserProfile();
    Assert.True((await fixture.Cfg.UpsertRecordingProfile(
      profile, TestServerCallContext.Default)).Success);
    var storedProfile = (await fixture.Cfg.ListRecordingProfiles(
      new ListRecordingProfilesRequest(), TestServerCallContext.Default))
      .Profiles.Single(p => p.Name == profile.Name);
    Assert.Equal(revision, await RevisionAsync(fixture, cameraId));

    Assert.True((await fixture.Cfg.SetStreamOverride(new SetStreamOverrideRequest
    {
      CameraId = cameraId,
      StreamName = StreamName,
      ProfileId = storedProfile.Id,
    }, TestServerCallContext.Default)).Success);
    Assert.Equal(++revision, await RevisionAsync(fixture, cameraId));

    Assert.True((await fixture.Cfg.ClearStreamOverride(new ClearStreamOverrideRequest
    {
      CameraId = cameraId,
      StreamName = StreamName,
    }, TestServerCallContext.Default)).Success);
    Assert.Equal(++revision, await RevisionAsync(fixture, cameraId));

    Assert.True((await fixture.Cfg.SetStreamRecordingProfile(new SetStreamRecordingProfileRequest
    {
      CameraId = cameraId,
      StreamName = StreamName,
      ProfileId = storedProfile.Id,
    }, TestServerCallContext.Default)).Success);
    Assert.Equal(++revision, await RevisionAsync(fixture, cameraId));

    Assert.True((await fixture.Cfg.SetCameraContinuousRecording(
      new SetCameraContinuousRecordingRequest { CameraId = cameraId, On = true },
      TestServerCallContext.Default)).Success);
    Assert.Equal(++revision, await RevisionAsync(fixture, cameraId));

    Assert.True((await fixture.Cfg.SubscribeOnvifEvents(
      new OnvifSubscriptionRequest { CameraId = cameraId }, TestServerCallContext.Default)).Success);
    Assert.Equal(++revision, await RevisionAsync(fixture, cameraId));

    Assert.True((await fixture.Cfg.UpsertPtzTrackingPolicy(
      new UpsertPtzTrackingPolicyRequest
      {
        Policy = new PtzTrackingPolicy { CameraId = cameraId, Enabled = true },
      }, TestServerCallContext.Default)).Success);
    Assert.Equal(++revision, await RevisionAsync(fixture, cameraId));

    var scheduleId = Guid.NewGuid().ToString();
    var schedule = WeeklySchedule(scheduleId, "schedule-" + scheduleId[..8]);
    Assert.True((await fixture.Cfg.UpsertRecordingSchedule(
      schedule, TestServerCallContext.Default)).Success);
    Assert.True((await fixture.Cfg.SetCameraSchedules(new SetCameraSchedulesRequest
    {
      CameraId = cameraId,
      ScheduleIds = { scheduleId },
    }, TestServerCallContext.Default)).Success);
    Assert.Equal(++revision, await RevisionAsync(fixture, cameraId));

    schedule.LeadInSeconds = 5;
    Assert.True((await fixture.Cfg.UpsertRecordingSchedule(
      schedule, TestServerCallContext.Default)).Success);
    Assert.Equal(++revision, await RevisionAsync(fixture, cameraId));

    Assert.True((await fixture.Cfg.RemoveRecordingSchedule(
      new RecordingScheduleRequest { Id = scheduleId }, TestServerCallContext.Default)).Success);
    Assert.Equal(++revision, await RevisionAsync(fixture, cameraId));

    var mediaMtxId = Guid.NewGuid().ToString();
    await using (var command = fixture.Source.CreateCommand("""
      INSERT INTO media_mtx_server (id, name, host, server_id)
      VALUES ($1::uuid, $2, 'localhost', $3);
      """))
    {
      command.Parameters.AddWithValue(mediaMtxId);
      command.Parameters.AddWithValue("mtx-" + mediaMtxId[..8]);
      command.Parameters.AddWithValue(ServerA);
      await command.ExecuteNonQueryAsync();
    }
    await using (var command = fixture.Source.CreateCommand(
      "UPDATE camera_setup SET media_mtx_server_id = $2::uuid WHERE camera_id = $1::uuid;"))
    {
      command.Parameters.AddWithValue(cameraId);
      command.Parameters.AddWithValue(mediaMtxId);
      await command.ExecuteNonQueryAsync();
    }

    Assert.True((await fixture.Cfg.UpsertMediaMtxServer(new MediaMtxServer
    {
      Id = mediaMtxId,
      Name = "mtx-" + mediaMtxId[..8],
      Host = "media",
      RtspPort = 8554,
      WebrtcPort = 8889,
      ApiPort = 9997,
    }, TestServerCallContext.Default)).Success);
    Assert.Equal(++revision, await RevisionAsync(fixture, cameraId));

    var otherRevision = await RevisionAsync(fixture, otherCamera);
    Assert.True((await fixture.Cfg.UpsertMediaMtxServer(new MediaMtxServer
    {
      Id = mediaMtxId,
      Name = "mtx-" + mediaMtxId[..8],
      Host = "media-2",
      RtspPort = 8554,
      WebrtcPort = 8889,
      ApiPort = 9997,
    }, TestServerCallContext.Default)).Success);
    Assert.Equal(++revision, await RevisionAsync(fixture, cameraId));
    Assert.Equal(otherRevision, await RevisionAsync(fixture, otherCamera));

    var refusedRemoval = await fixture.Cfg.RemoveMediaMtxServer(
      new MediaMtxServerRequest { Id = mediaMtxId }, TestServerCallContext.Default);
    Assert.False(refusedRemoval.Success);
    Assert.Contains(cameraId, refusedRemoval.Message);
    Assert.Equal(revision, await RevisionAsync(fixture, cameraId));

    // Clear the explicit override first; an unused server can then be removed without touching
    // the camera's revision or announcing anything.
    await using (var clear = fixture.Source.CreateCommand(
      "UPDATE camera_setup SET media_mtx_server_id = NULL WHERE camera_id = $1::uuid;"))
    {
      clear.Parameters.AddWithValue(cameraId);
      await clear.ExecuteNonQueryAsync();
    }
    fixture.ClearEvents();
    Assert.True((await fixture.Cfg.RemoveMediaMtxServer(
      new MediaMtxServerRequest { Id = mediaMtxId }, TestServerCallContext.Default)).Success);
    Assert.Equal(revision, await RevisionAsync(fixture, cameraId));
    Assert.Empty(fixture.DeviceNotifier.Published);
  }

  [Fact]
  public async Task EditingAndRemovingAProfileMovesItsCamerasRevisions()
  {
    var f = await OpenAsync();
    if (f is null)
      return;
    await using var fixture = f;

    var profile = UserProfile();
    Assert.True((await fixture.Cfg.UpsertRecordingProfile(
      profile, TestServerCallContext.Default)).Success);
    var stored = (await fixture.Cfg.ListRecordingProfiles(
      new ListRecordingProfilesRequest(), TestServerCallContext.Default))
      .Profiles.Single(p => p.Name == profile.Name);
    var profileId = Guid.Parse(stored.Id);

    var baseCamera = await CreateCameraAsync(fixture);
    var overrideCamera = await CreateCameraAsync(fixture);
    var otherCamera = await CreateCameraAsync(fixture);
    await AddStreamAsync(fixture, baseCamera, recordingProfileId: profileId);
    await AddStreamAsync(fixture, overrideCamera, overrideProfileId: profileId);
    await AddStreamAsync(fixture, otherCamera, recordingProfileId: Guid.Parse("00000000-0000-0000-0000-000000000003"));

    var baseRevision = await RevisionAsync(fixture, baseCamera);
    var overrideRevision = await RevisionAsync(fixture, overrideCamera);
    var otherRevision = await RevisionAsync(fixture, otherCamera);

    var edited = stored.Clone();
    edited.SegmentSeconds = 120;
    Assert.True((await fixture.Cfg.UpsertRecordingProfile(
      edited, TestServerCallContext.Default)).Success);
    Assert.Equal(baseRevision + 1, await RevisionAsync(fixture, baseCamera));
    Assert.Equal(overrideRevision + 1, await RevisionAsync(fixture, overrideCamera));
    Assert.Equal(otherRevision, await RevisionAsync(fixture, otherCamera));

    Assert.True((await fixture.Cfg.RemoveRecordingProfile(
      new RecordingProfileRequest { Id = stored.Id }, TestServerCallContext.Default)).Success);
    Assert.Equal(baseRevision + 2, await RevisionAsync(fixture, baseCamera));
    Assert.Equal(overrideRevision + 2, await RevisionAsync(fixture, overrideCamera));
    Assert.Equal(otherRevision, await RevisionAsync(fixture, otherCamera));
  }

  [Fact]
  public async Task AnExpiredAlarmOverrideStaysPendingUntilItsExactGenerationIsAcknowledged()
  {
    var f = await OpenAsync();
    if (f is null)
      return;
    await using var fixture = f;
    await ClearAlarmOverrideExpiryAsync(fixture);

    var cameraId = await CreateCameraAsync(fixture);
    await AddStreamAsync(fixture, cameraId);
    var started = await fixture.Cfg.ActivateAlarmOverride(
      new ActivateAlarmOverrideRequest
      {
        CameraId = cameraId,
        Until = Timestamp.FromDateTime(DateTime.UtcNow.AddMinutes(1)),
      },
      TestServerCallContext.Default);
    Assert.True(started.Activated);
    // Move the lease into the past without going through a past-dated activation, which the
    // runtime now refuses so an expired fact cannot install a lease.
    await ForceExpiredOverrideAsync(fixture, cameraId);
    fixture.ClearEvents();

    var firstSweep = await fixture.Cfg.ExpireAlarmOverrides(new Empty(), TestServerCallContext.Default);
    Assert.Contains(firstSweep.Expired, row => row.CameraId == cameraId);
    var firstPending = Assert.Single(firstSweep.Pending, row => row.CameraId == cameraId);
    Assert.True(firstPending.Generation > 0);

    // A restarted VmsSingleton sees no newly expired row, but the durable marker still asks for the
    // announcement with the same generation.
    var secondSweep = await fixture.Cfg.ExpireAlarmOverrides(new Empty(), TestServerCallContext.Default);
    Assert.Empty(secondSweep.Expired);
    var repeatedPending = Assert.Single(secondSweep.Pending, row => row.CameraId == cameraId);
    Assert.Equal(firstPending.Generation, repeatedPending.Generation);

    fixture.RuntimeNotifier.FailPublish = true;
    var failed = await fixture.Cfg.NotifyCameraRuntimeChanged(
      new NotifyCameraRuntimeChangedRequest { CameraIds = { cameraId } },
      TestServerCallContext.Default);
    Assert.False(failed.Success);

    // A second expiry for the same camera advances the generation, so an acknowledgement of the
    // first publication cannot drop the newer pending notification.
    fixture.RuntimeNotifier.FailPublish = false;
    var restarted = await fixture.Cfg.ActivateAlarmOverride(
      new ActivateAlarmOverrideRequest
      {
        CameraId = cameraId,
        Until = Timestamp.FromDateTime(DateTime.UtcNow.AddMinutes(1)),
      },
      TestServerCallContext.Default);
    Assert.True(restarted.Activated);
    await ForceExpiredOverrideAsync(fixture, cameraId);
    var thirdSweep = await fixture.Cfg.ExpireAlarmOverrides(new Empty(), TestServerCallContext.Default);
    var newerPending = Assert.Single(thirdSweep.Pending, row => row.CameraId == cameraId);
    Assert.True(newerPending.Generation > firstPending.Generation);

    var staleAck = await fixture.Cfg.AcknowledgeAlarmOverrideExpiry(
      new AcknowledgeAlarmOverrideExpiryRequest
      {
        Pending =
        {
          new PendingAlarmOverride
          {
            CameraId = cameraId,
            Generation = firstPending.Generation,
          },
        },
      },
      TestServerCallContext.Default);
    Assert.True(staleAck.Success);
    var afterStaleAck = await fixture.Cfg.ExpireAlarmOverrides(new Empty(), TestServerCallContext.Default);
    Assert.Equal(
      newerPending.Generation,
      Assert.Single(afterStaleAck.Pending, row => row.CameraId == cameraId).Generation);

    // The generic runtime notification is not an acknowledgement of the expiry outbox.
    var published = await fixture.Cfg.NotifyCameraRuntimeChanged(
      new NotifyCameraRuntimeChangedRequest { CameraIds = { cameraId } },
      TestServerCallContext.Default);
    Assert.True(published.Success);
    var afterPublish = await fixture.Cfg.ExpireAlarmOverrides(new Empty(), TestServerCallContext.Default);
    Assert.Contains(afterPublish.Pending, row => row.CameraId == cameraId);

    var ack = await fixture.Cfg.AcknowledgeAlarmOverrideExpiry(
      new AcknowledgeAlarmOverrideExpiryRequest
      {
        Pending =
        {
          new PendingAlarmOverride
          {
            CameraId = cameraId,
            Generation = newerPending.Generation,
          },
        },
      },
      TestServerCallContext.Default);
    Assert.True(ack.Success);
    var afterAck = await fixture.Cfg.ExpireAlarmOverrides(new Empty(), TestServerCallContext.Default);
    Assert.Empty(afterAck.Pending);

    // After the acknowledged row is gone, the next expiry must still get a fresh generation so a
    // delayed acknowledgement of the previous cycle cannot delete it (ABA).
    var thirdActivation = await fixture.Cfg.ActivateAlarmOverride(
      new ActivateAlarmOverrideRequest
      {
        CameraId = cameraId,
        Until = Timestamp.FromDateTime(DateTime.UtcNow.AddMinutes(1)),
      },
      TestServerCallContext.Default);
    Assert.True(thirdActivation.Activated);
    await ForceExpiredOverrideAsync(fixture, cameraId);
    var fourthSweep = await fixture.Cfg.ExpireAlarmOverrides(new Empty(), TestServerCallContext.Default);
    var thirdPending = Assert.Single(fourthSweep.Pending, row => row.CameraId == cameraId);
    Assert.True(thirdPending.Generation > newerPending.Generation);

    var delayedAck = await fixture.Cfg.AcknowledgeAlarmOverrideExpiry(
      new AcknowledgeAlarmOverrideExpiryRequest
      {
        Pending =
        {
          new PendingAlarmOverride
          {
            CameraId = cameraId,
            Generation = newerPending.Generation,
          },
        },
      },
      TestServerCallContext.Default);
    Assert.True(delayedAck.Success);
    var afterDelayedAck = await fixture.Cfg.ExpireAlarmOverrides(new Empty(), TestServerCallContext.Default);
    Assert.Equal(
      thirdPending.Generation,
      Assert.Single(afterDelayedAck.Pending, row => row.CameraId == cameraId).Generation);

    var finalAck = await fixture.Cfg.AcknowledgeAlarmOverrideExpiry(
      new AcknowledgeAlarmOverrideExpiryRequest
      {
        Pending =
        {
          new PendingAlarmOverride
          {
            CameraId = cameraId,
            Generation = thirdPending.Generation,
          },
        },
      },
      TestServerCallContext.Default);
    Assert.True(finalAck.Success);
    var finalSweep = await fixture.Cfg.ExpireAlarmOverrides(new Empty(), TestServerCallContext.Default);
    Assert.Empty(finalSweep.Pending);
  }

  [Fact]
  public async Task FirstCameraCreationAssignsStorageAtomicallyWhenAVolumeIsReady()
  {
    var scratchDsn = await CreateScratchDsnAsync();
    if (scratchDsn is null)
      return;
    try
    {
      var opened = await OpenAsync(scratchDsn);
      await using var fixture = opened!;

      var added = await fixture.StorageService.AddStorage(
        new Storage { RootPath = "/data/media_storage", OwnerServerId = ServerA },
        TestServerCallContext.Default);
      Assert.True(added.Success);
      fixture.ClearEvents();

      var cameraId = NewCameraId();
      var result = await fixture.CameraConfig.ConfigureCameraAsync(
        new CameraSetup { CameraId = cameraId, ServerId = ServerA, Name = "camera-1" },
        CancellationToken.None);
      Assert.True(result.Success);

      Assert.False(await HasPendingStorageAssignmentAsync(fixture, cameraId));
      var storageId = await CameraStorageIdAsync(fixture, cameraId);
      Assert.NotNull(storageId);

      // The assignment committed with the creation, so the camera keeps its first revision and is
      // announced once for its node. No MediaMTX server exists: the recording volume alone is the
      // required link.
      Assert.Equal(1, await RevisionAsync(fixture, cameraId));
      AssertSingleCameraEvent(fixture, cameraId, ServerA);
      await using var mtx = fixture.Source.CreateCommand("SELECT count(*) FROM media_mtx_server;");
      Assert.Equal(0L, await mtx.ExecuteScalarAsync());
    }
    finally
    {
      await DropScratchDatabaseAsync(scratchDsn);
    }
  }

  [Fact]
  public async Task CameraWithoutReadyVolumeStaysPendingAndLostSignalConvergesAfterRestart()
  {
    var scratchDsn = await CreateScratchDsnAsync();
    if (scratchDsn is null)
      return;
    try
    {
      var cameraId = NewCameraId();
      var camera = new CameraSetup { CameraId = cameraId, ServerId = ServerA, Name = "camera-1" };

      // First camera on a node with no volume: the camera and its durable default-storage request
      // commit together.
      {
        var opened = await OpenAsync(scratchDsn);
        await using var fixture = opened!;
        var result = await fixture.CameraConfig.ConfigureCameraAsync(camera, CancellationToken.None);
        Assert.True(result.Success);
        Assert.Null(await CameraStorageIdAsync(fixture, cameraId));
        Assert.True(await HasPendingStorageAssignmentAsync(fixture, cameraId));
        Assert.Equal(1, await RevisionAsync(fixture, cameraId));
        AssertSingleCameraEvent(fixture, cameraId, ServerA);
      }

      // Restart in the middle of the assignment: a fresh process still sees the durable request;
      // with no compatible volume it stays pending and no revision moves.
      {
        var opened = await OpenAsync(scratchDsn);
        await using var restarted = opened!;
        restarted.ClearEvents();
        var completed = await restarted.CameraConfig.CompletePendingStorageAssignmentsAsync(
          null, CancellationToken.None);
        Assert.Empty(completed);
        Assert.True(await HasPendingStorageAssignmentAsync(restarted, cameraId));
        Assert.Equal(1, await RevisionAsync(restarted, cameraId));
        Assert.Empty(restarted.DeviceNotifier.Published);
      }

      // The volume arrives while the signal path is broken: the assignment and the revision bump
      // still commit, and a consumer recovers the change from the new revision. Repeating the
      // completion does not assign or bump a second time.
      {
        var opened = await OpenAsync(scratchDsn);
        await using var fixture = opened!;
        fixture.DeviceNotifier.FailPublish = true;
        fixture.DeviceNotifier.FailVersion = true;
        fixture.ClearEvents();

        var added = await fixture.StorageService.AddStorage(
          new Storage { RootPath = "/data/media_storage", OwnerServerId = ServerA },
          TestServerCallContext.Default);
        Assert.True(added.Success);

        Assert.NotNull(await CameraStorageIdAsync(fixture, cameraId));
        Assert.False(await HasPendingStorageAssignmentAsync(fixture, cameraId));
        Assert.Equal(2, await RevisionAsync(fixture, cameraId));
        Assert.Empty(fixture.DeviceNotifier.Published);
        Assert.True(fixture.DeviceNotifier.PublishAttempts > 0);
        Assert.True(fixture.DeviceNotifier.VersionAttempts > 0);

        fixture.ClearEvents();
        var repeated = await fixture.CameraConfig.CompletePendingStorageAssignmentsAsync(
          null, CancellationToken.None);
        Assert.Empty(repeated);
        Assert.Equal(2, await RevisionAsync(fixture, cameraId));
        Assert.Empty(fixture.DeviceNotifier.Published);
      }
    }
    finally
    {
      await DropScratchDatabaseAsync(scratchDsn);
    }
  }

  private static async Task<bool> HasPendingStorageAssignmentAsync(Fixture fixture, string cameraId)
  {
    await using var command = fixture.Source.CreateCommand(
      "SELECT EXISTS (SELECT 1 FROM camera_storage_assignment_pending WHERE camera_id = $1::uuid);");
    command.Parameters.AddWithValue(cameraId);
    return (bool)(await command.ExecuteScalarAsync() ?? false);
  }

  private static async Task<string?> CameraStorageIdAsync(Fixture fixture, string cameraId)
  {
    await using var command = fixture.Source.CreateCommand(
      "SELECT storage_id::text FROM camera_storage WHERE camera_id = $1::uuid ORDER BY priority LIMIT 1;");
    command.Parameters.AddWithValue(cameraId);
    var value = await command.ExecuteScalarAsync();
    return value is null or DBNull ? null : (string)value;
  }

  private static async Task<string?> CreateScratchDsnAsync()
  {
    if (string.IsNullOrWhiteSpace(Dsn))
      return null;

    var builder = new NpgsqlConnectionStringBuilder(Dsn);
    var database = "ta_cfg_47d_" + Guid.NewGuid().ToString("N");
    await using (var connection = new NpgsqlConnection(WithDatabase(builder, "postgres")))
    {
      await connection.OpenAsync();
      await using var command = new NpgsqlCommand($"CREATE DATABASE \"{database}\";", connection);
      await command.ExecuteNonQueryAsync();
    }
    return WithDatabase(builder, database);
  }

  private static async Task DropScratchDatabaseAsync(string dsn)
  {
    var builder = new NpgsqlConnectionStringBuilder(dsn);
    var database = builder.Database;
    await using var connection = new NpgsqlConnection(WithDatabase(builder, "postgres"));
    await connection.OpenAsync();
    await using var command = new NpgsqlCommand(
      $"DROP DATABASE IF EXISTS \"{database}\" WITH (FORCE);", connection);
    await command.ExecuteNonQueryAsync();
  }

  private static string WithDatabase(NpgsqlConnectionStringBuilder builder, string database) =>
    new NpgsqlConnectionStringBuilder(builder.ConnectionString)
    {
      Database = database,
      Pooling = false,
    }.ConnectionString;

  [Fact]
  public async Task MediaMtxDefaultAndServerChangesAffectOnlyEffectiveCamerasWithAddressedEvents()
  {
    var f = await OpenAsync();
    if (f is null)
      return;
    await using var fixture = f;

    var nodeA = "mtx-node-a-" + Guid.NewGuid().ToString("N")[..10];
    var nodeB = "mtx-node-b-" + Guid.NewGuid().ToString("N")[..10];
    await EnsureServerAsync(fixture.Source, nodeA);
    await EnsureServerAsync(fixture.Source, nodeB);
    var server1 = Guid.NewGuid().ToString();
    var server2 = Guid.NewGuid().ToString();
    await using (var cmd = fixture.Source.CreateCommand("""
      INSERT INTO media_mtx_server (id, name, host, server_id)
      VALUES ($1::uuid, $2, 'one.example', $3);
      """))
    {
      cmd.Parameters.AddWithValue(server1);
      cmd.Parameters.AddWithValue("one-" + server1[..8]);
      cmd.Parameters.AddWithValue(nodeA);
      await cmd.ExecuteNonQueryAsync();
    }
    await using (var cmd = fixture.Source.CreateCommand("""
      INSERT INTO media_mtx_server (id, name, host, server_id)
      VALUES ($1::uuid, $2, 'two.example', NULL);
      """))
    {
      cmd.Parameters.AddWithValue(server2);
      cmd.Parameters.AddWithValue("two-" + server2[..8]);
      await cmd.ExecuteNonQueryAsync();
    }

    var inheritA = await CreateCameraAsync(fixture, nodeA);
    var overrideA = await CreateCameraAsync(fixture, nodeA);
    var inheritB = await CreateCameraAsync(fixture, nodeB);
    var explicitB = await CreateCameraAsync(fixture, nodeB);
    await SetExplicitMediaMtxAsync(fixture, overrideA, server2);
    await SetExplicitMediaMtxAsync(fixture, explicitB, server2);
    var revInheritA = await RevisionAsync(fixture, inheritA);
    var revOverrideA = await RevisionAsync(fixture, overrideA);
    var revInheritB = await RevisionAsync(fixture, inheritB);
    var revExplicitB = await RevisionAsync(fixture, explicitB);
    var genA = await GenerationAsync(fixture, nodeA);
    var genB = await GenerationAsync(fixture, nodeB);

    // Node default change: only the inheriting camera on that node changes; an independent
    // override and other nodes stay untouched.
    fixture.ClearEvents();
    Assert.True((await fixture.Cfg.SetNodeMediaMtxServer(new SetNodeMediaMtxServerRequest
    {
      ServerId = nodeA, MediaMtxServerId = server1,
    }, TestServerCallContext.Default)).Success);
    Assert.Equal(revInheritA + 1, await RevisionAsync(fixture, inheritA));
    Assert.Equal(revOverrideA, await RevisionAsync(fixture, overrideA));
    Assert.Equal(revInheritB, await RevisionAsync(fixture, inheritB));
    Assert.Equal(revExplicitB, await RevisionAsync(fixture, explicitB));
    Assert.Single(fixture.DeviceNotifier.Published);
    Assert.Contains(inheritA, fixture.DeviceNotifier.Published[0].DeviceIds);
    Assert.DoesNotContain(overrideA, fixture.DeviceNotifier.Published[0].DeviceIds);
    Assert.True(await GenerationAsync(fixture, nodeA) > genA);
    Assert.Equal(genB, await GenerationAsync(fixture, nodeB));
    Assert.Equal(1, fixture.DeviceNotifier.VersionWrites);

    fixture.ClearEvents();
    var resolvedInherit = await fixture.Cfg.GetCameraMediaMtxServer(
      new SourceRequest { SourceId = inheritA }, TestServerCallContext.Default);
    var resolvedOverride = await fixture.Cfg.GetCameraMediaMtxServer(
      new SourceRequest { SourceId = overrideA }, TestServerCallContext.Default);
    Assert.Equal(server1, resolvedInherit.Server.Id);
    Assert.Equal(server2, resolvedOverride.Server.Id);
    Assert.Empty(fixture.DeviceNotifier.Published);

    // Moving the default to the shared server affects the inheriting camera again; the camera
    // with an independent override is still not re-announced.
    Assert.True((await fixture.Cfg.SetNodeMediaMtxServer(new SetNodeMediaMtxServerRequest
    {
      ServerId = nodeA, MediaMtxServerId = server2,
    }, TestServerCallContext.Default)).Success);
    Assert.Equal(revInheritA + 2, await RevisionAsync(fixture, inheritA));
    Assert.Equal(revOverrideA, await RevisionAsync(fixture, overrideA));
    Assert.Single(fixture.DeviceNotifier.Published);
    Assert.Contains(inheritA, fixture.DeviceNotifier.Published[0].DeviceIds);

    // Changing the server's address/credentials moves every effective consumer: explicit
    // overrides and cameras inheriting a node default that names it.
    fixture.ClearEvents();
    Assert.True((await fixture.Cfg.UpsertMediaMtxServer(new MediaMtxServer
    {
      Id = server2, Name = "two-" + server2[..8], Host = "two-new.example",
      RtspPort = 8554, WebrtcPort = 8889, ApiPort = 9997,
    }, TestServerCallContext.Default)).Success);
    Assert.Equal(revInheritA + 3, await RevisionAsync(fixture, inheritA));
    Assert.Equal(revOverrideA + 1, await RevisionAsync(fixture, overrideA));
    Assert.Equal(revInheritB, await RevisionAsync(fixture, inheritB));
    Assert.Equal(revExplicitB + 1, await RevisionAsync(fixture, explicitB));
    var affectedIds = fixture.DeviceNotifier.Published.SelectMany(p => p.DeviceIds).ToList();
    Assert.Contains(inheritA, affectedIds);
    Assert.Contains(overrideA, affectedIds);
    Assert.Contains(explicitB, affectedIds);
    Assert.DoesNotContain(inheritB, affectedIds);
    Assert.Contains(fixture.DeviceNotifier.Published, p => p.ContainerIds.SequenceEqual([nodeA]));
    Assert.Contains(fixture.DeviceNotifier.Published, p => p.ContainerIds.SequenceEqual([nodeB]));
    Assert.True(fixture.DeviceNotifier.VersionWrites >= 1);

    // Returning a camera to inheritance is an ordinary camera write: revision moves, the
    // explicit id is cleared, and the effective destination follows the node default.
    fixture.ClearEvents();
    await UpdateCameraAsync(fixture, overrideA, nodeA);
    Assert.Equal(revOverrideA + 2, await RevisionAsync(fixture, overrideA));
    Assert.Single(fixture.DeviceNotifier.Published);
    Assert.Contains(overrideA, fixture.DeviceNotifier.Published[0].DeviceIds);
    await using (var check = fixture.Source.CreateCommand(
      "SELECT media_mtx_server_id::text FROM camera_setup WHERE camera_id = $1::uuid;"))
    {
      check.Parameters.AddWithValue(overrideA);
      Assert.True(await check.ExecuteScalarAsync() is null or DBNull);
    }
    var inheritedAgain = await fixture.Cfg.GetCameraMediaMtxServer(
      new SourceRequest { SourceId = overrideA }, TestServerCallContext.Default);
    Assert.Equal(server2, inheritedAgain.Server.Id);

    // Moving an inheriting camera is a Site move operation, not an UpdateDevice write: the direct
    // write is refused and changes nothing.
    fixture.ClearEvents();
    var directMove = await Assert.ThrowsAsync<RpcException>(() => UpdateCameraAsync(fixture, inheritA, nodeB));
    Assert.Equal(StatusCode.FailedPrecondition, directMove.StatusCode);
    Assert.Contains("BeginCameraMove", directMove.Status.Detail);
    Assert.Empty(fixture.DeviceNotifier.Published);
    var unchangedResolution = await fixture.Cfg.GetCameraMediaMtxServer(
      new SourceRequest { SourceId = inheritA }, TestServerCallContext.Default);
    Assert.Equal(server2, unchangedResolution.Server.Id);

    // Moving a camera whose explicit override is restricted to the old node is refused by the
    // move operation with a stated reason; the camera stays on its node with its override intact.
    var pinned = await CreateCameraAsync(fixture, nodeA);
    await SetExplicitMediaMtxAsync(fixture, pinned, server1);
    var moves = new CameraMoveService(
      fixture.DbFactory, fixture.DeviceNotifier, NullLogger<CameraMoveService>.Instance);
    var moveRefused = await Assert.ThrowsAsync<InvalidOperationException>(() =>
      moves.BeginAsync(pinned, nodeB, [], CancellationToken.None));
    Assert.Contains(server1, moveRefused.Message);
    Assert.Contains(nodeB, moveRefused.Message);
    Assert.Equal(nodeA, await CameraServerAsync(fixture, pinned));

    // A server still referenced cannot be deleted until its references are cleared or replaced.
    fixture.ClearEvents();
    var refused = await fixture.Cfg.RemoveMediaMtxServer(
      new MediaMtxServerRequest { Id = server2 }, TestServerCallContext.Default);
    Assert.False(refused.Success);
    Assert.Contains("assigned to camera", refused.Message);
    Assert.Empty(fixture.DeviceNotifier.Published);
  }

  private static async Task SetExplicitMediaMtxAsync(Fixture fixture, string cameraId, string serverId)
  {
    await using var command = fixture.Source.CreateCommand(
      "UPDATE camera_setup SET media_mtx_server_id = $2::uuid WHERE camera_id = $1::uuid;");
    command.Parameters.AddWithValue(cameraId);
    command.Parameters.AddWithValue(serverId);
    await command.ExecuteNonQueryAsync();
  }

  private static async Task<UpdateDeviceResponse> UpdateCameraAsync(
    Fixture fixture, string cameraId, string serverId)
  {
    var response = await fixture.Cfg.UpdateDevice(new UpdateDeviceRequest
    {
      Id = cameraId,
      Name = "Hall",
      Camera = new CameraSetup
      {
        CameraId = cameraId,
        ServerId = serverId,
        Name = "Hall",
        MediaMtxServerId = string.Empty,
      },
    }, TestServerCallContext.Default);
    Assert.NotNull(response.Device);
    return response;
  }

  private static async Task<string?> CameraServerAsync(Fixture fixture, string cameraId)
  {
    await using var command = fixture.Source.CreateCommand(
      "SELECT server_id FROM camera_setup WHERE camera_id = $1::uuid;");
    command.Parameters.AddWithValue(cameraId);
    return await command.ExecuteScalarAsync() as string;
  }

  private static async Task<long> GenerationAsync(Fixture fixture, string serverId)
  {
    await using var command = fixture.Source.CreateCommand(
      "SELECT count(*) FROM node_config_generation WHERE server_id = $1;");
    command.Parameters.AddWithValue(serverId);
    return Convert.ToInt64(await command.ExecuteScalarAsync());
  }

}
