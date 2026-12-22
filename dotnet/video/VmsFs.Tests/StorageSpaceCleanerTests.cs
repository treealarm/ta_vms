using Dapr.Client;
using Grpc.Core;
using Microsoft.Extensions.Logging.Abstractions;
using Vms.Cfg;
using VmsFs;
using CfgSetup = Vms.Cfg.CameraSetup;

namespace VmsFs.Tests;

public sealed class StorageSpaceCleanerTests
{
  private const string StorageId = "storage-1";
  private const string SecondStorageId = "storage-2";
  private const string NodeId = "node-1";
  private const string OtherNodeId = "node-2";
  private const string CameraA = "camera-a";
  private const string CameraB = "camera-b";
  private const string UnknownCamera = "unknown-camera";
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
  public async Task FreeSpaceEqualToReservedDeletesNothing()
  {
    var backend = new FakeBackend { FreeBytes = ReservedBytes };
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
    Assert.All(backend.CameraLocks, l => Assert.True(l.Disposed));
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
  public async Task FreeSpaceUnavailableBeforeCleanupSkipsStorage()
  {
    var backend = new FakeBackend { FreeBytesAvailable = false };
    backend.Storages.Add(NewStorage(ReservedBytes));
    var cleaner = NewCleaner(backend);

    await cleaner.CleanupAsync(CancellationToken.None);

    Assert.Equal(0, backend.LockCalls);
    Assert.Empty(backend.RemovedClipUids);
  }

  [Fact]
  public async Task FreeSpaceUnavailableDuringCleanupStopsWithoutThrowing()
  {
    var clips = new[]
    {
      Candidate(CameraA, retained: true, start: BaseStart),
      Candidate(CameraA, retained: true, start: BaseStart.AddMinutes(1)),
    };
    var backend = new FakeBackend
    {
      FreeBytes = InitialFreeBytes,
      FreedPerRemovedClip = FreedPerClip,
      UnavailableFreeBytesAfterRemovals = 1,
      CandidateSource = (after, _) => Task.FromResult(
        after is null ? clips.ToList() : new List<ClipEvictionCandidate>()),
    };
    backend.Storages.Add(NewStorage(ReservedBytes));
    var cleaner = NewCleaner(backend);

    await cleaner.CleanupAsync(CancellationToken.None);

    Assert.Single(backend.RemovedClipUids);
    Assert.True(backend.LastLock?.Disposed);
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
  public async Task ForeignCamerasAreSkippedAndOwnershipIsCachedPerCamera()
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
    backend.Owned[CameraA] = false;
    backend.Owned[CameraB] = true;
    backend.Storages.Add(NewStorage(ReservedBytes));
    var cleaner = NewCleaner(backend);

    await cleaner.CleanupAsync(CancellationToken.None);

    Assert.Equal(1, backend.OwnershipCalls[CameraA]);
    Assert.Equal(1, backend.OwnershipCalls[CameraB]);
    Assert.Equal(new[] { eligibleClip.ClipUid }, backend.RemovedClipUids);
  }

  [Fact]
  public async Task OwnershipDistinguishesUnknownForeignAndSingleInstanceCameras()
  {
    const string knownCamera = "known-camera";
    var setupCache = new CameraSetupCache(new FixedCameraCfg(knownCamera, NodeId));
    var backend = new ClipSpaceCleanerBackend(null!, null!, setupCache, null!);

    Assert.False(await backend.IsCameraOwnedAsync(UnknownCamera, NodeId, CancellationToken.None));
    Assert.True(await backend.IsCameraOwnedAsync(knownCamera, NodeId, CancellationToken.None));
    Assert.False(await backend.IsCameraOwnedAsync(knownCamera, OtherNodeId, CancellationToken.None));
    Assert.True(await backend.IsCameraOwnedAsync(knownCamera, null, CancellationToken.None));
  }

  [Fact]
  public async Task ActiveRetentionWindowSkipsCameraAndCachesSkipForThePass()
  {
    var activeFirst = Candidate(CameraA, retained: true, start: BaseStart);
    var activeSecond = Candidate(CameraA, retained: true, start: BaseStart.AddMinutes(1));
    var otherCameraClip = Candidate(CameraB, retained: true, start: BaseStart.AddMinutes(2));
    var backend = new FakeBackend
    {
      FreeBytes = InitialFreeBytes,
      FreedPerRemovedClip = 0,
      CandidateSource = (after, _) => Task.FromResult(after is null
        ? new List<ClipEvictionCandidate> { activeFirst, activeSecond, otherCameraClip }
        : new List<ClipEvictionCandidate>()),
    };
    backend.ActiveRetention[CameraA] = true;
    backend.Storages.Add(NewStorage(ReservedBytes));
    var cleaner = NewCleaner(backend);

    await cleaner.CleanupAsync(CancellationToken.None);

    Assert.Equal(1, backend.RetentionCalls[CameraA]);
    Assert.Equal(new[] { otherCameraClip.ClipUid }, backend.RemovedClipUids);
  }

  [Fact]
  public async Task ActiveRetentionWindowIsRecheckedOnNextPass()
  {
    var clip = Candidate(CameraA, retained: true, start: BaseStart);
    var backend = new FakeBackend
    {
      FreeBytes = InitialFreeBytes,
      FreedPerRemovedClip = FreedPerClip,
      CandidateSource = (after, _) => Task.FromResult(after is null
        ? new List<ClipEvictionCandidate> { clip }
        : new List<ClipEvictionCandidate>()),
    };
    backend.ActiveRetention[CameraA] = true;
    backend.Storages.Add(NewStorage(ReservedBytes));
    var cleaner = NewCleaner(backend);

    await cleaner.CleanupAsync(CancellationToken.None);
    Assert.Empty(backend.RemovedClipUids);
    Assert.Equal(1, backend.RetentionCalls[CameraA]);

    backend.ActiveRetention[CameraA] = false;
    await cleaner.CleanupAsync(CancellationToken.None);
    Assert.Equal(new[] { clip.ClipUid }, backend.RemovedClipUids);
    Assert.Equal(2, backend.RetentionCalls[CameraA]);
  }

  [Fact]
  public async Task BusyCameraLockSkipsCameraForTheRestOfThePass()
  {
    var first = Candidate(CameraA, retained: true, start: BaseStart);
    var second = Candidate(CameraA, retained: true, start: BaseStart.AddMinutes(1));
    var backend = new FakeBackend
    {
      FreeBytes = InitialFreeBytes,
      FreedPerRemovedClip = 0,
      CameraLockAvailable = false,
      CandidateSource = (after, _) => Task.FromResult(after is null
        ? new List<ClipEvictionCandidate> { first, second }
        : new List<ClipEvictionCandidate>()),
    };
    backend.Storages.Add(NewStorage(ReservedBytes));
    var cleaner = NewCleaner(backend);

    await cleaner.CleanupAsync(CancellationToken.None);

    Assert.Equal(1, backend.CameraLockCalls);
    Assert.Empty(backend.RemovedClipUids);
    Assert.Equal(0, backend.RetentionCalls.GetValueOrDefault(CameraA));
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
    backend.Owned[CameraA] = false;
    backend.Owned[CameraB] = true;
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

  [Fact]
  public async Task RemovalExceptionReleasesStorageAndCameraLocks()
  {
    var clip = Candidate(CameraA, retained: true, start: BaseStart);
    var backend = new FakeBackend
    {
      FreeBytes = InitialFreeBytes,
      RemoveThrows = _ => true,
      CandidateSource = (after, _) => Task.FromResult(after is null
        ? new List<ClipEvictionCandidate> { clip }
        : new List<ClipEvictionCandidate>()),
    };
    backend.Storages.Add(NewStorage(ReservedBytes));
    var cleaner = NewCleaner(backend);

    await cleaner.CleanupAsync(CancellationToken.None);

    Assert.True(backend.LastLock?.Disposed);
    Assert.All(backend.CameraLocks, l => Assert.True(l.Disposed));
    Assert.Empty(backend.RemovedClipUids);
  }

  [Fact]
  public async Task RemovalExceptionIsSkippedAndNextCandidateIsRemoved()
  {
    var failing = Candidate(CameraA, retained: true, start: BaseStart);
    var next = Candidate(CameraA, retained: true, start: BaseStart.AddMinutes(1));
    var backend = new FakeBackend
    {
      FreeBytes = InitialFreeBytes,
      FreedPerRemovedClip = ReservedBytes,
      RemoveThrows = clip => clip.ClipUid == failing.ClipUid,
      CandidateSource = (after, _) => Task.FromResult(after is null
        ? new List<ClipEvictionCandidate> { failing, next }
        : new List<ClipEvictionCandidate>()),
    };
    backend.Storages.Add(NewStorage(ReservedBytes));
    var cleaner = NewCleaner(backend);

    await cleaner.CleanupAsync(CancellationToken.None);

    Assert.Equal(new[] { failing.ClipUid, next.ClipUid }, backend.AttemptedClipUids);
    Assert.Equal(new[] { next.ClipUid }, backend.RemovedClipUids);
    Assert.True(backend.LastLock?.Disposed);
    Assert.All(backend.CameraLocks, l => Assert.True(l.Disposed));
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
    public int? UnavailableFreeBytesAfterRemovals { get; set; }
    public bool LockAvailable { get; set; } = true;
    public int LockCalls { get; private set; }
    public int CandidateCalls { get; private set; }
    public FakeLock? LastLock { get; private set; }
    public bool CameraLockAvailable { get; set; } = true;
    public int CameraLockCalls { get; private set; }
    public List<FakeLock> CameraLocks { get; } = new();
    public Dictionary<string, bool> Owned { get; } = new();
    public Dictionary<string, int> OwnershipCalls { get; } = new();
    public Dictionary<string, bool> ActiveRetention { get; } = new();
    public Dictionary<string, int> RetentionCalls { get; } = new();
    public ulong FreedPerRemovedClip { get; set; }
    public Func<ClipEvictionCandidate, bool> RemoveResult { get; set; } = _ => true;
    public Func<ClipEvictionCandidate, bool> RemoveThrows { get; set; } = _ => false;
    public Func<ClipEvictionCursor?, CancellationToken, Task<List<ClipEvictionCandidate>>>? CandidateSource { get; set; }
    public List<Guid> AttemptedClipUids { get; } = new();
    public List<Guid> RemovedClipUids { get; } = new();

    public Task<IReadOnlyList<Storage>> GetStoragesAsync(CancellationToken ct) =>
      Task.FromResult<IReadOnlyList<Storage>>(Storages);

    public bool TryGetFreeBytes(string rootPath, out ulong freeBytes)
    {
      if (!FreeBytesAvailable ||
          (UnavailableFreeBytesAfterRemovals is int removals &&
           RemovedClipUids.Count >= removals))
      {
        freeBytes = 0;
        return false;
      }
      freeBytes = FreeBytes;
      return true;
    }

    public Task<IAsyncDisposable?> TryLockStorageAsync(string storageId, CancellationToken ct)
    {
      LockCalls++;
      if (!LockAvailable)
        return Task.FromResult<IAsyncDisposable?>(null);
      LastLock = new FakeLock();
      return Task.FromResult<IAsyncDisposable?>(LastLock);
    }

    public Task<IAsyncDisposable?> TryLockCameraAsync(string cameraId, CancellationToken ct)
    {
      CameraLockCalls++;
      if (!CameraLockAvailable)
        return Task.FromResult<IAsyncDisposable?>(null);
      var cameraLock = new FakeLock();
      CameraLocks.Add(cameraLock);
      return Task.FromResult<IAsyncDisposable?>(cameraLock);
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

    public Task<bool> IsCameraOwnedAsync(string cameraId, string? ownServerId, CancellationToken ct)
    {
      OwnershipCalls[cameraId] = OwnershipCalls.GetValueOrDefault(cameraId) + 1;
      return Task.FromResult(Owned.GetValueOrDefault(cameraId, true));
    }

    public Task<bool> HasActiveRetentionWindowAsync(string cameraId, CancellationToken ct)
    {
      RetentionCalls[cameraId] = RetentionCalls.GetValueOrDefault(cameraId) + 1;
      return Task.FromResult(ActiveRetention.GetValueOrDefault(cameraId, false));
    }

    public Task<bool> RemoveClipAsync(Storage storage, ClipEvictionCandidate clip, CancellationToken ct)
    {
      AttemptedClipUids.Add(clip.ClipUid);
      if (RemoveThrows(clip))
        throw new InvalidOperationException("simulated removal failure");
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

  private sealed class FixedCameraCfg(string cameraId, string serverId) : CfgService.CfgServiceClient(
    DaprClient.CreateInvocationInvoker("no-such-cfg"))
  {
    public override AsyncUnaryCall<GetDeviceResponse> GetDeviceAsync(
      GetDeviceRequest request, CallOptions options)
    {
      var found = request.Id == cameraId;
      var answer = new GetDeviceResponse { Found = found };
      if (found)
      {
        answer.Device = new Device
        {
          Summary = new DeviceSummary { Id = cameraId, Kind = "camera", Enabled = true },
          Camera = new CfgSetup { CameraId = cameraId, ServerId = serverId },
        };
      }
      return new AsyncUnaryCall<GetDeviceResponse>(
        Task.FromResult(answer), Task.FromResult(new Metadata()),
        () => Status.DefaultSuccess, () => [], () => { });
    }
  }
}
