using Dapr.Client;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Vms.Cfg;
using Vms.Fs;
using VmsDb;
using FsOperationStatus = Vms.Fs.OperationStatus;

namespace VmsFs.Tests;

public sealed class RetainEventIdempotencyPostgresTests
{
  private static readonly string? Dsn = Environment.GetEnvironmentVariable("VMS_FS_TEST_DSN");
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

    public async Task DisposeAsync() => await Source.DisposeAsync();
  }

  private static async Task<StorageContext> CreateStorageAsync()
  {
    await using (var migrationSource = new NpgsqlDataSourceBuilder(Dsn).Build())
    {
      await new VmsDbMigrator(migrationSource, "VmsFsTest", AppContext.BaseDirectory, "7743512879")
        .MigrateAsync();
    }

    var source = new NpgsqlDataSourceBuilder(Dsn).Build();
    var options = new DbContextOptionsBuilder<ClipsDbContext>().UseNpgsql(source).Options;
    var storage = new ClipStorage(
      new PooledDbContextFactory<ClipsDbContext>(options),
      source,
      new CameraConfigCache(
        new InactiveAlarmCfg(),
        new PostgresCameraPolicySnapshotStore(source),
        NullLogger<CameraConfigCache>.Instance),
      null!,
      null!);
    return new StorageContext { Source = source, Storage = storage };
  }

  private static async Task<T> ScalarAsync<T>(NpgsqlDataSource source, string sql, params object[] args)
  {
    await using var cmd = source.CreateCommand(sql);
    foreach (var arg in args)
      cmd.Parameters.AddWithValue(arg);
    return (T)(await cmd.ExecuteScalarAsync())!;
  }

  private static async Task<DateTime> AlarmEndAsync(NpgsqlDataSource source, Guid eventUuid)
  {
    await using var cmd = source.CreateCommand(
      "SELECT alarm_end_ts FROM retention_events WHERE event_uuid = $1");
    cmd.Parameters.AddWithValue(eventUuid);
    var value = (DateTime)(await cmd.ExecuteScalarAsync())!;
    return DateTime.SpecifyKind(value, DateTimeKind.Utc);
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
