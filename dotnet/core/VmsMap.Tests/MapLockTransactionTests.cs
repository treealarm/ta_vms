using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using VmsMap.Db;

namespace VmsMap.Tests;

// A transaction-scoped advisory lock protects nothing outside its transaction: PostgreSQL releases
// it with the statement that took it. These tests pin the boundary a writer has to keep — the lock
// is refused when no transaction is open, it is held until commit or rollback, and a cancelled
// acquisition leaves nothing behind. The locks and `pg_locks` are only observable on PostgreSQL, so
// the tests skip without VMS_MAP_TEST_DSN, as the other spatial tests do.
[Collection("postgis")]
public class MapLockTransactionTests
{
  private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

  [Fact]
  public async Task AnAdvisoryLockOutsideATransactionIsRefused()
  {
    await using var race = await MapRace.OpenAsync(fresh: true);
    if (race is null)
      return;

    var error = await Assert.ThrowsAsync<InvalidOperationException>(
      () => MapLocks.AcquireCameraStateAsync(race.First));

    Assert.Contains("transaction", error.Message, StringComparison.OrdinalIgnoreCase);
    Assert.Equal(0, await race.AdvisoryLocksAsync(MapLocks.CameraState, granted: true));
  }

  [Fact]
  public async Task ALockIsHeldUntilCommitAndTheOtherReplicaWaits()
  {
    await using var race = await MapRace.OpenAsync(fresh: true);
    if (race is null)
      return;

    await using var first = await race.First.Database.BeginTransactionAsync();
    await MapLocks.AcquireAlarmAsync(race.First);
    Assert.Equal(1, await race.AdvisoryLocksAsync(MapLocks.Alarm, granted: true));

    var second = Task.Run(async () =>
    {
      await using var tx = await race.Second.Database.BeginTransactionAsync();
      await MapLocks.AcquireAlarmAsync(race.Second);
      await tx.CommitAsync();
    });

    // The second replica is queued on this exact key, not on a row or anything else.
    Assert.True(await race.WaitForAdvisoryWaiterAsync(MapLocks.Alarm, Timeout));

    await first.CommitAsync();
    await second.WaitAsync(Timeout);

    Assert.Equal(0, await race.AdvisoryLocksAsync(MapLocks.Alarm, granted: true));
  }

  [Fact]
  public async Task RollbackReleasesTheLockForTheWaitingReplica()
  {
    await using var race = await MapRace.OpenAsync(fresh: true);
    if (race is null)
      return;

    await using var first = await race.First.Database.BeginTransactionAsync();
    await MapLocks.AcquireAlarmAsync(race.First);

    var second = Task.Run(async () =>
    {
      await using var tx = await race.Second.Database.BeginTransactionAsync();
      await MapLocks.AcquireAlarmAsync(race.Second);
      await tx.CommitAsync();
    });

    Assert.True(await race.WaitForAdvisoryWaiterAsync(MapLocks.Alarm, Timeout));

    await first.RollbackAsync();
    await second.WaitAsync(Timeout);

    Assert.Equal(0, await race.AdvisoryLocksAsync(MapLocks.Alarm, granted: true));
  }

  [Fact]
  public async Task TheGlobalCameraStateKeyDoesNotConflictWithAPerObjectKey()
  {
    await using var race = await MapRace.OpenAsync(fresh: true);
    if (race is null)
      return;

    // A hypothetical per-object key, as a narrowed camera-state would use. The test holds it the
    // way a single-object writer would; the point is what it does against the real global key.
    var perObject = $"ta_map_camera_state:{Guid.NewGuid()}";
    var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

    await using var global = await race.First.Database.BeginTransactionAsync();
    await MapLocks.AcquireCameraStateAsync(race.First);

    var single = Task.Run(async () =>
    {
      await using var tx = await race.Second.Database.BeginTransactionAsync();
      await race.Second.Database.ExecuteSqlInterpolatedAsync(
        $"SELECT pg_advisory_xact_lock(hashtext({perObject}));");
      held.TrySetResult();
      await release.Task;
      await tx.RollbackAsync();
    });

    // If the two keys conflicted, this would hang until the command timeout and the test would fail.
    await held.Task.WaitAsync(Timeout);
    Assert.Equal(1, await race.AdvisoryLocksAsync(MapLocks.CameraState, granted: true));
    Assert.Equal(1, await race.AdvisoryLocksAsync(perObject, granted: true));

    release.TrySetResult();
    await single.WaitAsync(Timeout);
  }

  [Fact]
  public async Task ACancelledAcquisitionTakesNoLock()
  {
    await using var race = await MapRace.OpenAsync(fresh: true);
    if (race is null)
      return;

    await using var tx = await race.First.Database.BeginTransactionAsync();
    using var cancelled = new CancellationTokenSource();
    cancelled.Cancel();

    await Assert.ThrowsAnyAsync<OperationCanceledException>(
      () => MapLocks.AcquireDevicePlacementAsync(race.First, "camera-1", cancelled.Token));

    Assert.Equal(
      0,
      await race.AdvisoryLocksAsync(
        $"ta_map_device_placement:camera-1", granted: true));
  }
}
