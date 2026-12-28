using Dapr.Client;
using Grpc.Core;
using Microsoft.EntityFrameworkCore;
using Vms.Cfg;

namespace VmsCfg;

/// <summary>
/// The key through which a maintenance pause reaches VmsMap's write gate. The value is
/// "&lt;token&gt;:&lt;unix milliseconds of expiry&gt;"; VmsCfg keeps the authoritative row in
/// maintenance_state and writes this key for the other service of the Site contour.
/// </summary>
public interface IMaintenanceStatePublisher
{
  Task SetAsync(string token, DateTime expiresAtUtc, CancellationToken ct);
  Task ClearAsync(CancellationToken ct);
}

public sealed class DaprMaintenanceStatePublisher(DaprClient dapr) : IMaintenanceStatePublisher
{
  public const string StateKey = "maintenance-mode";
  private static readonly string StateStoreName =
    Environment.GetEnvironmentVariable("DAPR_STATE_STORE_NAME")
    ?? throw new InvalidOperationException("Required environment variable 'DAPR_STATE_STORE_NAME' is not set");

  public Task SetAsync(string token, DateTime expiresAtUtc, CancellationToken ct) =>
    dapr.SaveStateAsync(StateStoreName, StateKey,
      $"{token}:{new DateTimeOffset(expiresAtUtc, TimeSpan.Zero).ToUnixTimeMilliseconds()}", cancellationToken: ct);

  public Task ClearAsync(CancellationToken ct) =>
    dapr.DeleteStateAsync(StateStoreName, StateKey, cancellationToken: ct);
}

/// <summary>UTC-aligned backup periods of the configured length; the same period never copies twice.</summary>
public static class BackupPeriod
{
  public static string KeyFor(DateTime utcNow, int periodDays)
  {
    var days = (int)Math.Floor((DateTime.SpecifyKind(utcNow, DateTimeKind.Utc).Date - DateTime.UnixEpoch).TotalDays);
    return $"p{periodDays}-{days / periodDays}";
  }
}

/// <summary>
/// Site backup settings, per-period status and the bounded maintenance pause. Everything durable
/// lives in ta_cfg; the bundle itself is exported by the local installer task, which is the only
/// party holding backup database credentials.
/// </summary>
public sealed class SiteBackupService(
  IDbContextFactory<VmsCfgDbContext> dbFactory,
  IMaintenanceStatePublisher publisher,
  ILogger<SiteBackupService> logger)
{
  public const int DefaultMaintenanceTimeoutSeconds = 300;
  public const int MinMaintenanceTimeoutSeconds = 5;
  public const int MaxMaintenanceTimeoutSeconds = 900;
  private static readonly TimeSpan ActiveCacheTtl = TimeSpan.FromSeconds(1);
  private static readonly TimeSpan StaleRunningAfter = TimeSpan.FromHours(2);
  private static readonly TimeSpan StoredWriteGateTimeout = TimeSpan.FromSeconds(30);
  private static readonly TimeSpan DrainGrace = TimeSpan.FromMilliseconds(
    int.TryParse(Environment.GetEnvironmentVariable("TAVMS_MAINTENANCE_DRAIN_MS"), out var grace)
      ? Math.Clamp(grace, 0, 5000)
      : 500);

  private readonly SemaphoreSlim _writeGate = new(1, 1);
  private volatile int _activeCache = -1;
  private DateTime _cacheAtUtc = DateTime.MinValue;

  public static async Task<BackupSettingsState> ReadSettingsAsync(
    VmsCfgDbContext db, CancellationToken ct)
  {
    var row = await db.BackupSettings.AsNoTracking().SingleAsync(s => s.Id == 1, ct);
    var state = new BackupSettingsState
    {
      Enabled = row.Enabled,
      PeriodDays = row.PeriodDays,
      TargetPath = row.TargetPath,
      TargetVerified = row.TargetVerifiedAt is not null && !string.IsNullOrWhiteSpace(row.TargetPath),
    };
    if (row.TargetVerifiedAt is { } verified)
      state.TargetVerifiedAt = Google.Protobuf.WellKnownTypes.Timestamp.FromDateTime(DateTime.SpecifyKind(verified, DateTimeKind.Utc));
    return state;
  }

  public async Task<BackupSettingsState> GetSettingsAsync(CancellationToken ct)
  {
    await using var db = await dbFactory.CreateDbContextAsync(ct);
    return await ReadSettingsAsync(db, ct);
  }

  public async Task<BackupSettingsState> UpdateSettingsAsync(
    bool enabled, int periodDays, string? targetPath, CancellationToken ct)
  {
    if (periodDays is < 1 or > 365)
      throw new RpcException(new Status(StatusCode.InvalidArgument, "period_days must be between 1 and 365"));
    var path = (targetPath ?? string.Empty).Trim();
    if (enabled && path.Length == 0)
      throw new RpcException(new Status(StatusCode.InvalidArgument,
        "a backup target storage path is required when backups are enabled"));

    await using var db = await dbFactory.CreateDbContextAsync(ct);
    var row = await db.BackupSettings.SingleAsync(s => s.Id == 1, ct);
    var pathChanged = !string.Equals(row.TargetPath, path, StringComparison.Ordinal);
    DateTime? verifiedAt = pathChanged ? null : row.TargetVerifiedAt;
    if (path.Length > 0 && verifiedAt is null)
    {
      var problem = VerifyStoragePath(path);
      if (problem is not null)
      {
        logger.LogWarning("Backup target '{Target}' refused: {Reason}", path, problem);
        throw new RpcException(new Status(StatusCode.FailedPrecondition,
          $"backup target '{path}' is not a verified writable storage: {problem}"));
      }
      verifiedAt = DateTime.UtcNow;
    }
    else if (path.Length == 0)
    {
      verifiedAt = null;
    }

    row.Enabled = enabled;
    row.PeriodDays = periodDays;
    row.TargetPath = path;
    row.TargetVerifiedAt = verifiedAt;
    row.UpdatedAt = DateTime.UtcNow;
    await db.SaveChangesAsync(ct);
    logger.LogInformation(
      "Site backup settings saved: enabled={Enabled}, periodDays={PeriodDays}, target={Target}",
      enabled, periodDays, path);
    return await ReadSettingsAsync(db, ct);
  }

  /// <summary>Writes and removes a probe file under the directory; returns null when usable.</summary>
  private static string? VerifyStoragePath(string path)
  {
    try
    {
      if (!Path.IsPathFullyQualified(path))
        return "the path must be absolute";
      if (File.Exists(path))
        return "the path names a file, not a directory";
      Directory.CreateDirectory(path);
      var probe = Path.Combine(path, $".tavms-backup-probe-{Guid.NewGuid():N}");
      File.WriteAllText(probe, "ok");
      File.Delete(probe);
      return null;
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
    {
      return ex.Message;
    }
  }

  public async Task<BackupStatus> GetStatusAsync(CancellationToken ct)
  {
    await using var db = await dbFactory.CreateDbContextAsync(ct);
    var settings = await db.BackupSettings.AsNoTracking().SingleAsync(s => s.Id == 1, ct);
    var response = new BackupStatus
    {
      CurrentPeriodKey = BackupPeriod.KeyFor(DateTime.UtcNow, settings.PeriodDays),
    };
    var success = await db.BackupRuns.AsNoTracking()
      .Where(r => r.State == DbBackupRun.Succeeded)
      .OrderByDescending(r => r.FinishedAt)
      .FirstOrDefaultAsync(ct);
    if (success is not null)
    {
      response.LastSuccessPeriodKey = success.PeriodKey;
      response.LastSuccessBundlePath = success.BundlePath;
      if (success.FinishedAt is { } finished)
        response.LastSuccessAt = Timestamp(finished);
    }
    var attempt = await db.BackupRuns.AsNoTracking()
      .OrderByDescending(r => r.StartedAt)
      .FirstOrDefaultAsync(ct);
    if (attempt is not null)
      response.LastAttempt = ToProto(attempt);
    return response;
  }

  private static BackupRun ToProto(DbBackupRun run)
  {
    var proto = new BackupRun
    {
      PeriodKey = run.PeriodKey,
      State = run.State,
      StartedAt = Timestamp(run.StartedAt),
      BundlePath = run.BundlePath,
      Error = run.Error,
    };
    if (run.FinishedAt is { } finished)
      proto.FinishedAt = Timestamp(finished);
    return proto;
  }

  private static Google.Protobuf.WellKnownTypes.Timestamp Timestamp(DateTime value) =>
    Google.Protobuf.WellKnownTypes.Timestamp.FromDateTime(DateTime.SpecifyKind(value, DateTimeKind.Utc));

  public async Task<BeginBackupPeriodResponse> BeginPeriodAsync(string periodKey, CancellationToken ct)
  {
    if (string.IsNullOrWhiteSpace(periodKey))
      throw new RpcException(new Status(StatusCode.InvalidArgument, "period_key must not be empty"));
    var now = DateTime.UtcNow;
    var staleBefore = now - StaleRunningAfter;
    await using var db = await dbFactory.CreateDbContextAsync(ct);
    // Raw SQL for the conditional upsert, which EF cannot express: a failed or stale-running
    // period may be retried in place; a succeeded or fresh-running one is never duplicated.
    var claimed = await db.Database.ExecuteSqlInterpolatedAsync($"""
      INSERT INTO backup_runs (period_key, state, started_at)
      VALUES ({periodKey}, 'running', {now})
      ON CONFLICT (period_key) DO UPDATE SET
        state = 'running', started_at = EXCLUDED.started_at, finished_at = NULL,
        bundle_path = '', error = ''
      WHERE backup_runs.state = 'failed'
         OR (backup_runs.state = 'running' AND backup_runs.started_at < {staleBefore});
      """, ct);
    if (claimed > 0)
      return new BeginBackupPeriodResponse { Claimed = true };

    var existing = await db.BackupRuns.AsNoTracking().SingleAsync(r => r.PeriodKey == periodKey, ct);
    var reason = existing.State == DbBackupRun.Succeeded
      ? $"backup period '{periodKey}' already has a successful copy"
      : $"backup period '{periodKey}' is already running since {existing.StartedAt:O}";
    return new BeginBackupPeriodResponse { Claimed = false, Reason = reason };
  }

  public async Task<OperationStatus> CompletePeriodAsync(
    string periodKey, bool success, string? bundlePath, string? error, CancellationToken ct)
  {
    if (string.IsNullOrWhiteSpace(periodKey))
      throw new RpcException(new Status(StatusCode.InvalidArgument, "period_key must not be empty"));
    var state = success ? DbBackupRun.Succeeded : DbBackupRun.Failed;
    var now = DateTime.UtcNow;
    var path = (bundlePath ?? string.Empty).Trim();
    var failure = success ? string.Empty : string.IsNullOrWhiteSpace(error) ? "backup failed" : error.Trim();
    await using var db = await dbFactory.CreateDbContextAsync(ct);
    var updated = await db.BackupRuns
      .Where(r => r.PeriodKey == periodKey && r.State == DbBackupRun.Running)
      .ExecuteUpdateAsync(s => s
        .SetProperty(r => r.State, state)
        .SetProperty(r => r.FinishedAt, now)
        .SetProperty(r => r.BundlePath, path)
        .SetProperty(r => r.Error, failure), ct);
    if (updated == 0)
    {
      var existing = await db.BackupRuns.AsNoTracking().SingleOrDefaultAsync(r => r.PeriodKey == periodKey, ct);
      return new OperationStatus
      {
        Success = false,
        Message = existing is null
          ? $"backup period '{periodKey}' was not started"
          : $"backup period '{periodKey}' is already {existing.State}",
      };
    }
    if (success)
      logger.LogInformation("Backup period '{Period}' succeeded: {Bundle}", periodKey, path);
    else
      logger.LogWarning("Backup period '{Period}' failed: {Error}", periodKey, failure);
    return new OperationStatus { Success = true };
  }

  // ── Maintenance pause ─────────────────────────────────────────────────────────────────────

  public async Task<MaintenanceState> GetMaintenanceAsync(CancellationToken ct)
  {
    await using var db = await dbFactory.CreateDbContextAsync(ct);
    var row = await db.MaintenanceStates.AsNoTracking().SingleAsync(m => m.Id == 1, ct);
    var now = DateTime.UtcNow;
    if (row.Active && row.ExpiresAt is { } expires && expires > now)
      return ToProto(row);
    if (row.Active)
      await ClearExpiredAsync(db, ct);
    return new MaintenanceState { Active = false };
  }

  private static MaintenanceState ToProto(DbMaintenanceState row)
  {
    var state = new MaintenanceState
    {
      Active = true,
      Token = row.Token?.ToString() ?? string.Empty,
      Reason = row.Reason,
    };
    if (row.StartedAt is { } started) state.StartedAt = Timestamp(started);
    if (row.ExpiresAt is { } expires) state.ExpiresAt = Timestamp(expires);
    return state;
  }

  private async Task ClearExpiredAsync(VmsCfgDbContext db, CancellationToken ct)
  {
    await db.MaintenanceStates.Where(m => m.Id == 1 && m.Active)
      .ExecuteUpdateAsync(s => s
        .SetProperty(m => m.Active, false)
        .SetProperty(m => m.Token, (Guid?)null)
        .SetProperty(m => m.Reason, string.Empty)
        .SetProperty(m => m.StartedAt, (DateTime?)null)
        .SetProperty(m => m.ExpiresAt, (DateTime?)null), ct);
    _activeCache = 0;
    _cacheAtUtc = DateTime.UtcNow;
    try { await publisher.ClearAsync(ct); }
    catch (Exception ex) { logger.LogWarning(ex, "Clearing the expired maintenance state key failed"); }
  }

  /// <summary>True while a non-expired maintenance pause is active; cached for a second.</summary>
  public async Task<bool> IsMaintenanceActiveAsync(CancellationToken ct)
  {
    var cached = _activeCache;
    if (cached >= 0 && DateTime.UtcNow - _cacheAtUtc < ActiveCacheTtl)
      return cached == 1;
    await using var db = await dbFactory.CreateDbContextAsync(ct);
    var now = DateTime.UtcNow;
    var active = await db.MaintenanceStates.AsNoTracking()
      .AnyAsync(m => m.Id == 1 && m.Active && m.ExpiresAt != null && m.ExpiresAt > now, ct);
    _activeCache = active ? 1 : 0;
    _cacheAtUtc = DateTime.UtcNow;
    return active;
  }

  public async Task<MaintenanceState> BeginMaintenanceAsync(
    uint timeoutSeconds, string? reason, CancellationToken ct)
  {
    var timeout = timeoutSeconds == 0
      ? DefaultMaintenanceTimeoutSeconds
      : (int)Math.Clamp(timeoutSeconds, MinMaintenanceTimeoutSeconds, MaxMaintenanceTimeoutSeconds);
    var why = string.IsNullOrWhiteSpace(reason) ? "site backup" : reason.Trim();
    var now = DateTime.UtcNow;
    var expires = now.AddSeconds(timeout);
    var token = Guid.NewGuid();

    // Wait for writes already inside this VmsCfg process to finish before the pause is visible.
    if (!await _writeGate.WaitAsync(StoredWriteGateTimeout, ct))
      throw new RpcException(new Status(StatusCode.Aborted,
        "VmsCfg still has writes in flight; maintenance pause was not started"));
    try
    {
      await using var db = await dbFactory.CreateDbContextAsync(ct);
      var taken = await db.MaintenanceStates
        .Where(m => m.Id == 1 && (!m.Active || m.ExpiresAt == null || m.ExpiresAt <= now))
        .ExecuteUpdateAsync(s => s
          .SetProperty(m => m.Active, true)
          .SetProperty(m => m.Token, token)
          .SetProperty(m => m.Reason, why)
          .SetProperty(m => m.StartedAt, now)
          .SetProperty(m => m.ExpiresAt, expires), ct);
      if (taken == 0)
      {
        var existing = await db.MaintenanceStates.AsNoTracking().SingleAsync(m => m.Id == 1, ct);
        throw new RpcException(new Status(StatusCode.FailedPrecondition,
          $"maintenance pause is already active until {existing.ExpiresAt:O} ({existing.Reason})"));
      }
      try
      {
        await publisher.SetAsync(token.ToString(), expires, ct);
      }
      catch (Exception ex)
      {
        // Without the shared key VmsMap would keep accepting writes: lift the pause at once.
        await db.MaintenanceStates.Where(m => m.Id == 1 && m.Token == token)
          .ExecuteUpdateAsync(s => s.SetProperty(m => m.Active, false).SetProperty(m => m.Token, (Guid?)null)
            .SetProperty(m => m.StartedAt, (DateTime?)null).SetProperty(m => m.ExpiresAt, (DateTime?)null), ct);
        _activeCache = 0;
        _cacheAtUtc = DateTime.UtcNow;
        logger.LogError(ex, "Publishing the maintenance pause failed; pause was not activated");
        throw new RpcException(new Status(StatusCode.Unavailable,
          $"could not publish the maintenance pause to the other services: {ex.Message}"));
      }
      _activeCache = 1;
      _cacheAtUtc = DateTime.UtcNow;
      logger.LogInformation(
        "Maintenance pause active for {Seconds}s ({Reason}); token {Token}", timeout, why, token);
      if (DrainGrace > TimeSpan.Zero)
        await Task.Delay(DrainGrace, ct);
      var state = new MaintenanceState
      {
        Active = true,
        Token = token.ToString(),
        Reason = why,
        StartedAt = Timestamp(now),
        ExpiresAt = Timestamp(expires),
      };
      return state;
    }
    finally
    {
      _writeGate.Release();
    }
  }

  public async Task<OperationStatus> EndMaintenanceAsync(string? token, CancellationToken ct)
  {
    await using var db = await dbFactory.CreateDbContextAsync(ct);
    var row = await db.MaintenanceStates.SingleAsync(m => m.Id == 1, ct);
    var now = DateTime.UtcNow;
    if (!row.Active)
      return new OperationStatus { Success = true, Message = "no maintenance pause was active" };
    if (!Guid.TryParse(token, out var parsed) || row.Token != parsed)
      return new OperationStatus { Success = false, Message = "maintenance token does not match the active pause" };
    // Even an expired row clears with its own token; the pause is lifted either way.
    await db.MaintenanceStates.Where(m => m.Id == 1).ExecuteUpdateAsync(s => s
      .SetProperty(m => m.Active, false)
      .SetProperty(m => m.Token, (Guid?)null)
      .SetProperty(m => m.Reason, string.Empty)
      .SetProperty(m => m.StartedAt, (DateTime?)null)
      .SetProperty(m => m.ExpiresAt, (DateTime?)null), ct);
    _activeCache = 0;
    _cacheAtUtc = DateTime.UtcNow;
    try { await publisher.ClearAsync(ct); }
    catch (Exception ex) { logger.LogWarning(ex, "Clearing the maintenance state key failed; its expiry still ends the pause"); }
    logger.LogInformation("Maintenance pause ended (was expired: {Expired})", row.ExpiresAt is { } e && e <= now);
    return new OperationStatus { Success = true };
  }

  /// <summary>
  /// Serialises VmsCfg writes and rejects them once a maintenance pause is active. The lock also
  /// lets BeginMaintenance wait for writes that were already inside the service.
  /// </summary>
  public async Task<T> RunWriteAsync<T>(Func<Task<T>> body, CancellationToken ct)
  {
    await _writeGate.WaitAsync(ct);
    try
    {
      if (await IsMaintenanceActiveAsync(ct))
      {
        var row = await GetMaintenanceAsync(ct);
        throw new RpcException(new Status(StatusCode.FailedPrecondition,
          $"maintenance pause is active until {row.ExpiresAt?.ToDateTime():O}: {row.Reason}"));
      }
      return await body();
    }
    finally
    {
      _writeGate.Release();
    }
  }
}
