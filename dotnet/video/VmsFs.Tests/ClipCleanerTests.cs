using Microsoft.Extensions.Logging.Abstractions;
using Vms.Cfg;

namespace VmsFs.Tests;

public sealed class ClipCleanerTests
{
  private const string StorageId = "storage-1";
  private const string RootPath = "/archive";
  private const string CameraA = "camera-a";
  private const string CameraB = "camera-b";
  private const string StreamName = "main";
  private const string OtherStreamName = "sub";

  [Fact]
  public async Task KnownConfigurationDeletesOnlyClipsOlderThanItsPreRecordWindow()
  {
    var now = DateTime.UtcNow;
    var oldClip = Candidate(CameraA, now.AddMinutes(-5));
    var freshClip = Candidate(CameraA, now.AddSeconds(-5));
    var backend = new FakeBackend();
    backend.Configs[CameraA] = Config(preRecordSeconds: 10);
    backend.Candidates.AddRange([oldClip, freshClip]);
    var cleaner = NewCleaner(backend);

    await cleaner.CleanupAsync(CancellationToken.None);

    Assert.Equal([oldClip.ClipUid], backend.RemovedClipUids);
  }

  // A camera moved to another node: its old archive belongs to this node, and as long as VmsCfg
  // still configures the camera the local unretained clips keep being cleaned.
  [Fact]
  public async Task AClipOfACameraMovedAwayIsCleanedWhileItsConfigurationIsKnown()
  {
    var movedClip = Candidate(CameraA, DateTime.UtcNow.AddMinutes(-5));
    var backend = new FakeBackend();
    backend.Configs[CameraA] = Config(preRecordSeconds: 0);
    backend.Candidates.Add(movedClip);
    var cleaner = NewCleaner(backend);

    await cleaner.CleanupAsync(CancellationToken.None);

    Assert.Equal([movedClip.ClipUid], backend.RemovedClipUids);
  }

  // A deleted camera, or VmsCfg unreachable: the policy is unknown, and deleting by an arbitrary
  // fallback could cut into footage the real policy still keeps. The clips stay until it is known.
  [Fact]
  public async Task ACameraWithUnknownConfigurationIsSkippedConservatively()
  {
    var clip = Candidate(CameraA, DateTime.UtcNow.AddDays(-1));
    var backend = new FakeBackend();
    backend.Candidates.Add(clip);
    var cleaner = NewCleaner(backend);

    await cleaner.CleanupAsync(CancellationToken.None);

    Assert.Empty(backend.RemovedClipUids);
  }

  [Fact]
  public async Task AChangedProfileAppliesItsCurrentPreRecordValue()
  {
    var clip = Candidate(CameraA, DateTime.UtcNow.AddMinutes(-10));
    var backend = new FakeBackend();
    backend.Configs[CameraA] = Config(preRecordSeconds: 3600);
    backend.Candidates.Add(clip);
    var cleaner = NewCleaner(backend);

    await cleaner.CleanupAsync(CancellationToken.None);
    Assert.Empty(backend.RemovedClipUids);

    backend.Configs[CameraA] = Config(preRecordSeconds: 0);
    await cleaner.CleanupAsync(CancellationToken.None);
    Assert.Equal([clip.ClipUid], backend.RemovedClipUids);
  }

  [Fact]
  public async Task AnIncreasedPreRecordValueStopsCleaningAPreviouslyEligibleClip()
  {
    const int smallWindow = 0;
    const int largeWindow = 3600;
    var clip = Candidate(CameraA, DateTime.UtcNow.AddMinutes(-10));
    var backend = new FakeBackend();
    backend.Configs[CameraA] = Config(preRecordSeconds: smallWindow);
    backend.ActiveRetention[CameraA] = true;
    backend.Candidates.Add(clip);
    var cleaner = NewCleaner(backend);

    // The clip is old enough under the small window, but the active window defers it until the
    // profile below grows the window.
    await cleaner.CleanupAsync(CancellationToken.None);
    Assert.Empty(backend.RemovedClipUids);

    backend.Configs[CameraA] = Config(preRecordSeconds: largeWindow);
    backend.ActiveRetention[CameraA] = false;
    await cleaner.CleanupAsync(CancellationToken.None);
    Assert.Empty(backend.RemovedClipUids);
  }

  [Fact]
  public async Task TwoStreamsOfOneCameraUseTheirOwnPreRecordPolicy()
  {
    var now = DateTime.UtcNow;
    var mainClip = Candidate(CameraA, now.AddMinutes(-5), streamName: StreamName);
    var subClip = Candidate(CameraA, now.AddMinutes(-5), streamName: OtherStreamName);
    var backend = new FakeBackend();
    backend.Configs[CameraA] = Config(preRecordSeconds: 0);
    backend.StreamConfigs[(CameraA, OtherStreamName)] = Config(preRecordSeconds: 3600);
    backend.Candidates.AddRange([mainClip, subClip]);
    var cleaner = NewCleaner(backend);

    await cleaner.CleanupAsync(CancellationToken.None);

    Assert.Equal([mainClip.ClipUid], backend.RemovedClipUids);
  }

  [Fact]
  public async Task AnActiveRetentionWindowProtectsTheCamera()
  {
    var clip = Candidate(CameraA, DateTime.UtcNow.AddMinutes(-5));
    var backend = new FakeBackend();
    backend.Configs[CameraA] = Config(preRecordSeconds: 0);
    backend.ActiveRetention[CameraA] = true;
    backend.Candidates.Add(clip);
    var cleaner = NewCleaner(backend);

    await cleaner.CleanupAsync(CancellationToken.None);

    Assert.Empty(backend.RemovedClipUids);
  }

  [Fact]
  public async Task AClipWhoseStorageIsUnknownIsSkippedWhileOtherCamerasAreCleaned()
  {
    const string missingStorageId = "storage-missing";
    var missingStorage = Candidate(CameraA, DateTime.UtcNow.AddMinutes(-5), missingStorageId);
    var knownStorage = Candidate(CameraB, DateTime.UtcNow.AddMinutes(-5), StorageId);
    var backend = new FakeBackend();
    backend.Configs[CameraA] = Config(preRecordSeconds: 0);
    backend.Configs[CameraB] = Config(preRecordSeconds: 0);
    backend.Candidates.AddRange([missingStorage, knownStorage]);
    var cleaner = NewCleaner(backend);

    await cleaner.CleanupAsync(CancellationToken.None);

    Assert.Equal([knownStorage.ClipUid], backend.RemovedClipUids);
  }

  [Fact]
  public async Task CameraLockHeldByRetentionEventDefersRemoval()
  {
    var clip = Candidate(CameraA, DateTime.UtcNow.AddMinutes(-5));
    var backend = new FakeBackend { CameraLockAvailable = false };
    backend.Configs[CameraA] = Config(preRecordSeconds: 0);
    backend.Candidates.Add(clip);
    var cleaner = NewCleaner(backend);

    await cleaner.CleanupAsync(CancellationToken.None);

    Assert.Empty(backend.RemovedClipUids);
    Assert.Equal(0, backend.RetentionCalls);
  }

  [Fact]
  public async Task ClipAlreadyRetainedAfterTheCandidateReadIsNotRemoved()
  {
    var clip = Candidate(CameraA, DateTime.UtcNow.AddMinutes(-5));
    var backend = new FakeBackend();
    backend.Configs[CameraA] = Config(preRecordSeconds: 0);
    backend.Candidates.Add(clip);
    backend.Unretained[clip.ClipUid] = false;
    var cleaner = NewCleaner(backend);

    await cleaner.CleanupAsync(CancellationToken.None);

    Assert.Empty(backend.RemovedClipUids);
    Assert.All(backend.CameraLocks, lockHandle => Assert.True(lockHandle.Disposed));
  }

  [Fact]
  public async Task SkippedUnknownPolicyBatchDoesNotStarveLaterCameras()
  {
    var unknown = Enumerable.Range(0, ClipCleanerBatchSize)
      .Select(i => Candidate(CameraA, DateTime.UtcNow.AddHours(-2).AddSeconds(i)))
      .ToList();
    var later = Candidate(CameraB, DateTime.UtcNow.AddMinutes(-5));
    var backend = new FakeBackend();
    backend.Configs[CameraB] = Config(preRecordSeconds: 0);
    backend.Candidates.AddRange(unknown);
    backend.Candidates.Add(later);
    var cleaner = NewCleaner(backend);

    await cleaner.CleanupAsync(CancellationToken.None);
    Assert.Empty(backend.RemovedClipUids);

    await cleaner.CleanupAsync(CancellationToken.None);
    Assert.Equal([later.ClipUid], backend.RemovedClipUids);
  }

  [Fact]
  public async Task OneFailingClipDoesNotBlockTheBatchOrCursorAdvance()
  {
    var batch = Enumerable.Range(0, ClipCleanerBatchSize)
      .Select(i => Candidate(CameraA, DateTime.UtcNow.AddHours(-2).AddSeconds(i)))
      .ToList();
    var later = Candidate(CameraB, DateTime.UtcNow.AddMinutes(-5));
    var failing = batch.First();
    var backend = new FakeBackend();
    backend.Configs[CameraA] = Config(preRecordSeconds: 0);
    backend.Configs[CameraB] = Config(preRecordSeconds: 0);
    backend.FailingClipUids.Add(failing.ClipUid);
    backend.Candidates.AddRange(batch);
    backend.Candidates.Add(later);
    var cleaner = NewCleaner(backend);

    await cleaner.CleanupAsync(CancellationToken.None);
    Assert.Equal(
      batch.Where(c => c.ClipUid != failing.ClipUid).Select(c => c.ClipUid).Order(),
      backend.RemovedClipUids.Order());

    await cleaner.CleanupAsync(CancellationToken.None);
    Assert.Contains(later.ClipUid, backend.RemovedClipUids);
    Assert.DoesNotContain(failing.ClipUid, backend.RemovedClipUids);
  }

  // Mirrors ClipCleaner's own batch size: one full batch of skipped clips must move the cursor
  // past them, not return them again.
  private const int ClipCleanerBatchSize = 100;

  private static ClipCleaner NewCleaner(FakeBackend backend) =>
    new(backend, NullLogger<ClipCleaner>.Instance);

  private static CameraConfig Config(int preRecordSeconds) =>
    new(RecordingMode.RecordingContinuous, preRecordSeconds, 10);

  private static ClipCleanupCandidate Candidate(
    string cameraId, DateTime endTs, string storageId = StorageId, string streamName = StreamName) =>
    new(Guid.NewGuid(), $"{cameraId}-{endTs:O}.mp4", cameraId, streamName, storageId, endTs, endTs.AddSeconds(-10));

  private sealed class FakeBackend : IClipCleanerBackend
  {
    public List<ClipCleanupCandidate> Candidates { get; } = [];
    public Dictionary<string, CameraConfig> Configs { get; } = new(StringComparer.Ordinal);
    public Dictionary<(string CameraId, string StreamName), CameraConfig> StreamConfigs { get; } = [];
    public Dictionary<string, bool> ActiveRetention { get; } = new(StringComparer.Ordinal);
    public Dictionary<Guid, bool> Unretained { get; } = [];
    public Dictionary<string, string> RootPaths { get; } = new() { [StorageId] = RootPath };
    public List<Guid> RemovedClipUids { get; } = [];
    public HashSet<Guid> FailingClipUids { get; } = [];
    public bool CameraLockAvailable { get; set; } = true;
    public List<FakeLock> CameraLocks { get; } = [];
    public int RetentionCalls { get; private set; }

    public Task<IReadOnlyList<ClipCleanupCandidate>> GetCandidatesAsync(
      int minOlderThanSeconds, ClipCleanupCursor? after, int batchSize, CancellationToken ct)
    {
      var page = Candidates
        .Where(c => after is null
          || c.StartTs > after.StartTs
          || (c.StartTs == after.StartTs && c.ClipUid.CompareTo(after.ClipUid) > 0))
        .OrderBy(c => c.StartTs)
        .ThenBy(c => c.ClipUid)
        .Take(batchSize)
        .ToList();
      return Task.FromResult<IReadOnlyList<ClipCleanupCandidate>>(page);
    }

    public Task<CameraConfig?> GetCameraConfigAsync(string cameraId, string streamName, CancellationToken ct) =>
      Task.FromResult(StreamConfigs.TryGetValue((cameraId, streamName), out var streamConfig)
        ? streamConfig
        : Configs.GetValueOrDefault(cameraId));

    public Task<IAsyncDisposable?> TryLockCameraAsync(string cameraId, CancellationToken ct)
    {
      if (!CameraLockAvailable)
        return Task.FromResult<IAsyncDisposable?>(null);
      var lockHandle = new FakeLock();
      CameraLocks.Add(lockHandle);
      return Task.FromResult<IAsyncDisposable?>(lockHandle);
    }

    public Task<bool> HasActiveRetentionWindowAsync(string cameraId, CancellationToken ct)
    {
      RetentionCalls++;
      return Task.FromResult(ActiveRetention.GetValueOrDefault(cameraId));
    }

    public Task<bool> IsClipUnretainedAsync(Guid clipUid, CancellationToken ct) =>
      Task.FromResult(Unretained.GetValueOrDefault(clipUid, true));

    public string? GetStorageRootPath(string storageId) =>
      RootPaths.GetValueOrDefault(storageId);

    public Task<bool> TryRemoveAsync(ClipCleanupCandidate clip, string basePath, CancellationToken ct)
    {
      if (FailingClipUids.Contains(clip.ClipUid))
        throw new InvalidOperationException("simulated removal failure");
      RemovedClipUids.Add(clip.ClipUid);
      return Task.FromResult(true);
    }
  }

  private sealed class FakeLock : IAsyncDisposable
  {
    public bool Disposed { get; private set; }
    public ValueTask DisposeAsync()
    {
      Disposed = true;
      return ValueTask.CompletedTask;
    }
  }
}
