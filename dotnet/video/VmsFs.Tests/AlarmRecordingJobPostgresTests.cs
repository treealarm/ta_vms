using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Vms.Cfg;
using Vms.Control;
using Vms.Fs;
using VmsDb;
using VmsLog;
using CfgCameraSetup = Vms.Cfg.CameraSetup;
using FsOperationStatus = Vms.Fs.OperationStatus;
using RecordingMode = Vms.Cfg.RecordingMode;

namespace VmsFs.Tests;

/// <summary>
/// Plan 47e §1: the alarm-recording job is written with the retention episode, retried from ta_fs,
/// and a retry after a lost executor response re-reads and delivers the current decision. A newer
/// manual command makes the old fact stale instead of resurrecting the cleared lease.
/// </summary>
[Collection("outbound-journal-postgres")]
public sealed class AlarmRecordingJobPostgresTests
{
  private static readonly string? Dsn = Environment.GetEnvironmentVariable("VMS_FS_TEST_DSN");
  private const string ServerId = "media-a";
  private const string StreamMain = "main";
  private const string StreamSub = "sub";
  private const ulong AssignmentRevision = 5;
  private const uint TimeoutSeconds = 300;
  private const uint PrePostSeconds = 30;

  private sealed class FakeStreamState
  {
    public required string StreamName { get; init; }
    public bool Recordable { get; set; } = true;
    public ulong OverrideRevision { get; set; } = 1;
    public DateTime? AlarmUntil { get; set; }
    public RecordingMode BaseMode { get; set; } = RecordingMode.RecordingOff;
    public uint BaseSegment { get; set; } = 5;
    public RecordingMode? ManualOverrideMode { get; set; }
    public uint ManualOverrideSegment { get; set; } = 15;
    public ulong RuntimeCounter { get; set; }
  }

  private sealed class FakeCfg : CfgService.CfgServiceClient
  {
    public FakeCfg() : base(DaprInvocation.CreateInvoker("fake-cfg")) { }

    public string CameraId { get; set; } = string.Empty;
    public bool Missing { get; set; }
    public ulong CurrentAssignmentRevision { get; set; } = AssignmentRevision;
    public List<FakeStreamState> Streams { get; } = [];

    public int ActivateCalls { get; private set; }
    public int GetDeviceCalls { get; private set; }

    public void ManualClear()
    {
      lock (Streams)
      {
        foreach (var stream in Streams)
        {
          if (stream.AlarmUntil is not null || stream.ManualOverrideMode is not null)
            stream.OverrideRevision++;
          stream.AlarmUntil = null;
          stream.ManualOverrideMode = null;
          stream.RuntimeCounter++;
        }
      }
    }

    public override AsyncUnaryCall<GetDeviceResponse> GetDeviceAsync(
      GetDeviceRequest request, CallOptions options)
    {
      lock (Streams)
      {
        GetDeviceCalls++;
        if (Missing || request.Id != CameraId)
          return Unary(new GetDeviceResponse { Found = false });

        var setup = new CfgCameraSetup
        {
          CameraId = CameraId,
          ServerId = ServerId,
          AssignmentRevision = CurrentAssignmentRevision,
          ScheduleActive = false,
        };
        foreach (var stream in Streams)
        {
          var proto = new CameraStream
          {
            StreamName = stream.StreamName,
            Recordable = stream.Recordable,
            OverrideRevision = stream.OverrideRevision,
          };
          var effectiveMode = !stream.Recordable
            ? RecordingMode.RecordingOff
            : stream.ManualOverrideMode ?? (stream.AlarmUntil is not null
              ? RecordingMode.RecordingContinuous
              : stream.BaseMode);
          var effectiveSegment = effectiveMode switch
          {
            RecordingMode.RecordingContinuous => 60u,
            RecordingMode.RecordingPrealarm => stream.ManualOverrideMode == RecordingMode.RecordingPrealarm
              ? stream.ManualOverrideSegment
              : stream.BaseSegment,
            _ => 0u,
          };
          if (stream.ManualOverrideMode is { } manual)
          {
            proto.OverrideProfile = new RecordingProfile
            {
              Id = Guid.NewGuid().ToString(),
              Name = "manual",
              Mode = manual,
              SegmentSeconds = stream.ManualOverrideSegment,
            };
          }
          else if (stream.AlarmUntil is not null)
          {
            // Mirrors CameraStorage.LoadStreamsAsync: an active alarm lease is reported as the
            // built-in continuous override for legacy consumers.
            proto.OverrideProfile = new RecordingProfile
            {
              Id = "00000000-0000-0000-0000-000000000001",
              Name = "continuous",
              Mode = RecordingMode.RecordingContinuous,
              SegmentSeconds = 60,
            };
          }
          proto.EffectiveRecordingMode = effectiveMode;
          proto.EffectiveSegmentSeconds = effectiveSegment;
          proto.RecordingDecisionVersion = new RecordingDecisionVersion
          {
            AssignmentRevision = CurrentAssignmentRevision,
            Generation = 1,
            RuntimeCounter = stream.RuntimeCounter,
          };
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
              AssignmentRevision = CurrentAssignmentRevision,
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
                || request.ExpectedAssignmentRevision == CurrentAssignmentRevision))
        {
          var until = request.Until.ToDateTime().ToUniversalTime();
          var streamName = request.HasStreamName && !string.IsNullOrWhiteSpace(request.StreamName)
            ? request.StreamName : null;
          foreach (var stream in Streams)
          {
            if (streamName is not null && stream.StreamName != streamName)
              continue;
            if (request.ExpectedOverrideRevisions.TryGetValue(stream.StreamName, out var expected)
                && expected != stream.OverrideRevision)
              continue;
            if (!stream.Recordable)
              continue;
            var eligible = stream.AlarmUntil is not null
              || (stream.ManualOverrideMode is null
                  && stream.BaseMode == RecordingMode.RecordingOff);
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

  private sealed class Fixture : IAsyncDisposable
  {
    public required NpgsqlDataSource Source { get; init; }
    public required ClipStorage Storage { get; init; }
    public required FakeCfg Cfg { get; init; }
    public required FakeMedia Media { get; init; }
    public required AlarmRecordingJobStore Jobs { get; init; }
    public required AlarmRecordingService AlarmRecording { get; init; }
    public required FsServiceImpl Fs { get; init; }
    public required string CameraId { get; init; }

    public async ValueTask DisposeAsync() => await Source.DisposeAsync();
  }

  private static async Task<Fixture> CreateAsync(bool[] recordableByStream, bool missing = false)
  {
    await using (var migrationSource = new NpgsqlDataSourceBuilder(Dsn).Build())
    {
      await new VmsDbMigrator(migrationSource, "VmsFsTest", AppContext.BaseDirectory, "7743512879")
        .MigrateAsync();
    }

    var source = new NpgsqlDataSourceBuilder(Dsn).Build();
    var cfg = new FakeCfg { CameraId = Guid.NewGuid().ToString(), Missing = missing };
    for (var i = 0; i < recordableByStream.Length; i++)
    {
      cfg.Streams.Add(new FakeStreamState
      {
        StreamName = i == 0 ? StreamMain : $"{StreamSub}{i}",
        Recordable = recordableByStream[i],
        OverrideRevision = (ulong)(i + 1),
      });
    }

    var options = new DbContextOptionsBuilder<ClipsDbContext>().UseNpgsql(source).Options;
    var configCache = new CameraConfigCache(
      cfg, new MemorySnapshotStore(), NullLogger<CameraConfigCache>.Instance);
    var storage = new ClipStorage(
      new PooledDbContextFactory<ClipsDbContext>(options),
      source,
      configCache,
      null!,
      new FsActivityLog());
    var jobs = new AlarmRecordingJobStore(source);
    var media = new FakeMedia();
    var alarmRecording = new AlarmRecordingService(
      cfg, null!, NullLogger<AlarmRecordingService>.Instance,
      jobs: jobs, mediaClientFactory: _ => media);
    var fs = new FsServiceImpl(
      storage, null!, null!, alarmRecording, new FsActivityLog(),
      null!, null!, null!, null!, null!, null!, null!, new NoopNotifier());

    return new Fixture
    {
      Source = source,
      Storage = storage,
      Cfg = cfg,
      Media = media,
      Jobs = jobs,
      AlarmRecording = alarmRecording,
      Fs = fs,
      CameraId = cfg.CameraId,
    };
  }

  private sealed class MemorySnapshotStore : ICameraPolicySnapshotStore
  {
    public Task<CameraPolicySnapshot?> GetAsync(string cameraId, CancellationToken ct) =>
      Task.FromResult<CameraPolicySnapshot?>(null);

    public Task SaveAsync(
      string cameraId, IReadOnlyList<CameraStreamPolicy> streams, CancellationToken ct,
      ulong assignmentRevision = 0) => Task.CompletedTask;

    public Task MarkRemovedAsync(string cameraId, CancellationToken ct) => Task.CompletedTask;
  }

  private sealed class NoopNotifier : IRetentionEventNotifier
  {
    public void NotifyCreated(
      string cameraId, string? streamName, DateTime alarmStartTs, bool raiseAlarm) { }
  }

  private static RetainEventRequest RetainRequest(
    string cameraId, string eventId, string deliveryKey, string? streamName = null,
    DateTime? alarmStart = null)
  {
    var request = new RetainEventRequest
    {
      EventId = eventId,
      CameraId = cameraId,
      AlarmStartTs = Timestamp.FromDateTime(alarmStart ?? DateTime.UtcNow),
      TimeoutSeconds = TimeoutSeconds,
      DeliveryKey = deliveryKey,
    };
    if (streamName is not null)
      request.StreamName = streamName;
    return request;
  }

  private static async Task<string?> JobStatusAsync(Fixture fixture, Guid eventUuid)
  {
    await using var cmd = fixture.Source.CreateCommand(
      "SELECT completed_at IS NOT NULL, completed_reason FROM alarm_recording_jobs WHERE event_uuid = $1;");
    cmd.Parameters.AddWithValue(eventUuid);
    await using var reader = await cmd.ExecuteReaderAsync();
    if (!await reader.ReadAsync())
      return "missing";
    return reader.GetBoolean(0) ? "done:" + reader.GetString(1) : "pending";
  }

  private static async Task<long> CountJobsAsync(Fixture fixture, Guid eventUuid)
  {
    await using var cmd = fixture.Source.CreateCommand(
      "SELECT count(*) FROM alarm_recording_jobs WHERE event_uuid = $1;");
    cmd.Parameters.AddWithValue(eventUuid);
    return (long)(await cmd.ExecuteScalarAsync())!;
  }

  [PostgresFact]
  public async Task ARetryAfterTheExecutorCallFailsReappliesTheCurrentDecision()
  {
    await using var fixture = await CreateAsync([true]);
    var eventId = "retry-" + Guid.NewGuid().ToString("N");
    var deliveryKey = "retry-key-" + Guid.NewGuid().ToString("N");

    fixture.Media.Fail = true;
    var first = await fixture.Fs.RetainEvent(
      RetainRequest(fixture.CameraId, eventId, deliveryKey, StreamMain),
      new TestServerCallContext());
    Assert.Equal(FsOperationStatus.Types.Status.Success, first.Status);
    Assert.True(Guid.TryParse(first.EventUuid, out var eventUuid));

    var stream = Assert.Single(fixture.Cfg.Streams);
    Assert.NotNull(stream.AlarmUntil);
    Assert.Equal("pending", await JobStatusAsync(fixture, eventUuid));
    Assert.Single(fixture.Media.Calls);

    // The lease is already active, so ActivateAlarmOverride answers Activated=false. The duplicate
    // delivery key must still retry the job and deliver the recording mode to the executor.
    fixture.Media.Fail = false;
    var duplicate = await fixture.Fs.RetainEvent(
      RetainRequest(fixture.CameraId, eventId, deliveryKey, StreamMain),
      new TestServerCallContext());
    Assert.Equal(FsOperationStatus.Types.Status.Success, duplicate.Status);
    Assert.Equal(first.EventUuid, duplicate.EventUuid);
    Assert.Equal("done:applied", await JobStatusAsync(fixture, eventUuid));
    Assert.Equal(2, fixture.Cfg.ActivateCalls);
    Assert.Equal(2, fixture.Media.Calls.Count);
    var last = fixture.Media.Calls[^1];
    Assert.Equal(StreamMain, last.StreamName);
    Assert.Equal(RecordingMode.RecordingContinuous, last.RecordingMode);
    Assert.Equal(AssignmentRevision, last.AssignmentRevision);
  }

  [PostgresFact]
  public async Task AManualClearBetweenAttemptsIsNotUndoneByTheStaleJob()
  {
    await using var fixture = await CreateAsync([true]);
    var eventId = "clear-" + Guid.NewGuid().ToString("N");
    var deliveryKey = "clear-key-" + Guid.NewGuid().ToString("N");

    fixture.Media.Fail = true;
    var first = await fixture.Fs.RetainEvent(
      RetainRequest(fixture.CameraId, eventId, deliveryKey, StreamMain),
      new TestServerCallContext());
    Assert.True(Guid.TryParse(first.EventUuid, out var eventUuid));
    Assert.NotNull(Assert.Single(fixture.Cfg.Streams).AlarmUntil);
    Assert.Equal("pending", await JobStatusAsync(fixture, eventUuid));

    // A newer manual command clears the override and advances the stream's manual revision.
    fixture.Cfg.ManualClear();
    var overrideRevisionAfterClear = Assert.Single(fixture.Cfg.Streams).OverrideRevision;
    Assert.Equal(2UL, overrideRevisionAfterClear);

    fixture.Media.Fail = false;
    var retry = new AlarmRecordingRetryService(
      fixture.Jobs, fixture.AlarmRecording, NullLogger<AlarmRecordingRetryService>.Instance);
    await retry.PassAsync(default);

    // The stale job's activation is rejected by the revision check; the executor gets the current
    // decision (off), never the old continuous alarm mode.
    Assert.Null(Assert.Single(fixture.Cfg.Streams).AlarmUntil);
    Assert.Equal("done:applied", await JobStatusAsync(fixture, eventUuid));
    Assert.Equal(2, fixture.Media.Calls.Count);
    Assert.Equal(RecordingMode.RecordingContinuous, fixture.Media.Calls[0].RecordingMode);
    Assert.Equal(RecordingMode.RecordingOff, fixture.Media.Calls[^1].RecordingMode);
  }

  [PostgresFact]
  public async Task AStreamSpecificFactDoesNotBroadcastContinuousToOtherStreams()
  {
    await using var fixture = await CreateAsync([true, true]);
    var eventId = "stream-" + Guid.NewGuid().ToString("N");
    var deliveryKey = "stream-key-" + Guid.NewGuid().ToString("N");

    var result = await fixture.Fs.RetainEvent(
      RetainRequest(fixture.CameraId, eventId, deliveryKey, StreamMain),
      new TestServerCallContext());
    Assert.Equal(FsOperationStatus.Types.Status.Success, result.Status);
    Assert.True(Guid.TryParse(result.EventUuid, out var eventUuid));

    Assert.Equal("done:applied", await JobStatusAsync(fixture, eventUuid));
    var call = Assert.Single(fixture.Media.Calls);
    Assert.Equal(StreamMain, call.StreamName);
    Assert.Equal(RecordingMode.RecordingContinuous, call.RecordingMode);

    var streams = fixture.Cfg.Streams;
    Assert.NotNull(streams[0].AlarmUntil);
    Assert.Null(streams[1].AlarmUntil);
  }

  [PostgresFact]
  public async Task OneCameraAppliesTheAlarmDecisionPerStreamLeavingManualPrealarmAndContinuousAlone()
  {
    await using var fixture = await CreateAsync([true, true, true, true]);
    const string manualStream = "sub1";
    const string prealarmStream = "sub2";
    const string continuousStream = "sub3";
    var off = fixture.Cfg.Streams.Single(stream => stream.StreamName == StreamMain);
    var manual = fixture.Cfg.Streams.Single(stream => stream.StreamName == manualStream);
    manual.BaseMode = RecordingMode.RecordingOff;
    manual.ManualOverrideMode = RecordingMode.RecordingPrealarm;
    manual.ManualOverrideSegment = 15;
    var prealarm = fixture.Cfg.Streams.Single(stream => stream.StreamName == prealarmStream);
    prealarm.BaseMode = RecordingMode.RecordingPrealarm;
    prealarm.BaseSegment = 20;
    var continuous = fixture.Cfg.Streams.Single(stream => stream.StreamName == continuousStream);
    continuous.BaseMode = RecordingMode.RecordingContinuous;
    var eventId = "four-streams-" + Guid.NewGuid().ToString("N");
    var deliveryKey = "four-streams-key-" + Guid.NewGuid().ToString("N");

    var result = await fixture.Fs.RetainEvent(
      RetainRequest(fixture.CameraId, eventId, deliveryKey),
      new TestServerCallContext());
    Assert.Equal(FsOperationStatus.Types.Status.Success, result.Status);
    Assert.True(Guid.TryParse(result.EventUuid, out var eventUuid));
    Assert.Equal("done:applied", await JobStatusAsync(fixture, eventUuid));

    // Only the off stream is under the alarm lease.
    Assert.NotNull(off.AlarmUntil);
    Assert.Null(manual.AlarmUntil);
    Assert.Null(prealarm.AlarmUntil);
    Assert.Null(continuous.AlarmUntil);

    var delivered = fixture.Media.Calls.ToDictionary(call => call.StreamName, StringComparer.Ordinal);
    Assert.Equal(4, delivered.Count);
    Assert.Equal(RecordingMode.RecordingContinuous, delivered[StreamMain].RecordingMode);
    Assert.Equal(RecordingMode.RecordingPrealarm, delivered[manualStream].RecordingMode);
    Assert.Equal((uint)15, delivered[manualStream].SegmentSeconds);
    Assert.Equal(RecordingMode.RecordingPrealarm, delivered[prealarmStream].RecordingMode);
    Assert.Equal((uint)20, delivered[prealarmStream].SegmentSeconds);
    Assert.Equal(RecordingMode.RecordingContinuous, delivered[continuousStream].RecordingMode);
    Assert.Equal(0u, delivered[continuousStream].SegmentSeconds);
  }

  [PostgresFact]
  public async Task AnExpiredFactIsCompletedWithoutEnablingRecording()
  {
    await using var fixture = await CreateAsync([true]);
    var eventId = "expired-" + Guid.NewGuid().ToString("N");
    var deliveryKey = "expired-key-" + Guid.NewGuid().ToString("N");

    var result = await fixture.Fs.RetainEvent(
      RetainRequest(fixture.CameraId, eventId, deliveryKey, StreamMain,
        alarmStart: DateTime.UtcNow.AddHours(-2)),
      new TestServerCallContext());
    Assert.Equal(FsOperationStatus.Types.Status.Success, result.Status);
    Assert.True(Guid.TryParse(result.EventUuid, out var eventUuid));

    Assert.Equal("done:expired", await JobStatusAsync(fixture, eventUuid));
    Assert.Null(Assert.Single(fixture.Cfg.Streams).AlarmUntil);
    Assert.Empty(fixture.Media.Calls);
  }

  [PostgresFact]
  public async Task AMissingCameraIsCompletedWithoutEnablingRecording()
  {
    await using var fixture = await CreateAsync([true], missing: true);
    var eventId = "missing-" + Guid.NewGuid().ToString("N");
    var deliveryKey = "missing-key-" + Guid.NewGuid().ToString("N");

    var result = await fixture.Fs.RetainEvent(
      RetainRequest(fixture.CameraId, eventId, deliveryKey, StreamMain),
      new TestServerCallContext());
    Assert.Equal(FsOperationStatus.Types.Status.Success, result.Status);
    Assert.True(Guid.TryParse(result.EventUuid, out var eventUuid));

    Assert.Equal("done:camera_missing", await JobStatusAsync(fixture, eventUuid));
    Assert.Empty(fixture.Media.Calls);
  }

  [PostgresFact]
  public async Task ANewerExtensionSupersedesAnOlderPendingJobWithoutShorteningItsDeadline()
  {
    await using var fixture = await CreateAsync([true]);
    var eventId = "supersede-" + Guid.NewGuid().ToString("N");
    fixture.Media.Fail = true;

    var start = DateTime.UtcNow;
    var first = await fixture.Fs.RetainEvent(
      RetainRequest(fixture.CameraId, eventId, "key-a-" + Guid.NewGuid().ToString("N"),
        StreamMain, alarmStart: start),
      new TestServerCallContext());
    Assert.True(Guid.TryParse(first.EventUuid, out var eventUuid));

    // Extended while the first attempt is still pending: the new revision replaces it.
    var second = await fixture.Fs.RetainEvent(
      RetainRequest(fixture.CameraId, eventId, "key-b-" + Guid.NewGuid().ToString("N"),
        StreamMain, alarmStart: start.AddSeconds(10)),
      new TestServerCallContext());
    Assert.Equal(first.EventUuid, second.EventUuid);
    Assert.Equal(1L, await CountJobsAsync(fixture, eventUuid));
    Assert.Equal(2L, await ScalarLongAsync(
      fixture.Source, "SELECT max(revision) FROM alarm_recording_jobs WHERE event_uuid = $1;", eventUuid));
  }

  private static async Task<long> ScalarLongAsync(
    NpgsqlDataSource source, string sql, Guid eventUuid)
  {
    await using var cmd = source.CreateCommand(sql);
    cmd.Parameters.AddWithValue(eventUuid);
    return (long)(await cmd.ExecuteScalarAsync())!;
  }
}
