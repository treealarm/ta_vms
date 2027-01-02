using System.Text.Json;
using Dapr.Client;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Vms.Cfg;
using Vms.Control;
using Vms.Fs;
using VmsLog;
using VmsDb;
using CfgCameraSetup = Vms.Cfg.CameraSetup;
using CfgRecordingMode = Vms.Cfg.RecordingMode;
using FsOperationStatus = Vms.Fs.OperationStatus;

namespace VmsFs.Tests;

public sealed class RetainEventIdempotencyPostgresTests
{
  private static readonly string? Dsn = Environment.GetEnvironmentVariable("VMS_FS_TEST_DSN");
  private const string StreamMain = "main";
  private const uint TimeoutSeconds = 300;

  private sealed class InactiveAlarmCfg : CfgService.CfgServiceClient
  {
    public InactiveAlarmCfg() : base(DaprClient.CreateInvocationInvoker("no-such-cfg")) { }

    public override AsyncUnaryCall<ActivateAlarmOverrideResponse> ActivateAlarmOverrideAsync(
      ActivateAlarmOverrideRequest request, CallOptions options)
    {
      var answer = new ActivateAlarmOverrideResponse { Activated = false };
      return new AsyncUnaryCall<ActivateAlarmOverrideResponse>(
        Task.FromResult(answer), Task.FromResult(new Metadata()),
        () => Status.DefaultSuccess, () => [], () => { });
    }
  }

  private sealed class RecordingNotifier : IRetentionEventNotifier
  {
    public List<(string CameraId, string? StreamName, DateTime AlarmStartTs, bool RaiseAlarm)> Calls { get; } = [];

    public void NotifyCreated(
      string cameraId, string? streamName, DateTime alarmStartTs, bool raiseAlarm) =>
      Calls.Add((cameraId, streamName, alarmStartTs, raiseAlarm));
  }

  private sealed class TestServerCallContext : ServerCallContext
  {
    protected override string MethodCore => "test";
    protected override string HostCore => "localhost";
    protected override string PeerCore => "peer";
    protected override DateTime DeadlineCore => DateTime.UtcNow.AddMinutes(1);
    protected override Metadata RequestHeadersCore => [];
    protected override CancellationToken CancellationTokenCore => CancellationToken.None;
    protected override Metadata ResponseTrailersCore => [];
    protected override Status StatusCore { get; set; }
    protected override WriteOptions? WriteOptionsCore { get; set; }
    protected override AuthContext AuthContextCore => null!;

    protected override ContextPropagationToken CreatePropagationTokenCore(
      ContextPropagationOptions? options) => throw new NotSupportedException();

    protected override Task WriteResponseHeadersAsyncCore(Metadata responseHeaders) =>
      Task.CompletedTask;
  }

  private sealed class StorageContext
  {
    public required NpgsqlDataSource Source { get; init; }
    public required ClipStorage Storage { get; init; }
    public required CameraConfigCache ConfigCache { get; init; }

    public async Task DisposeAsync() => await Source.DisposeAsync();
  }

  private static async Task<StorageContext> CreateStorageAsync(CfgService.CfgServiceClient? cfgClient = null)
  {
    await using (var migrationSource = new NpgsqlDataSourceBuilder(Dsn).Build())
    {
      await new VmsDbMigrator(migrationSource, "VmsFsTest", AppContext.BaseDirectory, "7743512879")
        .MigrateAsync();
    }

    var source = new NpgsqlDataSourceBuilder(Dsn).Build();
    var options = new DbContextOptionsBuilder<ClipsDbContext>().UseNpgsql(source).Options;
    var configCache = new CameraConfigCache(
      cfgClient ?? new InactiveAlarmCfg(),
      new PostgresCameraPolicySnapshotStore(source),
      NullLogger<CameraConfigCache>.Instance);
    var storage = new ClipStorage(
      new PooledDbContextFactory<ClipsDbContext>(options),
      source,
      configCache,
      null!,
      null!);
    return new StorageContext { Source = source, Storage = storage, ConfigCache = configCache };
  }

  private static async Task<T> ScalarAsync<T>(NpgsqlDataSource source, string sql, params object[] args)
  {
    await using var cmd = source.CreateCommand(sql);
    foreach (var arg in args)
      cmd.Parameters.AddWithValue(arg);
    return (T)(await cmd.ExecuteScalarAsync())!;
  }

  private static DateTime TruncateToMicroseconds(DateTime value) =>
    new(value.Ticks - value.Ticks % 10, value.Kind);

  private static async Task<DateTime> AlarmEndAsync(NpgsqlDataSource source, Guid eventUuid)
  {
    await using var cmd = source.CreateCommand(
      "SELECT alarm_end_ts FROM retention_events WHERE event_uuid = $1");
    cmd.Parameters.AddWithValue(eventUuid);
    var value = (DateTime)(await cmd.ExecuteScalarAsync())!;
    return DateTime.SpecifyKind(value, DateTimeKind.Utc);
  }

  private sealed class LeaseStream
  {
    public required string StreamName { get; init; }
    public bool Recordable { get; set; } = true;
    public ulong OverrideRevision { get; set; } = 1;
    public CfgRecordingMode BaseMode { get; set; } = CfgRecordingMode.RecordingOff;
    public uint PreRecordSeconds { get; set; }
    public uint PostRecordSeconds { get; set; }
    public uint SegmentSeconds { get; set; } = 5;
    public CfgRecordingMode? ManualOverrideMode { get; set; }
    public DateTime? AlarmUntil { get; set; }
    public ulong RuntimeCounter { get; set; }
  }

  // Stands in for the local VmsCfg: answers GetDevice with the effective decision and applies
  // ActivateAlarmOverride with the same eligibility, revision and deadline rules as CameraStorage.
  private sealed class LeaseCfg : CfgService.CfgServiceClient
  {
    public const string ServerId = "media-a";

    public LeaseCfg() : base(DaprClient.CreateInvocationInvoker("no-such-cfg")) { }

    public string CameraId { get; set; } = string.Empty;
    public ulong AssignmentRevision { get; set; } = 5;
    public List<LeaseStream> Streams { get; } = [];
    public int ActivateCalls { get; private set; }

    public LeaseStream AddStream(
      string name,
      CfgRecordingMode baseMode = CfgRecordingMode.RecordingOff,
      uint pre = 0,
      uint post = 0,
      uint segment = 5)
    {
      var stream = new LeaseStream
      {
        StreamName = name,
        BaseMode = baseMode,
        PreRecordSeconds = pre,
        PostRecordSeconds = post,
        SegmentSeconds = segment,
      };
      Streams.Add(stream);
      return stream;
    }

    private static CfgRecordingMode Effective(LeaseStream stream) =>
      !stream.Recordable
        ? CfgRecordingMode.RecordingOff
        : stream.ManualOverrideMode
          ?? (stream.AlarmUntil is not null
            ? CfgRecordingMode.RecordingContinuous
            : stream.BaseMode);

    public override AsyncUnaryCall<GetDeviceResponse> GetDeviceAsync(
      GetDeviceRequest request, CallOptions options)
    {
      lock (Streams)
      {
        if (request.Id != CameraId)
          return Unary(new GetDeviceResponse { Found = false });

        var setup = new CfgCameraSetup
        {
          CameraId = CameraId,
          ServerId = ServerId,
          AssignmentRevision = AssignmentRevision,
          ScheduleActive = false,
        };
        foreach (var stream in Streams)
        {
          var effective = Effective(stream);
          var proto = new CameraStream
          {
            StreamName = stream.StreamName,
            Recordable = stream.Recordable,
            OverrideRevision = stream.OverrideRevision,
            RecordingProfile = new RecordingProfile
            {
              Id = Guid.NewGuid().ToString(),
              Name = stream.StreamName,
              Mode = stream.BaseMode,
              PreRecordSeconds = stream.PreRecordSeconds,
              PostRecordSeconds = stream.PostRecordSeconds,
              SegmentSeconds = stream.SegmentSeconds,
            },
            EffectiveRecordingMode = effective,
            EffectiveSegmentSeconds = effective switch
            {
              CfgRecordingMode.RecordingContinuous => 60u,
              CfgRecordingMode.RecordingPrealarm => stream.SegmentSeconds,
              _ => 0u,
            },
            RecordingDecisionVersion = new RecordingDecisionVersion
            {
              AssignmentRevision = AssignmentRevision,
              Generation = 1,
              RuntimeCounter = stream.RuntimeCounter,
            },
          };
          if (stream.ManualOverrideMode is { } manual)
          {
            proto.OverrideProfile = new RecordingProfile
            {
              Id = Guid.NewGuid().ToString(),
              Name = "manual",
              Mode = manual,
              PreRecordSeconds = stream.PreRecordSeconds,
              PostRecordSeconds = stream.PostRecordSeconds,
              SegmentSeconds = stream.SegmentSeconds,
            };
          }
          else if (stream.AlarmUntil is not null)
          {
            proto.OverrideProfile = new RecordingProfile
            {
              Id = "00000000-0000-0000-0000-000000000001",
              Name = "continuous",
              Mode = CfgRecordingMode.RecordingContinuous,
              PreRecordSeconds = stream.PreRecordSeconds,
              PostRecordSeconds = stream.PostRecordSeconds,
              SegmentSeconds = 60,
            };
          }
          setup.Streams.Add(proto);
        }

        return Unary(new GetDeviceResponse
        {
          Found = true,
          Device = new Device
          {
            Summary = new DeviceSummary
            {
              Id = CameraId,
              Kind = "camera",
              Integration = "onvif",
              Enabled = true,
              AssignmentRevision = AssignmentRevision,
            },
            Camera = setup,
          },
        });
      }
    }

    public override AsyncUnaryCall<ActivateAlarmOverrideResponse> ActivateAlarmOverrideAsync(
      ActivateAlarmOverrideRequest request, CallOptions options)
    {
      lock (Streams)
      {
        ActivateCalls++;
        var started = false;
        if (request.CameraId == CameraId
            && request.Until is not null
            && request.Until.ToDateTime().ToUniversalTime() > DateTime.UtcNow
            && (request.ExpectedAssignmentRevision == 0
                || request.ExpectedAssignmentRevision == AssignmentRevision))
        {
          var until = request.Until.ToDateTime().ToUniversalTime();
          var streamFilter = request.HasStreamName && !string.IsNullOrWhiteSpace(request.StreamName)
            ? request.StreamName
            : null;
          foreach (var stream in Streams)
          {
            if (streamFilter is not null && stream.StreamName != streamFilter)
              continue;
            if (request.ExpectedOverrideRevisions.TryGetValue(stream.StreamName, out var expected)
                && expected != stream.OverrideRevision)
              continue;
            if (!stream.Recordable)
              continue;
            var eligible = stream.AlarmUntil is not null
              || (stream.ManualOverrideMode is null
                  && stream.BaseMode == CfgRecordingMode.RecordingOff);
            if (!eligible)
              continue;
            if (stream.AlarmUntil is null)
            {
              stream.AlarmUntil = until;
              stream.RuntimeCounter++;
              started = true;
            }
            else if (until > stream.AlarmUntil)
            {
              stream.AlarmUntil = until;
              stream.RuntimeCounter++;
            }
          }
        }
        return Unary(new ActivateAlarmOverrideResponse { Activated = started });
      }
    }

    private static AsyncUnaryCall<T> Unary<T>(T response) => new(
      Task.FromResult(response),
      Task.FromResult(new Metadata()),
      () => Status.DefaultSuccess,
      () => [],
      () => { });
  }

  private sealed class FakeMedia : CameraControlService.CameraControlServiceClient
  {
    public FakeMedia() : base(DaprInvocation.CreateInvoker("fake-media")) { }

    public bool Fail { get; set; }
    public List<CameraState> Calls { get; } = [];

    public override AsyncUnaryCall<Vms.Control.OperationStatus> SetCameraStateAsync(
      CameraState request, CallOptions options)
    {
      Calls.Add(request.Clone());
      return Unary(new Vms.Control.OperationStatus
      {
        Success = !Fail,
        Message = Fail ? "executor down" : "ok",
      });
    }

    private static AsyncUnaryCall<T> Unary<T>(T response) => new(
      Task.FromResult(response),
      Task.FromResult(new Metadata()),
      () => Status.DefaultSuccess,
      () => [],
      () => { });
  }

  private sealed record JobRow(
    DateTime Until,
    ulong AssignmentRevision,
    Dictionary<string, long> OverrideRevisions,
    DateTime? CompletedAt,
    string CompletedReason);

  private static async Task<JobRow> ReadJobAsync(
    NpgsqlDataSource source, Guid eventUuid, long revision)
  {
    await using var cmd = source.CreateCommand("""
      SELECT until, assignment_revision, override_revisions::text, completed_at, completed_reason
      FROM alarm_recording_jobs
      WHERE event_uuid = $1 AND revision = $2;
      """);
    cmd.Parameters.AddWithValue(eventUuid);
    cmd.Parameters.AddWithValue(revision);
    await using var reader = await cmd.ExecuteReaderAsync();
    Assert.True(await reader.ReadAsync());
    var revisions = JsonSerializer.Deserialize<Dictionary<string, long>>(reader.GetString(2))
      ?? new Dictionary<string, long>();
    return new JobRow(
      DateTime.SpecifyKind(reader.GetDateTime(0), DateTimeKind.Utc),
      (ulong)reader.GetInt64(1),
      revisions,
      reader.IsDBNull(3) ? null : reader.GetDateTime(3),
      reader.GetString(4));
  }

  private static RetainEventRequest Retain(
    string cameraId,
    string eventId,
    string deliveryKey,
    DateTime start,
    uint timeout = TimeoutSeconds,
    string? streamName = null)
  {
    var request = new RetainEventRequest
    {
      EventId = eventId,
      CameraId = cameraId,
      AlarmStartTs = Timestamp.FromDateTime(DateTime.SpecifyKind(start, DateTimeKind.Utc)),
      TimeoutSeconds = timeout,
      DeliveryKey = deliveryKey,
    };
    if (streamName is not null)
      request.StreamName = streamName;
    return request;
  }

  private static (FsServiceImpl Service, AlarmRecordingService Alarm, AlarmRecordingJobStore Jobs)
    BuildFsService(
      StorageContext context,
      CfgService.CfgServiceClient cfg,
      FakeMedia media,
      IRetentionEventNotifier notifier)
  {
    var jobs = new AlarmRecordingJobStore(context.Source);
    var alarm = new AlarmRecordingService(
      cfg, null!, NullLogger<AlarmRecordingService>.Instance,
      jobs: jobs, mediaClientFactory: _ => media);
    var service = new FsServiceImpl(
      context.Storage, null!, null!, alarm, new FsActivityLog(),
      null!, null!, null!, null!, null!, null!, null!, notifier);
    return (service, alarm, jobs);
  }

  [PostgresFact]
  public async Task ANightAndDstRolloverKeepsTheEpisodeDeadlineInAbsoluteUtc()
  {
    await using var context = await CreateStorageAsync();
    var cameraId = Guid.NewGuid().ToString();
    var eventId = "dst-" + Guid.NewGuid().ToString("N");
    // 23:30 EST on 2027-03-13 is 04:30 UTC; New York springs forward at 07:00 UTC. Three hours
    // later is 03:30 EDT, so both local midnight and the DST jump fall inside the episode.
    var start = new DateTime(2027, 3, 14, 4, 30, 0, DateTimeKind.Utc);
    const uint threeHours = 3 * 3600;

    var result = await context.Storage.RetainEventAsync(
      Retain(cameraId, eventId, "dst-key-" + Guid.NewGuid().ToString("N"), start, threeHours),
      default);

    Assert.True(result.Applied);
    Assert.Equal(TruncateToMicroseconds(start.AddHours(3)),
      await AlarmEndAsync(context.Source, result.EventUuid));
    Assert.Equal(TruncateToMicroseconds(start.AddHours(3).AddSeconds(30)),
      TruncateToMicroseconds(result.OverrideUntil));
    Assert.Equal(1L, await ScalarAsync<long>(
      context.Source, "SELECT count(*) FROM retention_events WHERE event_id = $1", eventId));
  }

  [PostgresFact]
  public async Task APolicySnapshotChangeExtendsTheOpenEpisodeWithItsOwnWindowButTheNewJobCarriesTheNewRevisions()
  {
    var cfg = new LeaseCfg { CameraId = Guid.NewGuid().ToString(), AssignmentRevision = 7 };
    var main = cfg.AddStream(StreamMain, CfgRecordingMode.RecordingPrealarm, pre: 10, post: 20, segment: 15);
    main.OverrideRevision = 1;
    await using var context = await CreateStorageAsync(cfg);
    var eventId = "snapshot-" + Guid.NewGuid().ToString("N");
    var start = DateTime.UtcNow;

    var first = await context.Storage.RetainEventAsync(
      Retain(cfg.CameraId, eventId, "snapshot-a-" + Guid.NewGuid().ToString("N"), start, timeout: 60),
      default);
    Assert.True(first.Applied);
    Assert.Equal(10, await ScalarAsync<int>(
      context.Source, "SELECT pre_record_seconds FROM retention_events WHERE event_uuid = $1",
      first.EventUuid));
    Assert.Equal(20, await ScalarAsync<int>(
      context.Source, "SELECT post_record_seconds FROM retention_events WHERE event_uuid = $1",
      first.EventUuid));
    var firstJob = await ReadJobAsync(context.Source, first.EventUuid, 1);
    Assert.Equal(7UL, firstJob.AssignmentRevision);
    Assert.Equal(1L, firstJob.OverrideRevisions[StreamMain]);
    Assert.Null(firstJob.CompletedAt);

    // A newer configuration snapshot arrives: assignment revision 8, a newer manual override
    // revision and different pre/post windows.
    cfg.AssignmentRevision = 8;
    main.OverrideRevision = 2;
    main.PreRecordSeconds = 15;
    main.PostRecordSeconds = 25;
    context.ConfigCache.Invalidate(cfg.CameraId);

    var second = await context.Storage.RetainEventAsync(
      Retain(cfg.CameraId, eventId, "snapshot-b-" + Guid.NewGuid().ToString("N"),
        start.AddSeconds(5), timeout: 60),
      default);
    Assert.True(second.Applied);
    Assert.Equal(first.EventUuid, second.EventUuid);

    // The already-open episode keeps the window it was opened with.
    Assert.Equal(10, await ScalarAsync<int>(
      context.Source, "SELECT pre_record_seconds FROM retention_events WHERE event_uuid = $1",
      first.EventUuid));
    Assert.Equal(20, await ScalarAsync<int>(
      context.Source, "SELECT post_record_seconds FROM retention_events WHERE event_uuid = $1",
      first.EventUuid));
    // The newer fact's pending job carries the revisions observed at its own fact time.
    var secondJob = await ReadJobAsync(context.Source, first.EventUuid, 2);
    Assert.Equal(8UL, secondJob.AssignmentRevision);
    Assert.Equal(2L, secondJob.OverrideRevisions[StreamMain]);
    Assert.Equal(TruncateToMicroseconds(second.OverrideUntil), secondJob.Until);
    Assert.Equal(1L, await ScalarAsync<long>(
      context.Source,
      "SELECT count(*) FROM alarm_recording_jobs WHERE event_uuid = $1 AND completed_at IS NULL",
      first.EventUuid));

    // A fresh episode opened under the new snapshot uses its new pre/post policy.
    var fresh = await context.Storage.RetainEventAsync(
      Retain(cfg.CameraId, "fresh-" + Guid.NewGuid().ToString("N"),
        "snapshot-c-" + Guid.NewGuid().ToString("N"), start, timeout: 60),
      default);
    Assert.True(fresh.Applied);
    Assert.Equal(15, await ScalarAsync<int>(
      context.Source, "SELECT pre_record_seconds FROM retention_events WHERE event_uuid = $1",
      fresh.EventUuid));
    Assert.Equal(25, await ScalarAsync<int>(
      context.Source, "SELECT post_record_seconds FROM retention_events WHERE event_uuid = $1",
      fresh.EventUuid));
    var freshJob = await ReadJobAsync(context.Source, fresh.EventUuid, 1);
    Assert.Equal(8UL, freshJob.AssignmentRevision);
    Assert.Equal(2L, freshJob.OverrideRevisions[StreamMain]);
  }

  [PostgresFact]
  public async Task ParallelExtensionsFromDistinctKeysConvergeOnOneEpisodeWithTheLatestDeadline()
  {
    await using var context = await CreateStorageAsync();
    var cameraId = Guid.NewGuid().ToString();
    var eventId = "parallel-ext-" + Guid.NewGuid().ToString("N");
    const int callers = 8;
    var start = DateTime.UtcNow;

    var results = await Task.WhenAll(Enumerable.Range(0, callers).Select(index =>
      context.Storage.RetainEventAsync(
        Retain(cameraId, eventId, $"ext-{index}-{Guid.NewGuid():N}",
          start.AddSeconds(index), timeout: 120),
        default)));

    Assert.All(results, result => Assert.True(result.Applied));
    var eventUuid = results[0].EventUuid;
    Assert.All(results, result => Assert.Equal(eventUuid, result.EventUuid));
    var latestEnd = start.AddSeconds(callers - 1).AddSeconds(120);
    Assert.Equal(TruncateToMicroseconds(latestEnd),
      await AlarmEndAsync(context.Source, eventUuid));
    Assert.Equal(1L, await ScalarAsync<long>(
      context.Source, "SELECT count(*) FROM retention_events WHERE event_id = $1", eventId));
    Assert.Equal((long)callers, await ScalarAsync<long>(
      context.Source, "SELECT count(*) FROM retention_event_deliveries WHERE event_uuid = $1",
      eventUuid));
    var latestJob = await ReadJobAsync(context.Source, eventUuid, callers);
    Assert.Null(latestJob.CompletedAt);
    Assert.Equal(TruncateToMicroseconds(latestEnd.AddSeconds(30)), latestJob.Until);
    Assert.Equal(1L, await ScalarAsync<long>(
      context.Source,
      "SELECT count(*) FROM alarm_recording_jobs WHERE event_uuid = $1 AND completed_at IS NULL",
      eventUuid));
  }

  [PostgresFact]
  public async Task ParallelDuplicateDeliveriesApplyOnce()
  {
    await using var context = await CreateStorageAsync();
    var cameraId = Guid.NewGuid().ToString();
    var eventId = "parallel-dup-" + Guid.NewGuid().ToString("N");
    var key = "dup-key-" + Guid.NewGuid().ToString("N");
    const int callers = 8;
    var start = DateTime.UtcNow;

    var results = await Task.WhenAll(Enumerable.Range(0, callers).Select(_ =>
      context.Storage.RetainEventAsync(
        Retain(cameraId, eventId, key, start, timeout: TimeoutSeconds), default)));

    var applied = Assert.Single(results, result => result.Applied);
    var appliedUntil = TruncateToMicroseconds(applied.OverrideUntil);
    Assert.All(results, result =>
    {
      Assert.Equal(applied.EventUuid, result.EventUuid);
      Assert.Equal(appliedUntil, TruncateToMicroseconds(result.OverrideUntil));
      Assert.Equal(applied.RaiseAlarm, result.RaiseAlarm);
    });
    Assert.Equal(1L, await ScalarAsync<long>(
      context.Source, "SELECT count(*) FROM retention_events WHERE event_id = $1", eventId));
    Assert.Equal(1L, await ScalarAsync<long>(
      context.Source, "SELECT count(*) FROM retention_event_deliveries WHERE delivery_key = $1",
      key));
    Assert.Equal(1L, await ScalarAsync<long>(
      context.Source, "SELECT count(*) FROM alarm_recording_jobs WHERE event_uuid = $1",
      applied.EventUuid));
    var job = await ReadJobAsync(context.Source, applied.EventUuid, 1);
    Assert.Null(job.CompletedAt);
  }

  [PostgresFact]
  public async Task ANewEpisodeAfterExpiryLeavesTheOldJobToExpireWhileTheNewJobApplies()
  {
    var cfg = new LeaseCfg { CameraId = Guid.NewGuid().ToString(), AssignmentRevision = 5 };
    var main = cfg.AddStream(StreamMain, CfgRecordingMode.RecordingOff, pre: 0, post: 0);
    main.OverrideRevision = 1;
    await using var context = await CreateStorageAsync(cfg);
    var media = new FakeMedia { Fail = true };
    var notifier = new RecordingNotifier();
    var (service, alarm, _) = BuildFsService(context, cfg, media, notifier);
    var eventId = "expiry-race-" + Guid.NewGuid().ToString("N");
    var start = DateTime.UtcNow;

    var first = await service.RetainEvent(
      Retain(cfg.CameraId, eventId, "race-a-" + Guid.NewGuid().ToString("N"),
        start, timeout: 1, streamName: StreamMain),
      new TestServerCallContext());
    Assert.Equal(FsOperationStatus.Types.Status.Success, first.Status);
    Assert.True(Guid.TryParse(first.EventUuid, out var firstUuid));
    Assert.Single(media.Calls);
    Assert.Null((await ReadJobAsync(context.Source, firstUuid, 1)).CompletedAt);
    Assert.NotNull(main.AlarmUntil);

    // Wait for the episode to close; a new fact under the same event_id opens a fresh episode.
    await Task.Delay(TimeSpan.FromMilliseconds(1300));
    media.Fail = false;
    var second = await service.RetainEvent(
      Retain(cfg.CameraId, eventId, "race-b-" + Guid.NewGuid().ToString("N"),
        DateTime.UtcNow, timeout: 1, streamName: StreamMain),
      new TestServerCallContext());
    Assert.Equal(FsOperationStatus.Types.Status.Success, second.Status);
    Assert.True(Guid.TryParse(second.EventUuid, out var secondUuid));
    Assert.NotEqual(firstUuid, secondUuid);
    Assert.Equal(2L, await ScalarAsync<long>(
      context.Source, "SELECT count(*) FROM retention_events WHERE event_id = $1", eventId));
    var newJob = await ReadJobAsync(context.Source, secondUuid, 1);
    Assert.Equal("applied", newJob.CompletedReason);
    Assert.NotNull(newJob.CompletedAt);
    Assert.Equal(2, media.Calls.Count);

    // Retrying the expired first episode completes its job without touching the executor.
    await alarm.ProcessEventAsync(firstUuid, default);
    var oldJob = await ReadJobAsync(context.Source, firstUuid, 1);
    Assert.Equal("expired", oldJob.CompletedReason);
    Assert.NotNull(oldJob.CompletedAt);
    Assert.Equal(2, media.Calls.Count);
    Assert.Equal(2, notifier.Calls.Count);
  }

  [PostgresFact]
  public async Task AMissedResponseAfterCommitIsRecoveredAfterARestartWithoutRepeatingTheEpisode()
  {
    var cfg = new LeaseCfg { CameraId = Guid.NewGuid().ToString(), AssignmentRevision = 5 };
    var main = cfg.AddStream(StreamMain, CfgRecordingMode.RecordingOff, pre: 0, post: 0);
    main.OverrideRevision = 1;
    var media = new FakeMedia { Fail = true };
    var notifier = new RecordingNotifier();
    var eventId = "missed-" + Guid.NewGuid().ToString("N");
    var key = "missed-key-" + Guid.NewGuid().ToString("N");
    var start = DateTime.UtcNow;
    Guid eventUuid;

    await using (var firstContext = await CreateStorageAsync(cfg))
    {
      var (service, _, _) = BuildFsService(firstContext, cfg, media, notifier);
      var first = await service.RetainEvent(
        Retain(cfg.CameraId, eventId, key, start, timeout: TimeoutSeconds, streamName: StreamMain),
        new TestServerCallContext());
      Assert.Equal(FsOperationStatus.Types.Status.Success, first.Status);
      Assert.True(Guid.TryParse(first.EventUuid, out eventUuid));
      // Committed, but the executor call failed: the job is pending and the caller may retry.
      Assert.Null((await ReadJobAsync(firstContext.Source, eventUuid, 1)).CompletedAt);
      Assert.Single(notifier.Calls);
      Assert.Single(media.Calls);
    }

    // A restarted VmsFs has a fresh process and cache; the duplicate delivery key answers from
    // the stored outcome, keeps the episode and still replays the pending job to the executor.
    media.Fail = false;
    await using var restarted = await CreateStorageAsync(cfg);
    var (restartedService, _, _) = BuildFsService(restarted, cfg, media, notifier);
    var duplicate = await restartedService.RetainEvent(
      Retain(cfg.CameraId, eventId, key, start, timeout: TimeoutSeconds, streamName: StreamMain),
      new TestServerCallContext());

    Assert.Equal(FsOperationStatus.Types.Status.Success, duplicate.Status);
    Assert.Equal(eventUuid.ToString(), duplicate.EventUuid);
    Assert.Equal("applied", (await ReadJobAsync(restarted.Source, eventUuid, 1)).CompletedReason);
    Assert.Equal(2, media.Calls.Count);
    Assert.Single(notifier.Calls);
    Assert.Equal(1L, await ScalarAsync<long>(
      restarted.Source, "SELECT count(*) FROM retention_events WHERE event_id = $1", eventId));
    Assert.Equal(1L, await ScalarAsync<long>(
      restarted.Source, "SELECT count(*) FROM retention_event_deliveries WHERE delivery_key = $1",
      key));
  }

  [PostgresFact]
  public async Task DuplicateDeliveryKeyReturnsTheSameEpisodeAndNewKeyExtendsIt()
  {
    await using var context = await CreateStorageAsync();
    var storage = context.Storage;
    var source = context.Source;
    var cameraId = Guid.NewGuid().ToString();
    var eventId = "group-" + Guid.NewGuid().ToString("N");
    var key1 = "key-" + Guid.NewGuid().ToString("N");
    var key2 = "key-" + Guid.NewGuid().ToString("N");
    var start = DateTime.UtcNow;

    var first = await storage.RetainEventAsync(new RetainEventRequest
    {
      EventId = eventId,
      CameraId = cameraId,
      AlarmStartTs = Timestamp.FromDateTime(start),
      TimeoutSeconds = TimeoutSeconds,
      DeliveryKey = key1,
    }, default);

    Assert.True(first.Applied);
    Assert.NotEqual(Guid.Empty, first.EventUuid);
    Assert.True(first.RaiseAlarm);
    var endAfterFirst = await AlarmEndAsync(source, first.EventUuid);
    Assert.Equal(1L, await ScalarAsync<long>(
      source, "SELECT count(*) FROM retention_events WHERE event_id = $1", eventId));
    Assert.Equal(1L, await ScalarAsync<long>(
      source, "SELECT count(*) FROM retention_event_deliveries WHERE delivery_key = $1", key1));

    var duplicate = await storage.RetainEventAsync(new RetainEventRequest
    {
      EventId = eventId,
      CameraId = cameraId,
      AlarmStartTs = Timestamp.FromDateTime(start.AddSeconds(5)),
      TimeoutSeconds = TimeoutSeconds,
      DeliveryKey = key1,
    }, default);

    Assert.False(duplicate.Applied);
    Assert.Equal(first.EventUuid, duplicate.EventUuid);
    Assert.Equal(first.RaiseAlarm, duplicate.RaiseAlarm);
    Assert.Equal(endAfterFirst, await AlarmEndAsync(source, first.EventUuid));
    Assert.Equal(1L, await ScalarAsync<long>(
      source, "SELECT count(*) FROM retention_events WHERE event_id = $1", eventId));
    Assert.Equal(1L, await ScalarAsync<long>(
      source, "SELECT count(*) FROM retention_event_deliveries WHERE delivery_key = $1", key1));

    var extension = await storage.RetainEventAsync(new RetainEventRequest
    {
      EventId = eventId,
      CameraId = cameraId,
      AlarmStartTs = Timestamp.FromDateTime(start.AddSeconds(10)),
      TimeoutSeconds = TimeoutSeconds,
      DeliveryKey = key2,
    }, default);

    Assert.True(extension.Applied);
    Assert.Equal(first.EventUuid, extension.EventUuid);
    Assert.True(await AlarmEndAsync(source, first.EventUuid) >= endAfterFirst);
    Assert.Equal(1L, await ScalarAsync<long>(
      source, "SELECT count(*) FROM retention_events WHERE event_id = $1", eventId));
    Assert.Equal(2L, await ScalarAsync<long>(
      source, "SELECT count(*) FROM retention_event_deliveries WHERE delivery_key IN ($1, $2)",
      key1, key2));

    // Callers without a delivery key keep the previous behaviour: every call applies.
    var unkeyedEvent = "unkeyed-" + Guid.NewGuid().ToString("N");
    var unkeyedFirst = await storage.RetainEventAsync(new RetainEventRequest
    {
      EventId = unkeyedEvent,
      CameraId = cameraId,
      AlarmStartTs = Timestamp.FromDateTime(start),
      TimeoutSeconds = TimeoutSeconds,
    }, default);
    var unkeyedSecond = await storage.RetainEventAsync(new RetainEventRequest
    {
      EventId = unkeyedEvent,
      CameraId = cameraId,
      AlarmStartTs = Timestamp.FromDateTime(start.AddSeconds(5)),
      TimeoutSeconds = TimeoutSeconds,
    }, default);

    Assert.True(unkeyedFirst.Applied);
    Assert.True(unkeyedSecond.Applied);
    Assert.Equal(unkeyedFirst.EventUuid, unkeyedSecond.EventUuid);
    Assert.Equal(2L, await ScalarAsync<long>(
      source, "SELECT count(*) FROM retention_event_deliveries WHERE delivery_key IN ($1, $2)",
      key1, key2));

    await using (var delete = source.CreateCommand(
      "DELETE FROM retention_events WHERE event_uuid = $1"))
    {
      delete.Parameters.AddWithValue(first.EventUuid);
      await delete.ExecuteNonQueryAsync();
    }

    // Plan 47g: the saved outcome is independent of the episode row (no cascade). A repeat
    // within the window still answers with the same episode and does not open a new one.
    Assert.Equal(2L, await ScalarAsync<long>(
      source, "SELECT count(*) FROM retention_event_deliveries WHERE delivery_key IN ($1, $2)",
      key1, key2));
    var repeatAfterCleanup = await storage.RetainEventAsync(new RetainEventRequest
    {
      EventId = eventId,
      CameraId = cameraId,
      AlarmStartTs = Timestamp.FromDateTime(start.AddSeconds(5)),
      TimeoutSeconds = TimeoutSeconds,
      DeliveryKey = key1,
    }, default);
    Assert.False(repeatAfterCleanup.Applied);
    Assert.Equal(first.EventUuid, repeatAfterCleanup.EventUuid);
    Assert.Equal(0L, await ScalarAsync<long>(
      source, "SELECT count(*) FROM retention_events WHERE event_id = $1", eventId));
  }

  [PostgresFact]
  public async Task ANewFactAfterAClockRollbackNeverShortensTheEpisodeDeadline()
  {
    await using var context = await CreateStorageAsync();
    var storage = context.Storage;
    var source = context.Source;
    var cameraId = Guid.NewGuid().ToString();
    var eventId = "rollback-" + Guid.NewGuid().ToString("N");
    var start = DateTime.UtcNow;

    var first = await storage.RetainEventAsync(new RetainEventRequest
    {
      EventId = eventId,
      CameraId = cameraId,
      AlarmStartTs = Timestamp.FromDateTime(start),
      TimeoutSeconds = TimeoutSeconds,
      DeliveryKey = "rollback-a-" + Guid.NewGuid().ToString("N"),
    }, default);
    var endAfterFirst = await AlarmEndAsync(source, first.EventUuid);

    // The wall clock steps backwards; a new fact reports an earlier start and a shorter window.
    var earlier = await storage.RetainEventAsync(new RetainEventRequest
    {
      EventId = eventId,
      CameraId = cameraId,
      AlarmStartTs = Timestamp.FromDateTime(start.AddHours(-1)),
      TimeoutSeconds = 10,
      DeliveryKey = "rollback-b-" + Guid.NewGuid().ToString("N"),
    }, default);

    Assert.True(earlier.Applied);
    Assert.Equal(first.EventUuid, earlier.EventUuid);
    Assert.Equal(endAfterFirst, await AlarmEndAsync(source, first.EventUuid));

    // Only a genuinely newer fact with a later deadline extends it.
    var later = await storage.RetainEventAsync(new RetainEventRequest
    {
      EventId = eventId,
      CameraId = cameraId,
      AlarmStartTs = Timestamp.FromDateTime(start.AddMinutes(2)),
      TimeoutSeconds = TimeoutSeconds,
      DeliveryKey = "rollback-c-" + Guid.NewGuid().ToString("N"),
    }, default);
    Assert.True(later.Applied);
    Assert.Equal(first.EventUuid, later.EventUuid);
    Assert.True(await AlarmEndAsync(source, first.EventUuid) > endAfterFirst);
  }

  [PostgresFact]
  public async Task ARepeatOutsideTheDeliveryWindowIsRejectedAsStale()
  {
    await using var context = await CreateStorageAsync();
    var storage = context.Storage;
    var cameraId = Guid.NewGuid().ToString();
    var eventId = "stale-" + Guid.NewGuid().ToString("N");
    var key = "stale-key-" + Guid.NewGuid().ToString("N");
    var oldStart = DateTime.UtcNow.AddDays(-8);

    var ex = await Assert.ThrowsAsync<StaleRetainEventException>(() =>
      storage.RetainEventAsync(new RetainEventRequest
      {
        EventId = eventId,
        CameraId = cameraId,
        AlarmStartTs = Timestamp.FromDateTime(oldStart),
        TimeoutSeconds = TimeoutSeconds,
        DeliveryKey = key,
      }, default));

    Assert.Contains("repeat window", ex.Message);
    Assert.Equal(0L, await ScalarAsync<long>(
      context.Source, "SELECT count(*) FROM retention_events WHERE event_id = $1", eventId));

    // The service maps the stale repeat to a permanent failure, not a retryable transport error.
    var cfg = new InactiveAlarmCfg();
    var service = new FsServiceImpl(
      storage, null!, null!,
      new AlarmRecordingService(cfg, null!, NullLogger<AlarmRecordingService>.Instance),
      new FsActivityLog(), null!, null!, null!, null!, null!, null!, null!,
      new RecordingNotifier());
    var status = await service.RetainEvent(new RetainEventRequest
    {
      EventId = eventId,
      CameraId = cameraId,
      AlarmStartTs = Timestamp.FromDateTime(oldStart),
      TimeoutSeconds = TimeoutSeconds,
      DeliveryKey = key,
    }, new TestServerCallContext());
    Assert.Equal(FsOperationStatus.Types.Status.PermanentFailure, status.Status);
  }

  [PostgresFact]
  public async Task ServiceNotifiesOnlyWhenTheDeliveryKeyWasApplied()
  {
    await using var context = await CreateStorageAsync();
    var storage = context.Storage;
    var cfg = new InactiveAlarmCfg();
    var alarmRecording = new AlarmRecordingService(
      cfg, null!, NullLogger<AlarmRecordingService>.Instance);
    var notifier = new RecordingNotifier();
    var service = new FsServiceImpl(
      storage, null!, null!, alarmRecording, new FsActivityLog(), null!, null!, null!,
      null!, null!, null!, null!, notifier);
    var cameraId = Guid.NewGuid().ToString();
    var eventId = "notify-" + Guid.NewGuid().ToString("N");
    var start = DateTime.UtcNow;
    var deliveryKey = "notify-key-" + Guid.NewGuid().ToString("N");

    var first = await service.RetainEvent(new RetainEventRequest
    {
      EventId = eventId,
      CameraId = cameraId,
      AlarmStartTs = Timestamp.FromDateTime(start),
      TimeoutSeconds = TimeoutSeconds,
      DeliveryKey = deliveryKey,
    }, new TestServerCallContext());

    Assert.Equal(FsOperationStatus.Types.Status.Success, first.Status);
    Assert.Single(notifier.Calls);
    Assert.Equal(cameraId, notifier.Calls[0].CameraId);
    Assert.Equal(start, notifier.Calls[0].AlarmStartTs);

    var duplicate = await service.RetainEvent(new RetainEventRequest
    {
      EventId = eventId,
      CameraId = cameraId,
      AlarmStartTs = Timestamp.FromDateTime(start.AddSeconds(5)),
      TimeoutSeconds = TimeoutSeconds,
      DeliveryKey = deliveryKey,
    }, new TestServerCallContext());

    Assert.Equal(FsOperationStatus.Types.Status.Success, duplicate.Status);
    Assert.Equal(first.EventUuid, duplicate.EventUuid);
    Assert.Single(notifier.Calls);

    var extension = await service.RetainEvent(new RetainEventRequest
    {
      EventId = eventId,
      CameraId = cameraId,
      AlarmStartTs = Timestamp.FromDateTime(start.AddSeconds(10)),
      TimeoutSeconds = TimeoutSeconds,
      DeliveryKey = deliveryKey + "-2",
    }, new TestServerCallContext());

    Assert.Equal(FsOperationStatus.Types.Status.Success, extension.Status);
    Assert.Equal(first.EventUuid, extension.EventUuid);
    Assert.Equal(2, notifier.Calls.Count);
  }
}
