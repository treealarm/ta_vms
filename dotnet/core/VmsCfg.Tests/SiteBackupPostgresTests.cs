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

  private sealed class FakePublisher : IMaintenanceStatePublisher
  {
    public List<string> Calls { get; } = [];
    public string? LastValue { get; private set; }
    public bool Fail { get; set; }
    public Task SetAsync(string token, DateTime expiresAtUtc, CancellationToken ct)
    {
      Calls.Add($"set:{token}");
      if (Fail) throw new InvalidOperationException("state store down");
      LastValue = $"{token}:{new DateTimeOffset(expiresAtUtc, TimeSpan.Zero).ToUnixTimeMilliseconds()}";
      return Task.CompletedTask;
    }
    public Task ClearAsync(CancellationToken ct)
    {
      Calls.Add("clear");
      if (Fail) throw new InvalidOperationException("state store down");
      LastValue = null;
      return Task.CompletedTask;
    }
  }

  private sealed class Fixture : IAsyncDisposable
  {
    public required NpgsqlDataSource Source { get; init; }
    public required IDbContextFactory<VmsCfgDbContext> Factory { get; init; }
    public required SiteBackupService Backup { get; init; }
    public required FakePublisher Publisher { get; init; }
    public ValueTask DisposeAsync() => Source.DisposeAsync();
  }

  private static async Task<Fixture?> OpenAsync()
  {
    if (string.IsNullOrWhiteSpace(Dsn)) return null;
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
        UPDATE backup_settings SET enabled = false, period_days = 7, target_path = '', target_verified_at = NULL, updated_at = now() WHERE id = 1;
        """);
      await db.Database.ExecuteSqlRawAsync("""
        UPDATE maintenance_state SET active = false, token = NULL, reason = '', started_at = NULL, expires_at = NULL WHERE id = 1;
        """);
    }
    var publisher = new FakePublisher();
    var backup = new SiteBackupService(factory, publisher, NullLogger<SiteBackupService>.Instance);
    return new Fixture { Source = source, Factory = factory, Backup = backup, Publisher = publisher };
  }

  [Fact]
  public async Task Backup_settings_validate_period_and_verify_a_writable_storage()
  {
    var f = await OpenAsync();
    if (f is null) return;
    await using var fixture = f;
    var target = Directory.CreateTempSubdirectory("tavms-backup-target").FullName;
    try
    {
      var saved = await fixture.Backup.UpdateSettingsAsync(true, 7, target, default);
      Assert.True(saved.Enabled);
      Assert.Equal(7, saved.PeriodDays);
      Assert.True(saved.TargetVerified);
      Assert.NotNull(saved.TargetVerifiedAt);
      Assert.Empty(Directory.GetFiles(target));

      await Assert.ThrowsAsync<RpcException>(() =>
        fixture.Backup.UpdateSettingsAsync(true, 0, target, default));
      await Assert.ThrowsAsync<RpcException>(() =>
        fixture.Backup.UpdateSettingsAsync(true, 366, target, default));

      var file = Path.Combine(target, "not-a-directory");
      File.WriteAllText(file, "x");
      var ex = await Assert.ThrowsAsync<RpcException>(() =>
        fixture.Backup.UpdateSettingsAsync(true, 7, file, default));
      Assert.Equal(StatusCode.FailedPrecondition, ex.StatusCode);
      // A refused update leaves the previous verified settings in place.
      var unchanged = await fixture.Backup.GetSettingsAsync(default);
      Assert.Equal(target, unchanged.TargetPath);
      Assert.True(unchanged.TargetVerified);
    }
    finally
    {
      Directory.Delete(target, true);
    }
  }

  [Fact]
  public async Task A_backup_period_is_claimed_once_and_status_keeps_the_last_success()
  {
    var f = await OpenAsync();
    if (f is null) return;
    await using var fixture = f;

    var first = await fixture.Backup.BeginPeriodAsync(PeriodA, default);
    Assert.True(first.Claimed);
    var second = await fixture.Backup.BeginPeriodAsync(PeriodA, default);
    Assert.False(second.Claimed);
    Assert.Contains("running", second.Reason);

    var statusWhileRunning = await fixture.Backup.GetStatusAsync(default);
    Assert.Equal(PeriodA, statusWhileRunning.LastAttempt.PeriodKey);
    Assert.Equal(DbBackupRun.Running, statusWhileRunning.LastAttempt.State);

    Assert.True((await fixture.Backup.CompletePeriodAsync(PeriodA, true, "/store/a.tvmb", "", default)).Success);
    var done = await fixture.Backup.BeginPeriodAsync(PeriodA, default);
    Assert.False(done.Claimed);
    Assert.Contains("already has a successful copy", done.Reason);
    var status = await fixture.Backup.GetStatusAsync(default);
    Assert.Equal(PeriodA, status.LastSuccessPeriodKey);
    Assert.Equal("/store/a.tvmb", status.LastSuccessBundlePath);
    Assert.NotNull(status.LastSuccessAt);

    // A failed period may be retried, and its failure does not replace the last success.
    Assert.True((await fixture.Backup.BeginPeriodAsync(PeriodB, default)).Claimed);
    Assert.True((await fixture.Backup.CompletePeriodAsync(PeriodB, false, "", "disk full", default)).Success);
    status = await fixture.Backup.GetStatusAsync(default);
    Assert.Equal(PeriodA, status.LastSuccessPeriodKey);
    Assert.Equal(DbBackupRun.Failed, status.LastAttempt.State);
    Assert.Equal("disk full", status.LastAttempt.Error);
    var retry = await fixture.Backup.BeginPeriodAsync(PeriodB, default);
    Assert.True(retry.Claimed);
    Assert.True((await fixture.Backup.CompletePeriodAsync(PeriodB, true, "/store/b.tvmb", "", default)).Success);
    status = await fixture.Backup.GetStatusAsync(default);
    Assert.Equal(PeriodB, status.LastSuccessPeriodKey);
    Assert.Equal("/store/b.tvmb", status.LastSuccessBundlePath);
  }

  [Fact]
  public async Task A_stale_running_period_can_be_reclaimed_after_a_restart()
  {
    var f = await OpenAsync();
    if (f is null) return;
    await using var fixture = f;
    const string stalePeriod = "p7-12";
    await using (var cmd = fixture.Source.CreateCommand("""
      INSERT INTO backup_runs (period_key, state, started_at)
      VALUES ($1, 'running', now() - interval '3 hours');
      """))
    {
      cmd.Parameters.AddWithValue(stalePeriod);
      await cmd.ExecuteNonQueryAsync();
    }

    var claim = await fixture.Backup.BeginPeriodAsync(stalePeriod, default);

    Assert.True(claim.Claimed);
  }

  [Fact]
  public async Task Maintenance_pause_blocks_writes_has_a_bounded_timeout_and_lifts_on_end_or_expiry()
  {
    var f = await OpenAsync();
    if (f is null) return;
    await using var fixture = f;

    var pause = await fixture.Backup.BeginMaintenanceAsync(1, "site backup", default);
    Assert.True(pause.Active);
    Assert.False(string.IsNullOrWhiteSpace(pause.Token));
    var duration = pause.ExpiresAt.ToDateTime() - pause.StartedAt.ToDateTime();
    Assert.InRange(duration.TotalSeconds, SiteBackupService.MinMaintenanceTimeoutSeconds - 1,
      SiteBackupService.MinMaintenanceTimeoutSeconds + 1);
    Assert.Contains(fixture.Publisher.Calls, c => c.StartsWith("set:", StringComparison.Ordinal));
    Assert.True(await fixture.Backup.IsMaintenanceActiveAsync(default));

    var rejected = await Assert.ThrowsAsync<RpcException>(() =>
      fixture.Backup.RunWriteAsync(() => Task.FromResult(true), default));
    Assert.Equal(StatusCode.FailedPrecondition, rejected.StatusCode);
    await Assert.ThrowsAsync<RpcException>(() =>
      fixture.Backup.BeginMaintenanceAsync(10, "second", default));

    var wrong = await fixture.Backup.EndMaintenanceAsync(Guid.NewGuid().ToString(), default);
    Assert.False(wrong.Success);
    var ended = await fixture.Backup.EndMaintenanceAsync(pause.Token, default);
    Assert.True(ended.Success);
    Assert.False(await fixture.Backup.IsMaintenanceActiveAsync(default));
    Assert.Contains("clear", fixture.Publisher.Calls);
    Assert.True(await fixture.Backup.RunWriteAsync(() => Task.FromResult(true), default));

    var huge = await fixture.Backup.BeginMaintenanceAsync(100000, "too long", default);
    var clamped = huge.ExpiresAt.ToDateTime() - huge.StartedAt.ToDateTime();
    Assert.InRange(clamped.TotalSeconds, SiteBackupService.MaxMaintenanceTimeoutSeconds - 1,
      SiteBackupService.MaxMaintenanceTimeoutSeconds + 1);
    await fixture.Backup.EndMaintenanceAsync(huge.Token, default);
  }

  [Fact]
  public async Task An_expired_maintenance_pause_does_not_block_writes()
  {
    var f = await OpenAsync();
    if (f is null) return;
    await using var fixture = f;
    await using (var cmd = fixture.Source.CreateCommand("""
      UPDATE maintenance_state SET active = true, token = $1, reason = 'old', started_at = now() - interval '10 minutes', expires_at = now() - interval '1 minute' WHERE id = 1;
      """))
    {
      cmd.Parameters.AddWithValue(Guid.NewGuid());
      await cmd.ExecuteNonQueryAsync();
    }

    Assert.False(await fixture.Backup.IsMaintenanceActiveAsync(default));
    Assert.True(await fixture.Backup.RunWriteAsync(() => Task.FromResult(true), default));
    var state = await fixture.Backup.GetMaintenanceAsync(default);
    Assert.False(state.Active);
  }

  [Fact]
  public async Task A_pause_that_cannot_be_published_is_rolled_back()
  {
    var f = await OpenAsync();
    if (f is null) return;
    await using var fixture = f;
    fixture.Publisher.Fail = true;

    var ex = await Assert.ThrowsAsync<RpcException>(() =>
      fixture.Backup.BeginMaintenanceAsync(30, "site backup", default));

    Assert.Equal(StatusCode.Unavailable, ex.StatusCode);
    Assert.False(await fixture.Backup.IsMaintenanceActiveAsync(default));
    Assert.True(await fixture.Backup.RunWriteAsync(() => Task.FromResult(true), default));
  }
}
