using Microsoft.Extensions.Logging.Abstractions;
using Vms.Cfg;

namespace VmsFs.Tests;

public sealed class ClipCleanerTests
{
  private const string StorageId = "storage-1";
  private const string RootPath = "/archive";
  private const string CameraA = "camera-a";
  private const string CameraB = "camera-b";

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

  private static ClipCleaner NewCleaner(FakeBackend backend) =>
    new(backend, NullLogger<ClipCleaner>.Instance);

  private static CameraConfig Config(int preRecordSeconds) =>
    new(RecordingMode.RecordingContinuous, preRecordSeconds, 10);

  private static ClipCleanupCandidate Candidate(string cameraId, DateTime endTs, string storageId = StorageId) =>
    new(Guid.NewGuid(), $"{cameraId}-{endTs:O}.mp4", cameraId, storageId, endTs);

  private sealed class FakeBackend : IClipCleanerBackend
  {
    public List<ClipCleanupCandidate> Candidates { get; } = [];
    public Dictionary<string, CameraConfig> Configs { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, bool> ActiveRetention { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, string> RootPaths { get; } = new() { [StorageId] = RootPath };
    public List<Guid> RemovedClipUids { get; } = [];

    public Task<IReadOnlyList<ClipCleanupCandidate>> GetCandidatesAsync(
      int minOlderThanSeconds, int batchSize, CancellationToken ct) =>
      Task.FromResult<IReadOnlyList<ClipCleanupCandidate>>(Candidates);

    public Task<CameraConfig?> GetCameraConfigAsync(string cameraId, CancellationToken ct) =>
      Task.FromResult(Configs.GetValueOrDefault(cameraId));

    public Task<bool> HasActiveRetentionWindowAsync(string cameraId, CancellationToken ct) =>
      Task.FromResult(ActiveRetention.GetValueOrDefault(cameraId));

    public string? GetStorageRootPath(string storageId) =>
      RootPaths.GetValueOrDefault(storageId);

    public Task<bool> TryRemoveAsync(ClipCleanupCandidate clip, string basePath, CancellationToken ct)
    {
      RemovedClipUids.Add(clip.ClipUid);
      return Task.FromResult(true);
    }
  }
}
