using Google.Protobuf.WellKnownTypes;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Vms.Cfg;
using Vms.Fs;
using VmsDb;

namespace VmsFs.Tests;

// The retention window of an episode is fixed at creation: a profile change or a removed camera
// must not move the boundaries of an alarm window that already existed.
public sealed class RetentionEventPolicyPostgresTests
{
  private static readonly string? Dsn = Environment.GetEnvironmentVariable("VMS_FS_TEST_DSN");
  private const string MainStream = "main";
  private const string SubStream = "sub";
  private const uint TimeoutSeconds = 30;
  private const int RolloverAgeMinutes = 4;
  private const uint LongTimeoutSeconds = 600;

  [PostgresFact]
  public async Task ClipFactPersistsAssignmentRevisionAndAllowsLateImportIntoAnOldRange()
  {
    await using var test = await CreateStorageAsync();
    var cameraId = Guid.NewGuid().ToString();
    var clipUid = Guid.NewGuid();
    const uint revision = 7;
    var oldStart = DateTime.UtcNow.AddDays(-3);

    await test.Storage.IngestAsync(new Recording
    {
      ClipUid = clipUid.ToString(),
      CameraId = cameraId,
      StreamName = MainStream,
      FilePath = "/var/lib/ta-vms/media_storage/late-edge-" + Guid.NewGuid().ToString("N") + ".mp4",
      StartTs = Timestamp.FromDateTime(oldStart),
      EndTs = Timestamp.FromDateTime(oldStart.AddMinutes(1)),
      SizeBytes = 128,
      Origin = "edge",
      AssignmentRevision = revision,
    }, default, forceRetained: true);

    await using (var cmd = test.Source.CreateCommand(
      "SELECT assignment_revision FROM clips WHERE clip_uid = $1"))
    {
      cmd.Parameters.AddWithValue(clipUid);
      Assert.Equal((long)revision, (long)(await cmd.ExecuteScalarAsync())!);
    }
    var fetched = Assert.Single(await test.Storage.GetRecordingsByUidsAsync([clipUid], default));
    Assert.Equal(revision, fetched.AssignmentRevision);
    // The archive keeps the old timestamp; ownership is fenced by revision, not by the clock.
    Assert.True((fetched.StartTs.ToDateTime().ToUniversalTime() - oldStart).Duration()
      < TimeSpan.FromMilliseconds(1));
  }

  [PostgresFact]
  public async Task EventStoresStreamPolicyAndRenewalAndDuplicateKeepIt()
  {
    await using var test = await CreateStorageAsync();
    var cameraId = Guid.NewGuid().ToString();
    var eventId = "group-" + Guid.NewGuid().ToString("N");
    const int pre = 7, post = 11;
    const int changedPre = 3, changedPost = 5;
    test.Cfg.Handler = _ => TestCameras.FoundCamera(
      TestCameras.Stream(MainStream, RecordingMode.RecordingContinuous, pre, post));
    var start = DateTime.UtcNow;
    var key1 = "key-" + Guid.NewGuid().ToString("N");
    var key2 = "key-" + Guid.NewGuid().ToString("N");

    var first = await test.Storage.RetainEventAsync(new RetainEventRequest
    {
      EventId = eventId,
      CameraId = cameraId,
      StreamName = MainStream,
      AlarmStartTs = Timestamp.FromDateTime(start),
      TimeoutSeconds = TimeoutSeconds,
      DeliveryKey = key1,
    }, default);

    Assert.True(first.Applied);
    Assert.Equal(start.AddSeconds(TimeoutSeconds).AddSeconds(post), first.OverrideUntil);
    Assert.Equal(pre, await IntScalarAsync(test.Source,
      "SELECT pre_record_seconds FROM retention_events WHERE event_uuid = $1", first.EventUuid));
    Assert.Equal(post, await IntScalarAsync(test.Source,
      "SELECT post_record_seconds FROM retention_events WHERE event_uuid = $1", first.EventUuid));

    // The profile changes; the open episode keeps its saved window for a duplicate and a renewal.
    test.Cfg.Handler = _ => TestCameras.FoundCamera(
      TestCameras.Stream(MainStream, RecordingMode.RecordingContinuous, changedPre, changedPost));
    test.Cache.Invalidate(cameraId);

    var duplicate = await test.Storage.RetainEventAsync(new RetainEventRequest
    {
      EventId = eventId,
      CameraId = cameraId,
      StreamName = MainStream,
      AlarmStartTs = Timestamp.FromDateTime(start.AddSeconds(5)),
      TimeoutSeconds = TimeoutSeconds,
      DeliveryKey = key1,
    }, default);
    Assert.False(duplicate.Applied);
    Assert.Equal(first.EventUuid, duplicate.EventUuid);
    // The stored timestamptz keeps microseconds; one second of tolerance still separates the
    // episode's saved post (11) from the changed profile (5).
    Assert.Equal(first.OverrideUntil, duplicate.OverrideUntil, TimeSpan.FromSeconds(1));

    var extension = await test.Storage.RetainEventAsync(new RetainEventRequest
    {
      EventId = eventId,
      CameraId = cameraId,
      StreamName = MainStream,
      AlarmStartTs = Timestamp.FromDateTime(start.AddSeconds(5)),
      TimeoutSeconds = TimeoutSeconds,
      DeliveryKey = key2,
    }, default);
    Assert.True(extension.Applied);
    Assert.Equal(first.EventUuid, extension.EventUuid);
    Assert.Equal(start.AddSeconds(5).AddSeconds(TimeoutSeconds).AddSeconds(post), extension.OverrideUntil);
    Assert.Equal(pre, await IntScalarAsync(test.Source,
      "SELECT pre_record_seconds FROM retention_events WHERE event_uuid = $1", first.EventUuid));
    Assert.Equal(post, await IntScalarAsync(test.Source,
      "SELECT post_record_seconds FROM retention_events WHERE event_uuid = $1", first.EventUuid));
  }

  [PostgresFact]
  public async Task RolloverAfterMaxEpisodeDurationOpensANewEpisodeWithCurrentPolicy()
  {
    await using var test = await CreateStorageAsync();
    var cameraId = Guid.NewGuid().ToString();
    var eventId = "rollover-" + Guid.NewGuid().ToString("N");
    const int firstPre = 7, firstPost = 11;
    const int secondPre = 3, secondPost = 5;
    test.Cfg.Handler = _ => TestCameras.FoundCamera(
      TestCameras.Stream(MainStream, RecordingMode.RecordingContinuous, firstPre, firstPost));
    var start = DateTime.UtcNow.AddMinutes(-RolloverAgeMinutes);
    var first = await test.Storage.RetainEventAsync(new RetainEventRequest
    {
      EventId = eventId,
      CameraId = cameraId,
      StreamName = MainStream,
      AlarmStartTs = Timestamp.FromDateTime(start),
      TimeoutSeconds = LongTimeoutSeconds,
    }, default);

    test.Cfg.Handler = _ => TestCameras.FoundCamera(
      TestCameras.Stream(MainStream, RecordingMode.RecordingContinuous, secondPre, secondPost));
    test.Cache.Invalidate(cameraId);

    var second = await test.Storage.RetainEventAsync(new RetainEventRequest
    {
      EventId = eventId,
      CameraId = cameraId,
      StreamName = MainStream,
      AlarmStartTs = Timestamp.FromDateTime(DateTime.UtcNow),
      TimeoutSeconds = TimeoutSeconds,
    }, default);

    Assert.True(second.Applied);
    Assert.NotEqual(first.EventUuid, second.EventUuid);
    Assert.Equal(firstPre, await IntScalarAsync(test.Source,
      "SELECT pre_record_seconds FROM retention_events WHERE event_uuid = $1", first.EventUuid));
    Assert.Equal(firstPost, await IntScalarAsync(test.Source,
      "SELECT post_record_seconds FROM retention_events WHERE event_uuid = $1", first.EventUuid));
    Assert.Equal(secondPre, await IntScalarAsync(test.Source,
      "SELECT pre_record_seconds FROM retention_events WHERE event_uuid = $1", second.EventUuid));
    Assert.Equal(secondPost, await IntScalarAsync(test.Source,
      "SELECT post_record_seconds FROM retention_events WHERE event_uuid = $1", second.EventUuid));
  }

  [PostgresFact]
  public async Task ReadersUseSavedEventWindowAfterProfileChange()
  {
    await using var test = await CreateStorageAsync();
    var cameraId = Guid.NewGuid().ToString();
    var eventId = "window-" + Guid.NewGuid().ToString("N");
    const int savedPre = 60, savedPost = 120;
    const int narrowPre = 1, narrowPost = 1;
    test.Cfg.Handler = _ => TestCameras.FoundCamera(
      TestCameras.Stream(MainStream, RecordingMode.RecordingPrealarm, savedPre, savedPost));
    var now = DateTime.UtcNow;
    var alarmStart = now.AddSeconds(-200);
    var alarmEnd = now.AddSeconds(-60);
    var old = await test.Storage.RetainEventAsync(new RetainEventRequest
    {
      EventId = eventId,
      CameraId = cameraId,
      StreamName = MainStream,
      AlarmStartTs = Timestamp.FromDateTime(alarmStart),
      AlarmEndTs = Timestamp.FromDateTime(alarmEnd),
    }, default);

    // The profile narrows; the existing event still uses the window it was created with.
    test.Cfg.Handler = _ => TestCameras.FoundCamera(
      TestCameras.Stream(MainStream, RecordingMode.RecordingPrealarm, narrowPre, narrowPost));
    test.Cache.Invalidate(cameraId);

    Assert.True(await test.Storage.HasActiveRetentionWindowAsync(cameraId, default));
    var (allStreams, streams) = await test.Storage.GetRetainedStreamsAsync(cameraId, default);
    Assert.False(allStreams);
    Assert.Contains(MainStream, streams);

    // Inside the saved pre-record window, outside the narrow one.
    var insideUid = Guid.NewGuid();
    var insideStart = alarmStart.AddSeconds(-50);
    await test.Storage.IngestAsync(
      NewClip(insideUid, cameraId, MainStream, insideStart, insideStart.AddSeconds(10)), default);
    Assert.True(await ClipRetainedAsync(test.Source, insideUid));

    // Outside the saved window: not retained by the event.
    var outsideUid = Guid.NewGuid();
    var outsideStart = alarmStart.AddSeconds(-200);
    await test.Storage.IngestAsync(
      NewClip(outsideUid, cameraId, MainStream, outsideStart, outsideStart.AddSeconds(10)), default);
    Assert.False(await ClipRetainedAsync(test.Source, outsideUid));

    var eventClips = await test.Storage.GetClipsForEventAsync(old.EventUuid, default);
    Assert.NotNull(eventClips);
    Assert.Contains(eventClips, c => c.ClipUid == insideUid.ToString());
    Assert.DoesNotContain(eventClips, c => c.ClipUid == outsideUid.ToString());
  }

  [PostgresFact]
  public async Task RetentionReadersMatchOnlyTheStreamOfTheEvent()
  {
    await using var test = await CreateStorageAsync();
    var cameraId = Guid.NewGuid().ToString();
    var eventId = "stream-" + Guid.NewGuid().ToString("N");
    const int pre = 40, post = 40;
    test.Cfg.Handler = _ => TestCameras.FoundCamera(
      TestCameras.Stream(MainStream, RecordingMode.RecordingPrealarm, pre, post),
      TestCameras.Stream(SubStream, RecordingMode.RecordingPrealarm, pre, post));
    var now = DateTime.UtcNow;
    var alarmStart = now.AddSeconds(-60);
    var alarmEnd = now.AddSeconds(-30);
    var created = await test.Storage.RetainEventAsync(new RetainEventRequest
    {
      EventId = eventId,
      CameraId = cameraId,
      StreamName = MainStream,
      AlarmStartTs = Timestamp.FromDateTime(alarmStart),
      AlarmEndTs = Timestamp.FromDateTime(alarmEnd),
    }, default);

    var clipStart = now.AddSeconds(-50);
    var clipEnd = clipStart.AddSeconds(10);
    var mainUid = Guid.NewGuid();
    var subUid = Guid.NewGuid();
    var forcedSubUid = Guid.NewGuid();
    await test.Storage.IngestAsync(
      NewClip(mainUid, cameraId, MainStream, clipStart, clipEnd), default);
    await test.Storage.IngestAsync(
      NewClip(subUid, cameraId, SubStream, clipStart, clipEnd), default);
    await test.Storage.IngestAsync(
      NewClip(forcedSubUid, cameraId, SubStream, clipStart, clipEnd), default, forceRetained: true);

    Assert.True(await ClipRetainedAsync(test.Source, mainUid));
    Assert.False(await ClipRetainedAsync(test.Source, subUid));
    Assert.True(await ClipRetainedAsync(test.Source, forcedSubUid));

    var eventClips = await test.Storage.GetClipsForEventAsync(created.EventUuid, default);
    Assert.NotNull(eventClips);
    Assert.Contains(eventClips, c => c.ClipUid == mainUid.ToString());
    Assert.DoesNotContain(eventClips, c => c.ClipUid == forcedSubUid.ToString());

    // An event without a stream name still covers every stream of the camera.
    await test.Storage.RetainEventAsync(new RetainEventRequest
    {
      EventId = eventId + "-all",
      CameraId = cameraId,
      AlarmStartTs = Timestamp.FromDateTime(alarmStart),
      AlarmEndTs = Timestamp.FromDateTime(alarmEnd),
    }, default);
    var allStreamsSubUid = Guid.NewGuid();
    await test.Storage.IngestAsync(
      NewClip(allStreamsSubUid, cameraId, SubStream, clipStart, clipEnd), default);
    Assert.True(await ClipRetainedAsync(test.Source, allStreamsSubUid));
  }

  [PostgresFact]
  public async Task RemovedCameraWithActiveRetentionEventKeepsItsClipsProtectedBySavedPost()
  {
    await using var test = await CreateStorageAsync();
    var cameraId = Guid.NewGuid().ToString();
    var eventId = "removed-" + Guid.NewGuid().ToString("N");
    const int pre = 0, post = 120;
    test.Cfg.Handler = _ => TestCameras.FoundCamera(
      TestCameras.Stream(MainStream, RecordingMode.RecordingContinuous, pre, post));
    var now = DateTime.UtcNow;
    var created = await test.Storage.RetainEventAsync(new RetainEventRequest
    {
      EventId = eventId,
      CameraId = cameraId,
      StreamName = MainStream,
      AlarmStartTs = Timestamp.FromDateTime(now.AddSeconds(-60)),
      AlarmEndTs = Timestamp.FromDateTime(now.AddSeconds(-30)),
    }, default);
    Assert.NotEqual(Guid.Empty, created.EventUuid);

    // Camera removed from VmsCfg: the last snapshot policy still applies, and the active window
    // still blocks cleanup by the episode's saved post.
    test.Cfg.Handler = _ => new GetDeviceResponse { Found = false };
    test.Cache.Invalidate(cameraId);

    var policy = await test.Cache.GetAsync(cameraId, default, MainStream);
    Assert.Equal(new CameraConfig(RecordingMode.RecordingContinuous, pre, post), policy);
    Assert.True(await test.Storage.HasActiveRetentionWindowAsync(cameraId, default));

    var endTs = DateTime.UtcNow.AddMinutes(-10);
    var candidate = new ClipCleanupCandidate(
      Guid.NewGuid(), "clip.mp4", cameraId, MainStream, "storage-1", endTs, endTs.AddSeconds(-10));
    var backend = new CacheBackedCleanerBackend(
      test.Cache, candidate, (camera, ct) => test.Storage.HasActiveRetentionWindowAsync(camera, ct));
    var cleaner = new ClipCleaner(backend, NullLogger<ClipCleaner>.Instance);

    await cleaner.CleanupAsync(CancellationToken.None);

    Assert.Empty(backend.RemovedClipUids);
    var snapshot = await new PostgresCameraPolicySnapshotStore(test.Source).GetAsync(cameraId, default);
    Assert.NotNull(snapshot);
    Assert.Equal(CameraPolicyState.Removed, snapshot.State);
  }

  [PostgresFact]
  public async Task StorageSpaceCleanerProtectsRemovedCameraClipsWhileSavedPostWindowIsActive()
  {
    await using var test = await CreateStorageAsync();
    var cameraId = Guid.NewGuid().ToString();
    var eventId = "space-" + Guid.NewGuid().ToString("N");
    const int savedPost = 120;
    const int expiredPostSeconds = 130;
    test.Cfg.Handler = _ => TestCameras.FoundCamera(
      TestCameras.Stream(MainStream, RecordingMode.RecordingContinuous, 0, savedPost));
    var now = DateTime.UtcNow;
    var created = await test.Storage.RetainEventAsync(new RetainEventRequest
    {
      EventId = eventId,
      CameraId = cameraId,
      StreamName = MainStream,
      AlarmStartTs = Timestamp.FromDateTime(now.AddSeconds(-60)),
      AlarmEndTs = Timestamp.FromDateTime(now.AddSeconds(-30)),
    }, default);
    Assert.NotEqual(Guid.Empty, created.EventUuid);

    test.Cfg.Handler = _ => new GetDeviceResponse { Found = false };
    test.Cache.Invalidate(cameraId);

    var endTs = now.AddMinutes(-10);
    var clip = new ClipEvictionCandidate(
      Guid.NewGuid(), "clip.mp4", cameraId, Retained: true, endTs.AddSeconds(-10), endTs);
    var storage = new Vms.Cfg.Storage
    {
      StorageId = "storage-1",
      RootPath = Path.GetTempPath(),
      ReservedBytes = 1,
    };
    var backend = new SpaceCleanerBackend(test.Storage, storage, clip);
    var cleaner = new StorageSpaceCleaner(backend, NullLogger<StorageSpaceCleaner>.Instance);

    await cleaner.CleanupAsync(CancellationToken.None);
    Assert.Empty(backend.RemovedClipUids);

    // Once the saved post window is really over, the same clip is evicted as before.
    await using (var expire = test.Source.CreateCommand("""
      UPDATE retention_events
      SET alarm_end_ts = now() - ($2 * interval '1 second')
      WHERE event_uuid = $1
      """))
    {
      expire.Parameters.AddWithValue(created.EventUuid);
      expire.Parameters.AddWithValue(expiredPostSeconds);
      await expire.ExecuteNonQueryAsync();
    }

    await cleaner.CleanupAsync(CancellationToken.None);
    Assert.Equal([clip.ClipUid], backend.RemovedClipUids);
  }

  private sealed class SpaceCleanerBackend(
    ClipStorage storage,
    Vms.Cfg.Storage storageInfo,
    ClipEvictionCandidate candidate) : ISpaceCleanerBackend
  {
    public List<Guid> RemovedClipUids { get; } = [];

    public Task<IReadOnlyList<Vms.Cfg.Storage>> GetStoragesAsync(CancellationToken ct) =>
      Task.FromResult<IReadOnlyList<Vms.Cfg.Storage>>([storageInfo]);

    public bool TryGetFreeBytes(string rootPath, out ulong freeBytes)
    {
      freeBytes = 0;
      return true;
    }

    public Task<IAsyncDisposable?> TryLockStorageAsync(string storageId, CancellationToken ct) =>
      Task.FromResult<IAsyncDisposable?>(new NoopLock());

    public Task<List<ClipEvictionCandidate>> GetCandidatesAsync(
      string storageId, DateTime closedBefore, ClipEvictionCursor? after, int batchSize, CancellationToken ct) =>
      Task.FromResult(after is null
        ? new List<ClipEvictionCandidate> { candidate }
        : new List<ClipEvictionCandidate>());

    public Task<IAsyncDisposable?> TryLockCameraAsync(string cameraId, CancellationToken ct) =>
      Task.FromResult<IAsyncDisposable?>(new NoopLock());

    public Task<bool> HasActiveRetentionWindowAsync(string cameraId, CancellationToken ct) =>
      storage.HasActiveRetentionWindowAsync(cameraId, ct);

    public Task<bool> RemoveClipAsync(Vms.Cfg.Storage storage, ClipEvictionCandidate clip, CancellationToken ct)
    {
      RemovedClipUids.Add(clip.ClipUid);
      return Task.FromResult(true);
    }

    private sealed class NoopLock : IAsyncDisposable
    {
      public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
  }

  private sealed class TestStorage : IAsyncDisposable
  {
    public required NpgsqlDataSource Source { get; init; }
    public required FakeCfgClient Cfg { get; init; }
    public required CameraConfigCache Cache { get; init; }
    public required ClipStorage Storage { get; init; }

    public ValueTask DisposeAsync() => Source.DisposeAsync();
  }

  private static async Task<TestStorage> CreateStorageAsync()
  {
    await using (var migrationSource = new NpgsqlDataSourceBuilder(Dsn!).Build())
    {
      await new VmsDbMigrator(migrationSource, "VmsFsTest", AppContext.BaseDirectory, "7743512879")
        .MigrateAsync();
    }

    var source = new NpgsqlDataSourceBuilder(Dsn!).Build();
    var options = new DbContextOptionsBuilder<ClipsDbContext>().UseNpgsql(source).Options;
    var factory = new PooledDbContextFactory<ClipsDbContext>(options);
    var cfg = new FakeCfgClient();
    var cache = new CameraConfigCache(
      cfg, new PostgresCameraPolicySnapshotStore(source), NullLogger<CameraConfigCache>.Instance);
    var storage = new ClipStorage(factory, source, cache, null!, new FsActivityLog());
    return new TestStorage { Source = source, Cfg = cfg, Cache = cache, Storage = storage };
  }

  private static Recording NewClip(
    Guid clipUid, string cameraId, string streamName, DateTime start, DateTime end) => new()
  {
    ClipUid = clipUid.ToString(),
    CameraId = cameraId,
    StreamName = streamName,
    FilePath = $"clip-{clipUid:N}.mp4",
    StartTs = Timestamp.FromDateTime(start),
    EndTs = Timestamp.FromDateTime(end),
    SizeBytes = 0,
  };

  private static async Task<int> IntScalarAsync(NpgsqlDataSource source, string sql, Guid eventUuid)
  {
    await using var cmd = source.CreateCommand(sql);
    cmd.Parameters.AddWithValue(eventUuid);
    return (int)(await cmd.ExecuteScalarAsync())!;
  }

  private static async Task<bool> ClipRetainedAsync(NpgsqlDataSource source, Guid clipUid)
  {
    await using var cmd = source.CreateCommand(
      "SELECT retained FROM clips WHERE clip_uid = $1");
    cmd.Parameters.AddWithValue(clipUid);
    return (bool)(await cmd.ExecuteScalarAsync())!;
  }
}
