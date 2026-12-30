using Grpc.Core;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Vms.Cfg;
using VmsDb;

namespace VmsCfg.Tests;

[Collection("VmsCfgPostgres")]
public sealed class SiteBackupPostgresTests
{
  private static readonly string? Dsn = Environment.GetEnvironmentVariable("VMS_CFG_TEST_DSN");
  private const string PeriodA = "p7-10";
  private const string PeriodB = "p7-11";
  private const string Target = "/srv/treealarm/backups";
  private const string OtherTarget = "/srv/treealarm/other";
  private static readonly TimeSpan PrepareBudget = TimeSpan.FromMilliseconds(400);
  private static readonly TimeSpan AckTtl = TimeSpan.FromSeconds(30);

  private sealed class SharedStore
  {
    public readonly object Lock = new();
    public string? Signal { get; set; }
    public string? Ack { get; set; }
    public List<string> Calls { get; } = [];
    public bool FailSet { get; set; }
    public string? FailSetPhase { get; set; }
    public bool FailReadAck { get; set; }
    public bool AutoAck { get; set; } = true;
    public string? ForcedAckPhase { get; set; }
    public DateTime? AckExpiresAt { get; set; }

    public void SetAck(ulong version, Guid attempt, string phase = MapBarrierAck.Drained,
      int participants = 1, DateTime? expiresAt = null, string? reason = null)
    {
      lock (Lock)
      {
        Ack = new MapBarrierAck(version, attempt.ToString(), phase, participants,
          expiresAt ?? DateTime.UtcNow.AddSeconds(30), reason).ToJson();
      }
    }
  }

  private sealed class FakePublisher(SharedStore store) : IMaintenanceStatePublisher
  {
    public Task SetAsync(MaintenanceSignal signal, CancellationToken ct)
    {
      lock (store.Lock)
      {
        store.Calls.Add($"set:{signal.Version}:{signal.Phase}");
        if (store.FailSet || (store.FailSetPhase is not null && signal.Phase == store.FailSetPhase))
          throw new InvalidOperationException("state store down");
        store.Signal = signal.ToJson();
        if (store.AutoAck)
        {
          var phase = store.ForcedAckPhase ?? MapBarrierAck.Drained;
          var reason = phase == MapBarrierAck.Aborted ? "replica violated the barrier" : null;
          store.Ack = new MapBarrierAck(signal.Version, signal.AttemptId, phase, 1,
            store.AckExpiresAt ?? DateTime.UtcNow.Add(AckTtl), reason).ToJson();
        }
      }
      return Task.CompletedTask;
    }

    public Task ClearAsync(ulong version, CancellationToken ct)
    {
      lock (store.Lock)
      {
        store.Calls.Add($"clear:{version}");
        store.Signal = null;
      }
      return Task.CompletedTask;
    }

    public Task<string?> ReadMapAckAsync(CancellationToken ct)
    {
      lock (store.Lock)
      {
        if (store.FailReadAck) throw new IOException("state store down");
        return Task.FromResult(store.Ack);
      }
    }
  }

  private sealed class Fixture : IAsyncDisposable
  {
    public required NpgsqlDataSource Source { get; init; }
    public required IDbContextFactory<VmsCfgDbContext> Factory { get; init; }
    public required SharedStore Store { get; init; }
    public required SiteBackupService Backup { get; init; }
    public ValueTask DisposeAsync() => Source.DisposeAsync();

    /// <summary>A second process of the same service: own in-memory state, shared database and store.</summary>
    public SiteBackupService NewReplica()
    {
      var service = new SiteBackupService(Factory, new FakePublisher(Store),
        NullLogger<SiteBackupService>.Instance)
      {
        PrepareTimeout = PrepareBudget,
      };
      return service;
    }
  }

  private static async Task<Fixture> OpenAsync()
  {
    PostgresFactAttribute.RequireDsn();
    await using (var migrationSource = new NpgsqlDataSourceBuilder(Dsn).Build())
    {
      await new VmsDbMigrator(migrationSource, "VmsCfgTest", AppContext.BaseDirectory,
        "hashtext('ta_vms_schema_migrations')").MigrateAsync();
    }
    var source = new NpgsqlDataSourceBuilder(Dsn).Build();
    var options = new DbContextOptionsBuilder<VmsCfgDbContext>().UseNpgsql(source).Options;
    var factory = new PooledDbContextFactory<VmsCfgDbContext>(options);
    await using (var db = await factory.CreateDbContextAsync())
    {
      await db.Database.ExecuteSqlRawAsync("DELETE FROM backup_runs;");
      await db.Database.ExecuteSqlRawAsync("""
        UPDATE backup_settings SET enabled = false, period_days = 7, target_path = '',
          target_verified_at = NULL, updated_at = now(),
          executor_state = 'unknown', executor_detail = '', executor_checked_at = NULL,
          target_state = 'not_configured', target_detail = '', target_checked_at = NULL,
          verified_path = '' WHERE id = 1;
        """);
      await db.Database.ExecuteSqlRawAsync("""
        UPDATE maintenance_state SET active = false, token = NULL, reason = '', started_at = NULL,
          expires_at = NULL, version = 0, attempt_id = NULL, phase = 'released',
          confirmed_at = NULL, confirmation_lost_at = NULL WHERE id = 1;
        """);
    }
    var store = new SharedStore();
    var backup = new SiteBackupService(factory, new FakePublisher(store), NullLogger<SiteBackupService>.Instance)
    {
      PrepareTimeout = PrepareBudget,
    };
    return new Fixture { Source = source, Factory = factory, Store = store, Backup = backup };
  }

  private static async Task ReportReadyAsync(
    SiteBackupService backup, string path, string targetState = BackupStates.TargetVerified,
    string targetDetail = "", string executorState = BackupStates.ExecutorReady)
  {
    await backup.ReportExecutorAsync(new BackupExecutorReport
    {
      State = executorState,
      Detail = "",
      TargetPath = path,
      TargetState = targetState,
      TargetDetail = targetDetail,
      CheckedAt = Google.Protobuf.WellKnownTypes.Timestamp.FromDateTime(DateTime.UtcNow),
    }, default);
  }

  private static async Task<string> BeginClaimAsync(
    SiteBackupService backup, string periodKey, Guid? attemptId = null)
  {
    var attempt = attemptId ?? Guid.NewGuid();
    var claim = await backup.BeginPeriodAsync(periodKey, attempt.ToString(), default);
    Assert.True(claim.Claimed, claim.Reason);
    return attempt.ToString();
  }

  private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 4000)
  {
    var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
    while (!condition())
    {
      if (DateTime.UtcNow > deadline)
        throw new TimeoutException("condition was not reached in time");
      await Task.Delay(10);
    }
  }

  [PostgresFact]
  public async Task Startup_migration_guard_accepts_an_empty_database_without_maintenance_state()
  {
    PostgresFactAttribute.RequireDsn();
    var database = "ta_maint_guard_" + Guid.NewGuid().ToString("N")[..12];
    var adminBuilder = new NpgsqlConnectionStringBuilder(Dsn) { Database = "postgres", Pooling = false };
    await using (var admin = new NpgsqlConnection(adminBuilder.ConnectionString))
    {
      await admin.OpenAsync();
      await using var create = new NpgsqlCommand($"CREATE DATABASE {database};", admin);
      await create.ExecuteNonQueryAsync();
    }
    try
    {
      var builder = new NpgsqlConnectionStringBuilder(Dsn) { Database = database, Pooling = false };
      await using var source = new NpgsqlDataSourceBuilder(builder.ConnectionString).Build();
      var migrations = 0;
      await SiteBackupService.RunStartupMigrationAsync(source, _ =>
      {
        migrations++;
        return Task.CompletedTask;
      }, NullLogger.Instance, CancellationToken.None);
      Assert.Equal(1, migrations);
    }
    finally
    {
      await using var admin = new NpgsqlConnection(adminBuilder.ConnectionString);
      await admin.OpenAsync();
      await using var drop = new NpgsqlCommand($"DROP DATABASE IF EXISTS {database} WITH (FORCE);", admin);
      await drop.ExecuteNonQueryAsync();
    }
  }

  [PostgresFact]
  public async Task Backup_settings_validate_period_and_require_task_verified_executor_and_target()
  {
    await using var fixture = await OpenAsync();

    // Nothing can be enabled before the task reports a ready executor and a verified target:
    // VmsCfg no longer probes the path from its own process identity.
    var refused = await Assert.ThrowsAsync<RpcException>(() =>
      fixture.Backup.UpdateSettingsAsync(true, 7, Target, default));
    Assert.Equal(StatusCode.FailedPrecondition, refused.StatusCode);
    Assert.Contains("executor", refused.Status.Detail);

    await ReportReadyAsync(fixture.Backup, Target);
    var saved = await fixture.Backup.UpdateSettingsAsync(true, 7, Target, default);
    Assert.True(saved.Enabled);
    Assert.Equal(7, saved.PeriodDays);
    Assert.True(saved.TargetVerified);
    Assert.NotNull(saved.TargetVerifiedAt);
    Assert.Equal(BackupStates.ExecutorReady, saved.ExecutorState);
    Assert.Equal(BackupStates.TargetVerified, saved.TargetState);
    Assert.True(saved.Ready);

    await Assert.ThrowsAsync<RpcException>(() =>
      fixture.Backup.UpdateSettingsAsync(true, 0, Target, default));
    await Assert.ThrowsAsync<RpcException>(() =>
      fixture.Backup.UpdateSettingsAsync(true, 366, Target, default));
    await Assert.ThrowsAsync<RpcException>(() =>
      fixture.Backup.UpdateSettingsAsync(true, 7, "  ", default));

    // A changed path loses the previous verification and must be verified by the task again.
    var changed = await fixture.Backup.UpdateSettingsAsync(false, 7, OtherTarget, default);
    Assert.False(changed.Enabled);
    Assert.False(changed.TargetVerified);
    Assert.Equal(BackupStates.TargetUnverified, changed.TargetState);
    var refusedUnverified = await Assert.ThrowsAsync<RpcException>(() =>
      fixture.Backup.UpdateSettingsAsync(true, 7, OtherTarget, default));
    Assert.Equal(StatusCode.FailedPrecondition, refusedUnverified.StatusCode);
    Assert.Contains("not verified", refusedUnverified.Status.Detail);
  }

  [PostgresFact]
  public async Task Executor_report_updates_only_the_current_target_path()
  {
    await using var fixture = await OpenAsync();
    await fixture.Backup.UpdateSettingsAsync(false, 7, Target, default);

    await ReportReadyAsync(fixture.Backup, OtherTarget);
    var other = await fixture.Backup.GetSettingsAsync(default);
    Assert.Equal(BackupStates.TargetUnverified, other.TargetState);
    Assert.False(other.TargetVerified);

    await ReportReadyAsync(fixture.Backup, Target);
    await ReportReadyAsync(fixture.Backup, Target, BackupStates.TargetError,
      "target is read-only", BackupStates.ExecutorReady);
    var broken = await fixture.Backup.GetSettingsAsync(default);
    Assert.Equal(BackupStates.TargetError, broken.TargetState);
    Assert.Equal("target is read-only", broken.TargetDetail);
    Assert.False(broken.TargetVerified);
    Assert.False(broken.Ready);
    await Assert.ThrowsAsync<RpcException>(() =>
      fixture.Backup.UpdateSettingsAsync(true, 7, Target, default));

    await ReportReadyAsync(fixture.Backup, Target, BackupStates.TargetVerified, "",
      BackupStates.ExecutorUnsupported);
    var unsupported = await fixture.Backup.GetSettingsAsync(default);
    Assert.Equal(BackupStates.ExecutorUnsupported, unsupported.ExecutorState);
    Assert.False(unsupported.Ready);
    var refused = await Assert.ThrowsAsync<RpcException>(() =>
      fixture.Backup.UpdateSettingsAsync(true, 7, Target, default));
    Assert.Equal(StatusCode.FailedPrecondition, refused.StatusCode);
    Assert.Contains("unsupported", refused.Status.Detail);
  }

  [PostgresFact]
  public async Task A_backup_period_is_claimed_once_per_attempt_and_completed_idempotently()
  {
    await using var fixture = await OpenAsync();

    var attemptA = Guid.NewGuid().ToString();
    var first = await fixture.Backup.BeginPeriodAsync(PeriodA, attemptA, default);
    Assert.True(first.Claimed);
    Assert.Equal(attemptA, first.AttemptId);
    // A retry of the same attempt after a lost response finds its own running claim.
    var retry = await fixture.Backup.BeginPeriodAsync(PeriodA, attemptA, default);
    Assert.True(retry.Claimed);
    Assert.Equal(attemptA, retry.AttemptId);
    var second = await fixture.Backup.BeginPeriodAsync(PeriodA, Guid.NewGuid().ToString(), default);
    Assert.False(second.Claimed);
    Assert.Contains("running", second.Reason);
    await Assert.ThrowsAsync<RpcException>(() =>
      fixture.Backup.BeginPeriodAsync(PeriodA, "not-a-uuid", default));

    var statusWhileRunning = await fixture.Backup.GetStatusAsync(default);
    Assert.Equal(PeriodA, statusWhileRunning.LastAttempt.PeriodKey);
    Assert.Equal(DbBackupRun.Running, statusWhileRunning.LastAttempt.State);
    Assert.Equal(attemptA, statusWhileRunning.LastAttempt.AttemptId);

    // A success cannot be recorded without a confirmed barrier.
    var noBarrier = await fixture.Backup.CompletePeriodAsync(
      PeriodA, attemptA, true, "/store/a.tvmb", "", default);
    Assert.False(noBarrier.Success);
    Assert.Contains("barrier", noBarrier.Message);

    await ReportReadyAsync(fixture.Backup, Target);
    var pause = await fixture.Backup.BeginMaintenanceAsync(30, "backup", attemptA, default);
    Assert.True(pause.Active);
    Assert.True(pause.Confirmed);
    Assert.Equal(BackupStates.PhaseActive, pause.Phase);
    Assert.True(pause.Version > 0);
    Assert.True((await fixture.Backup.EndMaintenanceAsync(pause.Token, pause.Version, default)).Success);

    // A late completion from another attempt changes nothing.
    var wrongAttempt = await fixture.Backup.CompletePeriodAsync(
      PeriodA, Guid.NewGuid().ToString(), true, "/store/a.tvmb", "", default);
    Assert.False(wrongAttempt.Success);
    Assert.Contains("belongs to attempt", wrongAttempt.Message);

    var completed = await fixture.Backup.CompletePeriodAsync(
      PeriodA, attemptA, true, "/store/a.tvmb", "", default);
    Assert.True(completed.Success);
    // Repeating the same result is idempotent; a different result is refused.
    Assert.True((await fixture.Backup.CompletePeriodAsync(
      PeriodA, attemptA, true, "/store/a.tvmb", "", default)).Success);
    Assert.False((await fixture.Backup.CompletePeriodAsync(
      PeriodA, attemptA, false, "", "changed", default)).Success);

    var done = await fixture.Backup.BeginPeriodAsync(PeriodA, Guid.NewGuid().ToString(), default);
    Assert.False(done.Claimed);
    Assert.Contains("already has a successful copy", done.Reason);
    var status = await fixture.Backup.GetStatusAsync(default);
    Assert.Equal(PeriodA, status.LastSuccessPeriodKey);
    Assert.Equal("/store/a.tvmb", status.LastSuccessBundlePath);
    Assert.NotNull(status.LastSuccessAt);

    // A failed period may be retried with a new attempt; its failure does not replace the last success.
    var attemptB1 = await BeginClaimAsync(fixture.Backup, PeriodB);
    Assert.True((await fixture.Backup.CompletePeriodAsync(
      PeriodB, attemptB1, false, "", "disk full", default)).Success);
    status = await fixture.Backup.GetStatusAsync(default);
    Assert.Equal(PeriodA, status.LastSuccessPeriodKey);
    Assert.Equal(DbBackupRun.Failed, status.LastAttempt.State);
    Assert.Equal("disk full", status.LastAttempt.Error);

    var attemptB2 = await BeginClaimAsync(fixture.Backup, PeriodB);
    Assert.NotEqual(attemptB1, attemptB2);
    // The superseded attempt cannot complete the reclaimed period.
    Assert.False((await fixture.Backup.CompletePeriodAsync(
      PeriodB, attemptB1, true, "/store/b.tvmb", "", default)).Success);
    var pauseB = await fixture.Backup.BeginMaintenanceAsync(30, "backup", attemptB2, default);
    await fixture.Backup.EndMaintenanceAsync(pauseB.Token, pauseB.Version, default);
    Assert.True((await fixture.Backup.CompletePeriodAsync(
      PeriodB, attemptB2, true, "/store/b.tvmb", "", default)).Success);
    status = await fixture.Backup.GetStatusAsync(default);
    Assert.Equal(PeriodB, status.LastSuccessPeriodKey);
    Assert.Equal("/store/b.tvmb", status.LastSuccessBundlePath);
  }

  [PostgresFact]
  public async Task A_stale_running_period_can_be_reclaimed_after_a_restart()
  {
    await using var fixture = await OpenAsync();
    const string stalePeriod = "p7-12";
    var staleAttempt = Guid.NewGuid();
    await using (var cmd = fixture.Source.CreateCommand("""
      INSERT INTO backup_runs (period_key, state, started_at, attempt_id)
      VALUES ($1, 'running', now() - interval '3 hours', $2);
      """))
    {
      cmd.Parameters.AddWithValue(stalePeriod);
      cmd.Parameters.AddWithValue(staleAttempt);
      await cmd.ExecuteNonQueryAsync();
    }

    var replacement = Guid.NewGuid().ToString();
    var claim = await fixture.Backup.BeginPeriodAsync(stalePeriod, replacement, default);

    Assert.True(claim.Claimed);
    Assert.Equal(replacement, claim.AttemptId);
    var stale = await fixture.Backup.CompletePeriodAsync(
      stalePeriod, staleAttempt.ToString(), false, "", "late", default);
    Assert.False(stale.Success);
  }

  [PostgresFact]
  public async Task Independent_writes_run_concurrently_and_are_drained_by_the_barrier()
  {
    await using var fixture = await OpenAsync();
    var replicaB = fixture.NewReplica();
    await ReportReadyAsync(fixture.Backup, Target);
    var attempt = await BeginClaimAsync(fixture.Backup, PeriodA);

    // Two independent writes on two replicas are both inside at the same time: the old global
    // semaphore serialised them even outside a backup.
    var entered1 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var entered2 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var write1 = fixture.Backup.RunWriteAsync(async () =>
    {
      entered1.SetResult();
      await release.Task;
      return 1;
    }, default);
    var write2 = replicaB.RunWriteAsync(async () =>
    {
      entered2.SetResult();
      await release.Task;
      return 2;
    }, default);
    await Task.WhenAny(entered1.Task, Task.Delay(2000));
    await Task.WhenAny(entered2.Task, Task.Delay(2000));
    Assert.True(entered1.Task.IsCompleted && entered2.Task.IsCompleted,
      "independent writes waited for each other");

    var beginTask = fixture.Backup.BeginMaintenanceAsync(30, "backup", attempt, default);
    await WaitUntilAsync(() => fixture.Store.Calls.Any(c => c.StartsWith("set:", StringComparison.Ordinal)));
    await Task.Delay(150);
    Assert.False(beginTask.IsCompleted, "the barrier started while a write was still in flight");

    release.SetResult();
    Assert.Equal(1, await write1);
    Assert.Equal(2, await write2);
    var pause = await beginTask;
    Assert.True(pause.Active);
    Assert.True(pause.Confirmed);

    // A new write on either replica is refused while the pause is active, without a warm cache.
    var rejected = await Assert.ThrowsAsync<RpcException>(() =>
      replicaB.RunWriteAsync(() => Task.FromResult(true), default));
    Assert.Equal(StatusCode.FailedPrecondition, rejected.StatusCode);
    Assert.True(await replicaB.IsMaintenanceActiveAsync(default));

    // Any replica can end the pause by token and version.
    Assert.True((await replicaB.EndMaintenanceAsync(pause.Token, pause.Version, default)).Success);
    Assert.True(await replicaB.RunWriteAsync(() => Task.FromResult(true), default));
  }

  [PostgresFact]
  public async Task Barrier_aborts_without_confirmation_and_leaves_no_pause()
  {
    await using var fixture = await OpenAsync();
    await ReportReadyAsync(fixture.Backup, Target);
    var attempt = await BeginClaimAsync(fixture.Backup, PeriodA);
    fixture.Store.AutoAck = false;

    var ex = await Assert.ThrowsAsync<RpcException>(() =>
      fixture.Backup.BeginMaintenanceAsync(30, "backup", attempt, default));
    Assert.Equal(StatusCode.Unavailable, ex.StatusCode);
    Assert.Contains("not confirmed", ex.Status.Detail);
    Assert.False(await fixture.Backup.IsMaintenanceActiveAsync(default));
    Assert.True(await fixture.Backup.RunWriteAsync(() => Task.FromResult(true), default));
    Assert.Contains(fixture.Store.Calls, c => c.StartsWith("clear:", StringComparison.Ordinal));
    Assert.False((await fixture.Backup.CompletePeriodAsync(
      PeriodA, attempt, true, "/store/a.tvmb", "", default)).Success);

    // An explicit abort from the map owner is reported as such.
    fixture.Store.AutoAck = true;
    fixture.Store.ForcedAckPhase = MapBarrierAck.Aborted;
    var aborted = await Assert.ThrowsAsync<RpcException>(() =>
      fixture.Backup.BeginMaintenanceAsync(30, "backup", attempt, default));
    Assert.Equal(StatusCode.Aborted, aborted.StatusCode);

    // A pause that cannot be published is rolled back.
    fixture.Store.ForcedAckPhase = null;
    fixture.Store.FailSet = true;
    var ex2 = await Assert.ThrowsAsync<RpcException>(() =>
      fixture.Backup.BeginMaintenanceAsync(30, "backup", attempt, default));
    Assert.Equal(StatusCode.Unavailable, ex2.StatusCode);
    Assert.False(await fixture.Backup.IsMaintenanceActiveAsync(default));
  }

  [PostgresFact]
  public async Task A_failed_active_publication_rolls_the_pause_and_the_attempt_back()
  {
    await using var fixture = await OpenAsync();
    await ReportReadyAsync(fixture.Backup, Target);
    var attempt = await BeginClaimAsync(fixture.Backup, PeriodA);
    fixture.Store.FailSetPhase = BackupStates.PhaseActive;

    var ex = await Assert.ThrowsAsync<RpcException>(() =>
      fixture.Backup.BeginMaintenanceAsync(30, "backup", attempt, default));

    Assert.Equal(StatusCode.Unavailable, ex.StatusCode);
    Assert.False(await fixture.Backup.IsMaintenanceActiveAsync(default));
    Assert.True(await fixture.Backup.RunWriteAsync(() => Task.FromResult(true), default));
    await using (var db = await fixture.Factory.CreateDbContextAsync())
    {
      var run = await db.BackupRuns.AsNoTracking().SingleAsync(r => r.PeriodKey == PeriodA);
      Assert.False(run.BarrierConfirmed);
    }
    Assert.False((await fixture.Backup.CompletePeriodAsync(
      PeriodA, attempt, true, "/store/a.tvmb", "", default)).Success);
  }

  [PostgresFact]
  public async Task Stale_end_cannot_clear_a_newer_pause_or_its_signal()
  {
    await using var fixture = await OpenAsync();
    await ReportReadyAsync(fixture.Backup, Target);
    var attempt = await BeginClaimAsync(fixture.Backup, PeriodA);

    var pauseA = await fixture.Backup.BeginMaintenanceAsync(30, "first", attempt, default);
    Assert.True((await fixture.Backup.EndMaintenanceAsync(pauseA.Token, pauseA.Version, default)).Success);

    var pauseB = await fixture.Backup.BeginMaintenanceAsync(30, "second", attempt, default);
    Assert.True(pauseB.Version > pauseA.Version);
    var signalB = fixture.Store.Signal;

    // A late End of A with its own token and version changes neither the row nor B's signal.
    var staleToken = await fixture.Backup.EndMaintenanceAsync(pauseA.Token, pauseA.Version, default);
    Assert.False(staleToken.Success);
    Assert.Equal(signalB, fixture.Store.Signal);
    Assert.True(await fixture.Backup.IsMaintenanceActiveAsync(default));
    // Even B's token with the old version is refused.
    Assert.False((await fixture.Backup.EndMaintenanceAsync(pauseB.Token, pauseA.Version, default)).Success);
    Assert.Equal(signalB, fixture.Store.Signal);
    // Repeating B's own end is idempotent and does not publish another clear.
    Assert.True((await fixture.Backup.EndMaintenanceAsync(pauseB.Token, pauseB.Version, default)).Success);
    var clearsBefore = fixture.Store.Calls.Count(c => c.StartsWith("clear:", StringComparison.Ordinal));
    Assert.True((await fixture.Backup.EndMaintenanceAsync(pauseB.Token, pauseB.Version, default)).Success);
    Assert.Equal(clearsBefore, fixture.Store.Calls.Count(c => c.StartsWith("clear:", StringComparison.Ordinal)));
  }

  [PostgresFact]
  public async Task An_expired_pause_does_not_block_writes_and_clears_its_own_version()
  {
    await using var fixture = await OpenAsync();
    var oldToken = Guid.NewGuid();
    await using (var cmd = fixture.Source.CreateCommand("""
      UPDATE maintenance_state SET active = true, token = $1, version = 7, phase = 'active',
        reason = 'old', started_at = now() - interval '10 minutes', expires_at = now() - interval '1 minute'
      WHERE id = 1;
      """))
    {
      cmd.Parameters.AddWithValue(oldToken);
      await cmd.ExecuteNonQueryAsync();
    }

    Assert.False(await fixture.Backup.IsMaintenanceActiveAsync(default));
    Assert.True(await fixture.Backup.RunWriteAsync(() => Task.FromResult(true), default));
    var state = await fixture.Backup.GetMaintenanceAsync(default);
    Assert.False(state.Active);
    Assert.Equal((ulong)7, state.Version);
    Assert.Contains("clear:7", fixture.Store.Calls);

    // A stale End of the expired pause after a new pause took over changes nothing.
    await ReportReadyAsync(fixture.Backup, Target);
    var attempt = await BeginClaimAsync(fixture.Backup, PeriodA);
    var fresh = await fixture.Backup.BeginMaintenanceAsync(30, "fresh", attempt, default);
    Assert.True(fresh.Version > 7);
    var signal = fixture.Store.Signal;
    Assert.False((await fixture.Backup.EndMaintenanceAsync(oldToken.ToString(), 7, default)).Success);
    Assert.Equal(signal, fixture.Store.Signal);
    Assert.True(await fixture.Backup.IsMaintenanceActiveAsync(default));
  }

  [PostgresFact]
  public async Task Lost_confirmation_during_export_invalidates_the_attempt()
  {
    await using var fixture = await OpenAsync();
    await ReportReadyAsync(fixture.Backup, Target);
    var attempt = await BeginClaimAsync(fixture.Backup, PeriodA);
    var pause = await fixture.Backup.BeginMaintenanceAsync(30, "backup", attempt, default);

    // The map confirmation disappears (state key lost or the owner failed).
    fixture.Store.Ack = null;
    var observed = await fixture.Backup.GetMaintenanceAsync(default);
    Assert.True(observed.Active);
    Assert.False(observed.Confirmed);
    Assert.True(observed.ConfirmationLost);
    // A known pause is not lifted by a read error either.
    fixture.Store.FailReadAck = true;
    Assert.True(await fixture.Backup.IsMaintenanceActiveAsync(default));
    await Assert.ThrowsAsync<RpcException>(() =>
      fixture.Backup.RunWriteAsync(() => Task.FromResult(true), default));

    await fixture.Backup.EndMaintenanceAsync(pause.Token, pause.Version, default);
    var completed = await fixture.Backup.CompletePeriodAsync(
      PeriodA, attempt, true, "/store/a.tvmb", "", default);
    Assert.False(completed.Success);
    Assert.Contains("barrier", completed.Message);

    // A state-store read error alone does not mark the attempt lost during the grace period;
    // once the lease and grace have passed it does.
    fixture.Store.FailReadAck = false;
    await fixture.Backup.UpdateSettingsAsync(false, 7, Target, default);
    var attempt2 = await BeginClaimAsync(fixture.Backup, PeriodB);
    var pause2 = await fixture.Backup.BeginMaintenanceAsync(30, "backup", attempt2, default);
    fixture.Store.FailReadAck = true;
    var start = DateTime.UtcNow;
    await fixture.Backup.MonitorOnceAsync(start, default);
    await fixture.Backup.MonitorOnceAsync(start.AddSeconds(1), default);
    var stillConfirmed = await fixture.Backup.GetSettingsAsync(default);
    Assert.True(stillConfirmed.Ready);
    await fixture.Backup.MonitorOnceAsync(
      start + SiteBackupService.AckLease + TimeSpan.FromSeconds(3), default);
    await using (var db = await fixture.Factory.CreateDbContextAsync())
    {
      var run = await db.BackupRuns.AsNoTracking().SingleAsync(r => r.PeriodKey == PeriodB);
      Assert.False(run.BarrierConfirmed);
    }
    await fixture.Backup.EndMaintenanceAsync(pause2.Token, pause2.Version, default);
    Assert.False((await fixture.Backup.CompletePeriodAsync(
      PeriodB, attempt2, true, "/store/b.tvmb", "", default)).Success);
  }

  [PostgresFact]
  public async Task Confirmation_lease_must_be_fresh_for_the_same_version_and_attempt()
  {
    await using var fixture = await OpenAsync();
    await ReportReadyAsync(fixture.Backup, Target);
    var attempt = await BeginClaimAsync(fixture.Backup, PeriodA);
    fixture.Store.AutoAck = false;
    fixture.Backup.PrepareTimeout = TimeSpan.FromSeconds(2);

    var begin = fixture.Backup.BeginMaintenanceAsync(30, "backup", attempt, default);
    await WaitUntilAsync(() =>
    {
      lock (fixture.Store.Lock) return fixture.Store.Signal is not null;
    });
    var signal = MaintenanceSignal.TryParse(fixture.Store.Signal)!;
    // Wrong attempt and expired leases do not confirm.
    fixture.Store.SetAck(signal.Version, Guid.NewGuid());
    await Task.Delay(80);
    fixture.Store.SetAck(signal.Version, Guid.Parse(attempt),
      expiresAt: DateTime.UtcNow.AddSeconds(-1));
    await Task.Delay(80);
    fixture.Store.SetAck(signal.Version, Guid.Parse(attempt));
    var pause = await begin;
    Assert.True(pause.Confirmed);
    Assert.Equal(signal.Version, pause.Version);
  }
}
