using Dapr.Client;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Npgsql;
using Vms.Cfg;
using VmsDb;

namespace VmsFs.Tests;

// The local retention listing is the first page of a system-wide fan-out: its SQL order and
// cursor must match the global (alarm_start_ts DESC, event_id ASC) order, or equal-timestamp
// groups beyond the local limit are skipped. Needs PostgreSQL via VMS_FS_TEST_DSN.
public sealed class RetentionEventListingPostgresTests
{
  private static readonly string? Dsn = Environment.GetEnvironmentVariable("VMS_FS_TEST_DSN");
  private const int EventCount = 201;
  private const int PageSize = 200;
  private const string EventPrefix = "event-";
  private static readonly DateTime AlarmStart = new(2026, 12, 25, 10, 0, 0, DateTimeKind.Utc);

  [PostgresFact]
  public async Task EqualTimestampGroupsPageByEventIdBeyondTheLocalLimit()
  {
    var (source, storage) = await CreateStorageAsync();
    await using var _ = source;
    var cameraId = Guid.NewGuid();
    try
    {
      await InsertEventsAsync(source, cameraId, AlarmStart, EventCount);

      var first = await storage.ListRetentionEventsAsync(
        PageSize, null, null, cameraId.ToString(), null, null, null, CancellationToken.None);

      Assert.Equal(PageSize, first.Events.Count);
      Assert.Equal(
        Enumerable.Range(0, PageSize).Select(EventIdOf),
        first.Events.Select(e => e.EventId));
      Assert.True(first.HasMore);

      var last = first.Events[^1];
      var second = await storage.ListRetentionEventsAsync(
        PageSize,
        Timestamp.FromDateTime(AlarmStart),
        last.EventId,
        cameraId.ToString(),
        null,
        null,
        null,
        CancellationToken.None);

      var remaining = Assert.Single(second.Events);
      Assert.Equal(EventIdOf(EventCount - 1), remaining.EventId);
      Assert.False(second.HasMore);
    }
    finally
    {
      await DeleteEventsAsync(source, cameraId);
    }
  }

  [PostgresFact]
  public async Task AllowedCameraIdsFilterBeforeTheLimitKeepsVisibleOlderEvents()
  {
    var (source, storage) = await CreateStorageAsync();
    await using var _ = source;
    var visibleCamera = Guid.NewGuid();
    var hiddenCamera = Guid.NewGuid();
    try
    {
      await InsertEventAsync(source, hiddenCamera, "hidden-newest", AlarmStart);
      await InsertEventAsync(source, hiddenCamera, "hidden-next", AlarmStart.AddMinutes(-1));
      await InsertEventAsync(source, visibleCamera, "visible-older", AlarmStart.AddMinutes(-2));

      var listed = await storage.ListRetentionEventsAsync(
        2, null, null, null, [visibleCamera.ToString()], null, null, CancellationToken.None);

      var row = Assert.Single(listed.Events);
      Assert.Equal("visible-older", row.EventId);
      Assert.Equal(visibleCamera.ToString(), row.CameraId);
    }
    finally
    {
      await DeleteEventsAsync(source, visibleCamera);
      await DeleteEventsAsync(source, hiddenCamera);
    }
  }

  private static string EventIdOf(int index) => $"{EventPrefix}{index:D3}";

  private static async Task InsertEventsAsync(
    NpgsqlDataSource source, Guid cameraId, DateTime startTs, int count)
  {
    for (var i = 0; i < count; i++)
    {
      // UUID order follows the index, so the old ORDER BY event_uuid DESC would return the
      // groups in the reverse order of the global event_id ASC key and lose event-000.
      var eventUuid = new Guid($"00000000-0000-0000-0000-{i + 1:D12}");
      await InsertEventAsync(source, cameraId, EventIdOf(i), startTs, eventUuid);
    }
  }

  private static async Task InsertEventAsync(
    NpgsqlDataSource source, Guid cameraId, string eventId, DateTime startTs, Guid? eventUuid = null)
  {
    await using var cmd = source.CreateCommand("""
      INSERT INTO retention_events
        (event_uuid, event_id, camera_id, alarm_start_ts, alarm_end_ts)
      VALUES ($1::uuid, $2, $3::uuid, $4, $5);
      """);
    cmd.Parameters.AddWithValue(eventUuid ?? Guid.NewGuid());
    cmd.Parameters.AddWithValue(eventId);
    cmd.Parameters.AddWithValue(cameraId);
    cmd.Parameters.AddWithValue(startTs);
    cmd.Parameters.AddWithValue(startTs.AddSeconds(30));
    await cmd.ExecuteNonQueryAsync();
  }

  private static async Task DeleteEventsAsync(NpgsqlDataSource source, Guid cameraId)
  {
    await using var cmd = source.CreateCommand(
      "DELETE FROM retention_events WHERE camera_id = $1::uuid;");
    cmd.Parameters.AddWithValue(cameraId);
    await cmd.ExecuteNonQueryAsync();
  }

  private static async Task<(NpgsqlDataSource Source, ClipStorage Storage)> CreateStorageAsync()
  {
    await using (var migrationSource = new NpgsqlDataSourceBuilder(Dsn!).Build())
    {
      await new VmsDbMigrator(migrationSource, "VmsFsTest", AppContext.BaseDirectory, "7743512879")
        .MigrateAsync();
    }

    var source = new NpgsqlDataSourceBuilder(Dsn!).Build();
    var options = new DbContextOptionsBuilder<ClipsDbContext>().UseNpgsql(source).Options;
    var factory = new PooledDbContextFactory<ClipsDbContext>(options);
    var storage = new ClipStorage(
      factory, source, new CameraConfigCache(new UnknownCameraCfg()), null!, null!);
    return (source, storage);
  }

  private sealed class UnknownCameraCfg() : CfgService.CfgServiceClient(
    DaprClient.CreateInvocationInvoker("no-such-cfg"))
  {
    public override AsyncUnaryCall<GetDeviceResponse> GetDeviceAsync(
      GetDeviceRequest request, CallOptions options)
    {
      var answer = new GetDeviceResponse { Found = false };
      return new AsyncUnaryCall<GetDeviceResponse>(
        Task.FromResult(answer), Task.FromResult(new Metadata()),
        () => Status.DefaultSuccess, () => [], () => { });
    }
  }
}
