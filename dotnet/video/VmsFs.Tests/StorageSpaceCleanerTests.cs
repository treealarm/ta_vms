using Microsoft.Extensions.Logging.Abstractions;
using Vms.Cfg;
using VmsFs;

namespace VmsFs.Tests;

public sealed class StorageSpaceCleanerTests
{
  private const string StorageId = "storage-1";
  private const string SecondStorageId = "storage-2";
  private const string NodeId = "node-1";
  private const string CameraA = "camera-a";
  private const string CameraB = "camera-b";
  private const ulong ReservedBytes = 100;
  private const ulong InitialFreeBytes = 50;
  private const ulong FreedPerClip = 30;
  private const int ClipsToReachReserved = 2;
  private static readonly string RootPath = Path.GetTempPath();
  private static readonly DateTime BaseStart = new(2026, 12, 22, 10, 0, 0, DateTimeKind.Utc);

  [Fact]
  public async Task FreeSpaceAboveReservedDeletesNothing()
  {
    var backend = new FakeBackend { FreeBytes = ReservedBytes + FreedPerClip };
    backend.Storages.Add(NewStorage(ReservedBytes));
    var cleaner = NewCleaner(backend);

    await cleaner.CleanupAsync(CancellationToken.None);

    Assert.Equal(0, backend.LockCalls);
    Assert.Empty(backend.RemovedClipUids);
  }

  [Fact]
  public async Task DeletesCandidatesInOrderUntilFreeSpaceReachesReserved()
  {
    var clips = new[]
    {
      Candidate(CameraA, retained: false, start: BaseStart),
      Candidate(CameraA, retained: false, start: BaseStart.AddMinutes(1)),
      Candidate(CameraA, retained: true, start: BaseStart.AddMinutes(-1)),
    };
    var backend = new FakeBackend
    {
      FreeBytes = InitialFreeBytes,
      FreedPerRemovedClip = FreedPerClip,
      CandidateSource = (after, _) => Task.FromResult(
        after is null ? clips.ToList() : new List<ClipEvictionCandidate>()),
    };
    backend.Storages.Add(NewStorage(ReservedBytes));
    var cleaner = NewCleaner(backend);

    await cleaner.CleanupAsync(CancellationToken.None);

    Assert.Equal(ClipsToReachReserved, backend.RemovedClipUids.Count);
    Assert.Equal(clips.Take(ClipsToReachReserved).Select(c => c.ClipUid), backend.RemovedClipUids);
    Assert.Equal(InitialFreeBytes + ClipsToReachReserved * FreedPerClip, backend.FreeBytes);
    Assert.True(backend.LastLock?.Disposed);
  }

  [Fact]
  public async Task DisabledStorageAndZeroReservedAreSkipped()
  {
    var backend = new FakeBackend { FreeBytes = 0 };
    backend.Storages.Add(NewStorage(ReservedBytes, disabled: true));
    backend.Storages.Add(NewStorage(0, storageId: SecondStorageId));
    var cleaner = NewCleaner(backend);

    await cleaner.CleanupAsync(CancellationToken.None);

    Assert.Equal(0, backend.LockCalls);
    Assert.Empty(backend.RemovedClipUids);
  }

  [Fact]
  public async Task MissingRootPathIsSkippedWithoutFailingTheCycle()
  {
    var missingPath = Path.Combine(Path.GetTempPath(), "missing-" + Guid.NewGuid().ToString("N"));
    var backend = new FakeBackend { FreeBytes = 0 };
    backend.Storages.Add(new Storage
    {
      StorageId = StorageId,
      RootPath = missingPath,
      ReservedBytes = ReservedBytes,
    });
    var cleaner = NewCleaner(backend);

    await cleaner.CleanupAsync(CancellationToken.None);

    Assert.Equal(0, backend.LockCalls);
    Assert.Empty(backend.RemovedClipUids);
  }

  [Fact]
  public async Task CleanupDeletesNothingBeforeScopeIsSet()
  {
    var backend = new FakeBackend { FreeBytes = InitialFreeBytes };
    backend.Storages.Add(NewStorage(ReservedBytes));
    backend.CandidateSource = (_, _) => Task.FromResult(new List<ClipEvictionCandidate>
    {
      Candidate(CameraA, retained: true, start: BaseStart),
    });
    var cleaner = new StorageSpaceCleaner(backend, NullLogger<StorageSpaceCleaner>.Instance);

    await cleaner.CleanupAsync(CancellationToken.None);

    Assert.Equal(0, backend.LockCalls);
    Assert.Equal(0, backend.CandidateCalls);
  }

  [Fact]
  public async Task FailedRemovalIsSkippedAndNextCandidateIsRemoved()
  {
    var failing = Candidate(CameraA, retained: true, start: BaseStart);
    var next = Candidate(CameraA, retained: true, start: BaseStart.AddMinutes(1));
    var backend = new FakeBackend
    {
      FreeBytes = InitialFreeBytes,
      FreedPerRemovedClip = ReservedBytes,
      RemoveResult = clip => clip.ClipUid != failing.ClipUid,
      CandidateSource = (after, _) => Task.FromResult(
        after is null ? new List<ClipEvictionCandidate> { failing, next } : new List<ClipEvictionCandidate>()),
    };
    backend.Storages.Add(NewStorage(ReservedBytes));
    var cleaner = NewCleaner(backend);

    await cleaner.CleanupAsync(CancellationToken.None);

    Assert.Equal(new[] { failing.ClipUid, next.ClipUid }, backend.AttemptedClipUids);
    Assert.Equal(new[] { next.ClipUid }, backend.RemovedClipUids);
  }

  [Fact]
  public async Task IneligibleCamerasAreSkippedAndEligibilityIsCachedPerCamera()
  {
    var foreignFirst = Candidate(CameraA, retained: true, start: BaseStart);
    var foreignSecond = Candidate(CameraA, retained: true, start: BaseStart.AddMinutes(1));
    var eligibleClip = Candidate(CameraB, retained: true, start: BaseStart.AddMinutes(2));
    var backend = new FakeBackend
    {
      FreeBytes = InitialFreeBytes,
      FreedPerRemovedClip = ReservedBytes,
      CandidateSource = (after, _) => Task.FromResult(after is null
        ? new List<ClipEvictionCandidate> { foreignFirst, foreignSecond, eligibleClip }
        : new List<ClipEvictionCandidate>()),
    };
    backend.Eligibility[CameraA] = false;
    backend.Eligibility[CameraB] = true;
    backend.Storages.Add(NewStorage(ReservedBytes));
    var cleaner = NewCleaner(backend);

    await cleaner.CleanupAsync(CancellationToken.None);

    Assert.Equal(1, backend.EligibilityCalls[CameraA]);
    Assert.Equal(1, backend.EligibilityCalls[CameraB]);
    Assert.Equal(new[] { eligibleClip.ClipUid }, backend.RemovedClipUids);
  }

  [Fact]
  public async Task SkippedRowsAdvanceCursorSoLaterCandidatesAreReached()
  {
    var foreign = Candidate(CameraA, retained: true, start: BaseStart);
    var eligibleClip = Candidate(CameraB, retained: true, start: BaseStart.AddMinutes(1));
    var backend = new FakeBackend
    {
      FreeBytes = InitialFreeBytes,
      FreedPerRemovedClip = ReservedBytes,
      CandidateSource = (after, _) =>
      {
        if (after is null)
          return Task.FromResult(new List<ClipEvictionCandidate> { foreign });
        if (after.ClipUid == foreign.ClipUid)
          return Task.FromResult(new List<ClipEvictionCandidate> { eligibleClip });
        return Task.FromResult(new List<ClipEvictionCandidate>());
      },
    };
    backend.Eligibility[CameraA] = false;
    backend.Eligibility[CameraB] = true;
    backend.Storages.Add(NewStorage(ReservedBytes));
    var cleaner = NewCleaner(backend);

    await cleaner.CleanupAsync(CancellationToken.None);

    Assert.Equal(new[] { eligibleClip.ClipUid }, backend.RemovedClipUids);
  }

  [Fact]
  public async Task HeldStorageLockSkipsTheStorage()
  {
    var backend = new FakeBackend
    {
      FreeBytes = InitialFreeBytes,
      LockAvailable = false,
      CandidateSource = (_, _) => Task.FromResult(new List<ClipEvictionCandidate>
      {
        Candidate(CameraA, retained: true, start: BaseStart),
      }),
    };
    backend.Storages.Add(NewStorage(ReservedBytes));
    var cleaner = NewCleaner(backend);

    await cleaner.CleanupAsync(CancellationToken.None);

    Assert.Equal(1, backend.LockCalls);
    Assert.Equal(0, backend.CandidateCalls);
    Assert.Empty(backend.RemovedClipUids);
  }

  private static StorageSpaceCleaner NewCleaner(FakeBackend backend)
  {
    var cleaner = new StorageSpaceCleaner(backend, NullLogger<StorageSpaceCleaner>.Instance);
    cleaner.SetScope(NodeId);
    return cleaner;
  }

  private static Storage NewStorage(ulong reservedBytes, bool disabled = false, string storageId = StorageId) =>
    new()
    {
      StorageId = storageId,
      RootPath = RootPath,
      ReservedBytes = reservedBytes,
      Disabled = disabled,
    };

  private static ClipEvictionCandidate Candidate(string cameraId, bool retained, DateTime start) =>
    new(
      Guid.NewGuid(),
      $"{cameraId}-{start:yyyyMMddHHmmssfff}.mp4",
      cameraId,
      retained,
      start,
      start.AddSeconds(10));

  private sealed class FakeBackend : ISpaceCleanerBackend
  {
    public List<Storage> Storages { get; } = new();
    public ulong FreeBytes { get; set; }
    public bool FreeBytesAvailable { get; set; } = true;
    public bool LockAvailable { get; set; } = true;
    public int LockCalls { get; private set; }
    public int CandidateCalls { get; private set; }
    public FakeLock? LastLock { get; private set; }
    public Dictionary<string, bool> Eligibility { get; } = new();
    public Dictionary<string, int> EligibilityCalls { get; } = new();
    public ulong FreedPerRemovedClip { get; set; }
    public Func<ClipEvictionCandidate, bool> RemoveResult { get; set; } = _ => true;
    public Func<ClipEvictionCursor?, CancellationToken, Task<List<ClipEvictionCandidate>>>? CandidateSource { get; set; }
    public List<Guid> AttemptedClipUids { get; } = new();
    public List<Guid> RemovedClipUids { get; } = new();

    public Task<IReadOnlyList<Storage>> GetStoragesAsync(CancellationToken ct) =>
      Task.FromResult<IReadOnlyList<Storage>>(Storages);

    public bool TryGetFreeBytes(string rootPath, out ulong freeBytes)
    {
      freeBytes = FreeBytes;
      return FreeBytesAvailable;
    }

    public Task<IAsyncDisposable?> TryLockStorageAsync(string storageId, CancellationToken ct)
    {
      LockCalls++;
      if (!LockAvailable)
        return Task.FromResult<IAsyncDisposable?>(null);
      LastLock = new FakeLock();
      return Task.FromResult<IAsyncDisposable?>(LastLock);
    }

    public Task<List<ClipEvictionCandidate>> GetCandidatesAsync(
      string storageId,
      DateTime closedBefore,
      ClipEvictionCursor? after,
      int batchSize,
      CancellationToken ct)
    {
      CandidateCalls++;
      return CandidateSource is null
        ? Task.FromResult(new List<ClipEvictionCandidate>())
        : CandidateSource(after, ct);
    }

    public Task<bool> IsCameraEligibleAsync(string cameraId, string? ownServerId, CancellationToken ct)
    {
      EligibilityCalls[cameraId] = EligibilityCalls.GetValueOrDefault(cameraId) + 1;
      return Task.FromResult(Eligibility.GetValueOrDefault(cameraId, true));
    }

    public Task<bool> RemoveClipAsync(Storage storage, ClipEvictionCandidate clip, CancellationToken ct)
    {
      AttemptedClipUids.Add(clip.ClipUid);
      if (!RemoveResult(clip))
        return Task.FromResult(false);
      RemovedClipUids.Add(clip.ClipUid);
      FreeBytes += FreedPerRemovedClip;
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
