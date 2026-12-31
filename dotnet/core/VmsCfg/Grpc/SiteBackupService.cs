using System.Text.Json;
using Dapr.Client;
using Grpc.Core;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Vms.Cfg;

namespace VmsCfg;

/// <summary>The vocabulary of the executor and target states shared with the UI.</summary>
public static class BackupStates
{
  public const string ExecutorUnknown = "unknown";
  public const string ExecutorUnsupported = "unsupported";
  public const string ExecutorNotConfigured = "not_configured";
  public const string ExecutorReady = "ready";
  public const string ExecutorError = "error";

  public const string TargetNotConfigured = "not_configured";
  public const string TargetUnverified = "unverified";
  public const string TargetVerified = "verified";
  public const string TargetError = "error";

  public const string PhasePreparing = "preparing";
  public const string PhaseActive = "active";
  public const string PhaseReleased = "released";
}

/// <summary>
/// The signal VmsCfg publishes to the shared state store when the backup barrier changes. The
/// version is monotonic across pauses, the attempt ties the pause to one backup run, and the
/// expiry bounds it: a reader treats an expired signal as released even if the key is stale.
/// </summary>
public sealed record MaintenanceSignal(
  ulong Version, string AttemptId, string Token, string Phase, DateTime ExpiresAtUtc)
{
  private static readonly JsonSerializerOptions Json = new()
  {
    PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
  };

  public string ToJson() => JsonSerializer.Serialize(this, Json);

  public static MaintenanceSignal? TryParse(string? raw)
  {
    if (string.IsNullOrWhiteSpace(raw)) return null;
    try
    {
      return JsonSerializer.Deserialize<MaintenanceSignal>(raw, Json);
    }
    catch (JsonException)
    {
      return null;
    }
  }
}

/// <summary>A confirmation from the VmsMap owner that all its live replicas closed and drained.</summary>
public sealed record MapBarrierAck(
  ulong Version, string AttemptId, string Phase, int Participants, DateTime ExpiresAtUtc,
  string? Reason = null)
{
  private static readonly JsonSerializerOptions Json = new()
  {
    PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
  };

  public const string Drained = "drained";
  public const string Aborted = "aborted";

  public string ToJson() => JsonSerializer.Serialize(this, Json);

  public static MapBarrierAck? TryParse(string? raw)
  {
    if (string.IsNullOrWhiteSpace(raw)) return null;
    try
    {
      return JsonSerializer.Deserialize<MapBarrierAck>(raw, Json);
    }
    catch (JsonException)
    {
      return null;
    }
  }
}

public interface IMaintenanceStatePublisher
{
  Task SetAsync(MaintenanceSignal signal, CancellationToken ct);
  Task ClearAsync(ulong version, CancellationToken ct);
  Task<string?> ReadMapAckAsync(CancellationToken ct);
}

public sealed class DaprMaintenanceStatePublisher(DaprClient dapr) : IMaintenanceStatePublisher
{
  public const string StateKey = "maintenance-mode";
  public const string MapAckKey = "maintenance-ack:map";
  private static readonly string StateStoreName =
    Environment.GetEnvironmentVariable("DAPR_STATE_STORE_NAME")
    ?? throw new InvalidOperationException("Required environment variable 'DAPR_STATE_STORE_NAME' is not set");

  public Task SetAsync(MaintenanceSignal signal, CancellationToken ct) =>
    dapr.SaveStateAsync(StateStoreName, StateKey, signal.ToJson(), cancellationToken: ct);

  public Task ClearAsync(ulong version, CancellationToken ct) =>
    dapr.DeleteStateAsync(StateStoreName, StateKey, cancellationToken: ct);

  public async Task<string?> ReadMapAckAsync(CancellationToken ct) =>
    await dapr.GetStateAsync<string>(StateStoreName, MapAckKey, cancellationToken: ct);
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
/// Site backup settings, per-period status, the bounded maintenance barrier and the executor
/// readiness reported by the local installer task. Everything durable lives in ta_cfg; the bundle
/// itself is exported by the installer task, which is the only party holding backup credentials.
/// </summary>
public sealed class SiteBackupService(
  IDbContextFactory<VmsCfgDbContext> dbFactory,
  IMaintenanceStatePublisher publisher,
  ILogger<SiteBackupService> logger)
{
  public const int DefaultMaintenanceTimeoutSeconds = 300;
  public const int MinMaintenanceTimeoutSeconds = 5;
  public const int MaxMaintenanceTimeoutSeconds = 900;
  private static readonly TimeSpan StaleRunningAfter = TimeSpan.FromHours(2);
  public static readonly TimeSpan AckLease = TimeSpan.FromSeconds(5);
  internal static readonly TimeSpan DefaultPrepareTimeout = TimeSpan.FromSeconds(10);
  private static readonly TimeSpan CoordinatorWait = TimeSpan.FromSeconds(20);
  private static readonly TimeSpan AckPollInterval = TimeSpan.FromMilliseconds(50);
  private static readonly TimeSpan MapAckRefresh = TimeSpan.FromSeconds(2);
  internal static readonly TimeSpan DefaultMapAckLease = TimeSpan.FromSeconds(5);

  // Session advisory lock key in ta_cfg. Every mutating write holds it shared while it runs; the
  // preparation phase takes it exclusive to wait until every in-flight write on every replica has
  // finished. Independent writes share the lock and never wait on each other.
  internal const long BarrierLockKey = 0x564D53424B; // "VMSBK"
  // Separate key for state transitions: the coordinator lock serialises Begin/End across replicas
  // and must not conflict with the write fence held during the same preparation.
  internal const long CoordinatorLockKey = 0x564D53424C; // "VMSBL"

  private readonly SemaphoreSlim _coordinatorGate = new(1, 1);
  private readonly object _monitorLock = new();
  private ulong _monitorVersion;
  private DateTime _monitorLastConfirmedAtUtc = DateTime.MinValue;
  private bool _monitorGraceStarted;

  internal TimeSpan PrepareTimeout { get; set; } = DefaultPrepareTimeout;

  // ── Settings and executor state ──────────────────────────────────────────────────────────────

  public static async Task<BackupSettingsState> ReadSettingsAsync(
    VmsCfgDbContext db, CancellationToken ct)
  {
    var row = await db.BackupSettings.AsNoTracking().SingleAsync(s => s.Id == 1, ct);
    var matching = row.TargetPath.Length > 0
      && string.Equals(row.VerifiedPath, row.TargetPath, StringComparison.Ordinal);
    var verified = matching && row.TargetVerifiedAt is not null
      && row.TargetState == BackupStates.TargetVerified;
    var state = new BackupSettingsState
    {
      Enabled = row.Enabled,
      PeriodDays = row.PeriodDays,
      TargetPath = row.TargetPath,
      TargetVerified = verified,
      ExecutorState = row.ExecutorState,
      ExecutorDetail = row.ExecutorDetail,
      TargetState = row.TargetPath.Length == 0
        ? BackupStates.TargetNotConfigured
        : matching ? row.TargetState : BackupStates.TargetUnverified,
      TargetDetail = matching ? row.TargetDetail : string.Empty,
      Ready = row.ExecutorState == BackupStates.ExecutorReady && verified,
    };
    if (row.TargetVerifiedAt is { } verifiedAt)
      state.TargetVerifiedAt = Timestamp(verifiedAt);
    if (row.ExecutorCheckedAt is { } executorChecked)
      state.ExecutorCheckedAt = Timestamp(executorChecked);
    if (matching && row.TargetCheckedAt is { } targetChecked)
      state.TargetCheckedAt = Timestamp(targetChecked);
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
    if (pathChanged)
    {
      if (path.Length == 0)
      {
        row.TargetVerifiedAt = null;
        row.VerifiedPath = string.Empty;
        row.TargetState = BackupStates.TargetNotConfigured;
        row.TargetDetail = string.Empty;
        row.TargetCheckedAt = null;
      }
      else if (!string.Equals(row.VerifiedPath, path, StringComparison.Ordinal))
      {
        // A check made for another path proves nothing about this one. Only the task's own
        // verification (ReportExecutor) can mark this path verified.
        row.TargetVerifiedAt = null;
        row.VerifiedPath = string.Empty;
        row.TargetState = BackupStates.TargetUnverified;
        row.TargetDetail = string.Empty;
        row.TargetCheckedAt = null;
      }
    }
    if (enabled)
    {
      if (row.ExecutorState != BackupStates.ExecutorReady)
        throw new RpcException(new Status(StatusCode.FailedPrecondition,
          $"backup executor is '{row.ExecutorState}'" +
          (string.IsNullOrWhiteSpace(row.ExecutorDetail) ? "" : $": {row.ExecutorDetail}") +
          "; the schedule cannot be enabled without a ready executor"));
      var verified = row.TargetVerifiedAt is not null
        && path.Length > 0
        && string.Equals(row.VerifiedPath, path, StringComparison.Ordinal)
        && row.TargetState == BackupStates.TargetVerified;
      if (!verified)
        throw new RpcException(new Status(StatusCode.FailedPrecondition,
          $"backup target '{path}' is not verified by the backup task" +
          (string.IsNullOrWhiteSpace(row.TargetDetail) ? "" : $": {row.TargetDetail}")));
    }

    row.Enabled = enabled;
    row.PeriodDays = periodDays;
    row.TargetPath = path;
    row.UpdatedAt = DateTime.UtcNow;
    await db.SaveChangesAsync(ct);
    logger.LogInformation(
      "Site backup settings saved: enabled={Enabled}, periodDays={PeriodDays}, target={Target}",
      enabled, periodDays, path);
    return await ReadSettingsAsync(db, ct);
  }

  public async Task<OperationStatus> ReportExecutorAsync(BackupExecutorReport report, CancellationToken ct)
  {
    var executorState = NormalizeExecutorState(report.State);
    var targetState = NormalizeTargetState(report.TargetState);
    var checkedAt = report.CheckedAt is { } ts
      ? DateTime.SpecifyKind(ts.ToDateTime(), DateTimeKind.Utc)
      : DateTime.UtcNow;
    await using var db = await dbFactory.CreateDbContextAsync(ct);
    var row = await db.BackupSettings.SingleAsync(s => s.Id == 1, ct);
    row.ExecutorState = executorState;
    row.ExecutorDetail = Shorten(report.Detail, 500);
    row.ExecutorCheckedAt = checkedAt;
    var reportedPath = (report.TargetPath ?? string.Empty).Trim();
    // An executor-only report leaves the target verification untouched.
    if (reportedPath.Length > 0)
    {
      row.VerifiedPath = reportedPath;
      row.TargetState = targetState;
      row.TargetDetail = Shorten(report.TargetDetail, 500);
      row.TargetCheckedAt = checkedAt;
      if (targetState == BackupStates.TargetVerified)
        row.TargetVerifiedAt = checkedAt;
      else
        row.TargetVerifiedAt = null;
    }
    await db.SaveChangesAsync(ct);
    return new OperationStatus { Success = true };
  }

  internal static string NormalizeExecutorStateForReport(string? state) => NormalizeExecutorState(state);

  internal static string NormalizeTargetStateForReport(string? state) => NormalizeTargetState(state);

  private static string NormalizeExecutorState(string? state) => (state ?? "").Trim().ToLowerInvariant() switch
  {
    BackupStates.ExecutorUnsupported => BackupStates.ExecutorUnsupported,
    BackupStates.ExecutorNotConfigured => BackupStates.ExecutorNotConfigured,
    BackupStates.ExecutorReady => BackupStates.ExecutorReady,
    BackupStates.ExecutorError => BackupStates.ExecutorError,
    _ => BackupStates.ExecutorUnknown,
  };

  private static string NormalizeTargetState(string? state) => (state ?? "").Trim().ToLowerInvariant() switch
  {
    BackupStates.TargetVerified => BackupStates.TargetVerified,
    BackupStates.TargetError => BackupStates.TargetError,
    BackupStates.TargetUnverified => BackupStates.TargetUnverified,
    _ => BackupStates.TargetNotConfigured,
  };

  private static string Shorten(string? value, int max)
  {
    var text = (value ?? string.Empty).Trim();
    return text.Length <= max ? text : text[..max] + "…";
  }

  // ── Period status and runs ───────────────────────────────────────────────────────────────────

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
      AttemptId = run.AttemptId.ToString(),
      BarrierConfirmed = run.BarrierConfirmed,
    };
    if (run.FinishedAt is { } finished)
      proto.FinishedAt = Timestamp(finished);
    return proto;
  }

  private static Google.Protobuf.WellKnownTypes.Timestamp Timestamp(DateTime value) =>
    Google.Protobuf.WellKnownTypes.Timestamp.FromDateTime(DateTime.SpecifyKind(value, DateTimeKind.Utc));

  public async Task<BeginBackupPeriodResponse> BeginPeriodAsync(
    string periodKey, string attemptId, CancellationToken ct)
  {
    if (string.IsNullOrWhiteSpace(periodKey))
      throw new RpcException(new Status(StatusCode.InvalidArgument, "period_key must not be empty"));
    if (!Guid.TryParse(attemptId, out var attempt) || attempt == Guid.Empty)
      throw new RpcException(new Status(StatusCode.InvalidArgument, "attempt_id must be a non-empty UUID"));
    var now = DateTime.UtcNow;
    var staleBefore = now - StaleRunningAfter;
    await using var db = await dbFactory.CreateDbContextAsync(ct);
    // Raw SQL for the conditional upsert, which EF cannot express: a failed or stale-running
    // period may be retried in place; a succeeded or fresh-running one is never duplicated.
    var claimed = await db.Database.ExecuteSqlInterpolatedAsync($"""
      INSERT INTO backup_runs (period_key, state, started_at, attempt_id, barrier_confirmed)
      VALUES ({periodKey}, 'running', {now}, {attempt}, false)
      ON CONFLICT (period_key) DO UPDATE SET
        state = 'running', started_at = EXCLUDED.started_at, finished_at = NULL,
        bundle_path = '', error = '', attempt_id = EXCLUDED.attempt_id, barrier_confirmed = false
      WHERE backup_runs.state = 'failed'
         OR (backup_runs.state = 'running' AND backup_runs.started_at < {staleBefore});
      """, ct);
    if (claimed > 0)
      return new BeginBackupPeriodResponse { Claimed = true, AttemptId = attempt.ToString() };

    var existing = await db.BackupRuns.AsNoTracking().SingleOrDefaultAsync(r => r.PeriodKey == periodKey, ct);
    if (existing is not null && existing.State == DbBackupRun.Running && existing.AttemptId == attempt)
      // A retry of this same attempt after a lost response: it still owns the claim.
      return new BeginBackupPeriodResponse { Claimed = true, AttemptId = attempt.ToString() };

    var reason = existing is null
      ? $"backup period '{periodKey}' could not be claimed"
      : existing.State == DbBackupRun.Succeeded
        ? $"backup period '{periodKey}' already has a successful copy"
        : $"backup period '{periodKey}' is already running since {existing.StartedAt:O}";
    return new BeginBackupPeriodResponse { Claimed = false, Reason = reason };
  }

  public Task<OperationStatus> CompletePeriodAsync(
    string periodKey, string attemptId, bool success, string? bundlePath, string? error, CancellationToken ct) =>
    CompletePeriodCoreAsync(periodKey, attemptId, success, bundlePath, error, requireBarrier: true, ct);

  /// <summary>
  /// A Node has no Site maintenance pause: its backup task proves consistency through its owners'
  /// marks before publishing the bundle, so a successful Node run is recorded without the Site
  /// barrier flag (the local backup_runs row still carries barrier_confirmed = false).
  /// </summary>
  public Task<OperationStatus> CompleteNodePeriodAsync(
    string periodKey, string attemptId, bool success, string? bundlePath, string? error, CancellationToken ct) =>
    CompletePeriodCoreAsync(periodKey, attemptId, success, bundlePath, error, requireBarrier: false, ct);

  private async Task<OperationStatus> CompletePeriodCoreAsync(
    string periodKey, string attemptId, bool success, string? bundlePath, string? error,
    bool requireBarrier, CancellationToken ct)
  {
    if (string.IsNullOrWhiteSpace(periodKey))
      throw new RpcException(new Status(StatusCode.InvalidArgument, "period_key must not be empty"));
    if (!Guid.TryParse(attemptId, out var attempt) || attempt == Guid.Empty)
      throw new RpcException(new Status(StatusCode.InvalidArgument, "attempt_id must be a non-empty UUID"));
    var state = success ? DbBackupRun.Succeeded : DbBackupRun.Failed;
    var now = DateTime.UtcNow;
    var path = (bundlePath ?? string.Empty).Trim();
    var failure = success ? string.Empty : string.IsNullOrWhiteSpace(error) ? "backup failed" : error.Trim();
    await using var db = await dbFactory.CreateDbContextAsync(ct);
    var query = db.BackupRuns.Where(r =>
      r.PeriodKey == periodKey && r.State == DbBackupRun.Running && r.AttemptId == attempt);
    if (success && requireBarrier)
      query = query.Where(r => r.BarrierConfirmed);
    var updated = await query.ExecuteUpdateAsync(s => s
      .SetProperty(r => r.State, state)
      .SetProperty(r => r.FinishedAt, now)
      .SetProperty(r => r.BundlePath, path)
      .SetProperty(r => r.Error, failure), ct);
    if (updated == 0)
    {
      var existing = await db.BackupRuns.AsNoTracking()
        .SingleOrDefaultAsync(r => r.PeriodKey == periodKey, ct);
      if (existing is null)
        return new OperationStatus { Success = false, Message = $"backup period '{periodKey}' was not started" };
      // Repeating the same recorded result is idempotent.
      if (existing.AttemptId == attempt && existing.State == state
          && (!success || string.Equals(existing.BundlePath, path, StringComparison.Ordinal)))
        return new OperationStatus { Success = true };
      if (existing.AttemptId != attempt)
        return new OperationStatus
        {
          Success = false,
          Message = $"backup period '{periodKey}' belongs to attempt '{existing.AttemptId}', not '{attempt}'",
        };
      if (existing.State == DbBackupRun.Running && success && requireBarrier && !existing.BarrierConfirmed)
        return new OperationStatus
        {
          Success = false,
          Message = $"backup barrier was not confirmed for attempt '{attempt}'; the result is not recorded as success",
        };
      return new OperationStatus
      {
        Success = false,
        Message = $"backup period '{periodKey}' is already {existing.State}",
      };
    }
    if (success)
      logger.LogInformation("Backup period '{Period}' attempt '{Attempt}' succeeded: {Bundle}",
        periodKey, attempt, path);
    else
      logger.LogWarning("Backup period '{Period}' attempt '{Attempt}' failed: {Error}",
        periodKey, attempt, failure);
    return new OperationStatus { Success = true };
  }

  // ── Maintenance barrier ─────────────────────────────────────────────────────────────────────

  private sealed class LockedConnection : IAsyncDisposable
  {
    private readonly VmsCfgDbContext _context;
    public NpgsqlConnection Connection { get; }

    private LockedConnection(VmsCfgDbContext context, NpgsqlConnection connection)
    {
      _context = context;
      Connection = connection;
    }

    public static async Task<LockedConnection> OpenAsync(
      IDbContextFactory<VmsCfgDbContext> factory, CancellationToken ct)
    {
      var context = await factory.CreateDbContextAsync(ct);
      var connection = (NpgsqlConnection)context.Database.GetDbConnection();
      await context.Database.OpenConnectionAsync(ct);
      return new LockedConnection(context, connection);
    }

    public async Task<bool> TryAdvisoryLockAsync(bool shared, long key, CancellationToken ct)
    {
      var fn = shared ? "pg_try_advisory_lock_shared" : "pg_try_advisory_lock";
      await using var cmd = new NpgsqlCommand($"SELECT {fn}(@key)", Connection);
      cmd.Parameters.AddWithValue("key", key);
      var result = await cmd.ExecuteScalarAsync(ct);
      return result is true;
    }

    public async Task<bool> TryAdvisoryUnlockAsync(bool shared, long key, CancellationToken ct)
    {
      var fn = shared ? "pg_advisory_unlock_shared" : "pg_advisory_unlock";
      await using var cmd = new NpgsqlCommand($"SELECT {fn}(@key)", Connection);
      cmd.Parameters.AddWithValue("key", key);
      var result = await cmd.ExecuteScalarAsync(ct);
      return result is true;
    }

    public async ValueTask DisposeAsync()
    {
      try
      {
        // Closing the pooled connection releases any session advisory lock still held.
        await _context.Database.CloseConnectionAsync();
      }
      catch (Exception)
      {
      }
      await _context.DisposeAsync();
    }
  }

  /// <summary>
  /// Serialises barrier state transitions (Begin/End/expiry/monitor) across replicas through a
  /// database advisory lock, so a late Clear of an old pause can never be published after a new
  /// pause took over.
  /// </summary>
  private async Task<T> WithCoordinatorAsync<T>(Func<CancellationToken, Task<T>> body, CancellationToken ct)
  {
    await _coordinatorGate.WaitAsync(ct);
    try
    {
      await using var coordinator = await LockedConnection.OpenAsync(dbFactory, ct);
      var deadline = DateTime.UtcNow + CoordinatorWait;
      while (!await coordinator.TryAdvisoryLockAsync(shared: false, CoordinatorLockKey, ct))
      {
        if (DateTime.UtcNow >= deadline)
          throw new RpcException(new Status(StatusCode.Aborted,
            "another maintenance barrier transition is still running"));
        await Task.Delay(50, ct);
      }
      try
      {
        return await body(ct);
      }
      finally
      {
        try { await coordinator.TryAdvisoryUnlockAsync(shared: false, CoordinatorLockKey, CancellationToken.None); }
        catch (Exception) { }
      }
    }
    finally
    {
      _coordinatorGate.Release();
    }
  }

  public async Task<MaintenanceState> GetMaintenanceAsync(CancellationToken ct)
  {
    await using var db = await dbFactory.CreateDbContextAsync(ct);
    var row = await db.MaintenanceStates.AsNoTracking().SingleAsync(m => m.Id == 1, ct);
    var now = DateTime.UtcNow;
    if (!row.Active)
      return Inactive((ulong)row.Version);
    if (row.ExpiresAt is not { } expires || expires <= now)
    {
      await ClearRowWhenExpiredAsync(row, now, ct);
      return Inactive((ulong)row.Version);
    }
    if (row.Phase == BackupStates.PhasePreparing)
      return ToProto(row, confirmed: row.ConfirmedAt is not null);
    var check = await EvaluateAckAsync(row.Version, row.AttemptId, now, ct);
    if (check.Kind != AckKind.Confirmed)
    {
      await MarkConfirmationLostAsync(row, now, check);
      return ToProto(row, confirmed: false, confirmationLost: true);
    }
    return ToProto(row, confirmed: true);
  }

  internal async Task<MaintenanceState> GetMaintenanceStateAsync(CancellationToken ct) =>
    await GetMaintenanceAsync(ct);

  private static MaintenanceState Inactive(ulong version) => new()
  {
    Active = false,
    Phase = BackupStates.PhaseReleased,
    Version = version,
  };

  private static MaintenanceState ToProto(DbMaintenanceState row, bool confirmed, bool confirmationLost = false)
  {
    var state = new MaintenanceState
    {
      Active = true,
      Token = row.Token?.ToString() ?? string.Empty,
      Reason = row.Reason,
      AttemptId = row.AttemptId?.ToString() ?? string.Empty,
      Version = (ulong)row.Version,
      Confirmed = confirmed,
      Phase = row.Phase,
      ConfirmationLost = confirmationLost || row.ConfirmationLostAt is not null,
    };
    if (row.StartedAt is { } started) state.StartedAt = Timestamp(started);
    if (row.ExpiresAt is { } expires) state.ExpiresAt = Timestamp(expires);
    return state;
  }

  private async Task<bool> ClearRowWhenExpiredAsync(DbMaintenanceState row, DateTime now, CancellationToken ct)
  {
    return await WithCoordinatorAsync(async innerCt =>
    {
      await using var db = await dbFactory.CreateDbContextAsync(innerCt);
      var cleared = await db.MaintenanceStates
        .Where(m => m.Id == 1 && m.Active && m.Token == row.Token && m.Version == row.Version
                    && m.ExpiresAt != null && m.ExpiresAt <= now)
        .ExecuteUpdateAsync(s => s
          .SetProperty(m => m.Active, false)
          .SetProperty(m => m.Token, (Guid?)null)
          .SetProperty(m => m.Phase, BackupStates.PhaseReleased)
          .SetProperty(m => m.Reason, string.Empty)
          .SetProperty(m => m.StartedAt, (DateTime?)null)
          .SetProperty(m => m.ExpiresAt, (DateTime?)null)
          .SetProperty(m => m.AttemptId, (Guid?)null), innerCt);
      if (cleared > 0)
      {
        try { await publisher.ClearAsync((ulong)row.Version, innerCt); }
        catch (Exception ex) { logger.LogWarning(ex, "Clearing the expired maintenance state key failed"); }
      }
      return cleared > 0;
    }, ct);
  }

  /// <summary>True while a non-expired maintenance pause is active; read from ta_cfg, never cached negatively.</summary>
  public async Task<bool> IsMaintenanceActiveAsync(CancellationToken ct)
  {
    await using var db = await dbFactory.CreateDbContextAsync(ct);
    var now = DateTime.UtcNow;
    return await db.MaintenanceStates.AsNoTracking()
      .AnyAsync(m => m.Id == 1 && m.Active && m.ExpiresAt != null && m.ExpiresAt > now, ct);
  }

  private enum AckKind { Confirmed, Missing, Stale, Aborted, Unreadable }

  private readonly record struct AckResult(AckKind Kind, string Detail);

  private async Task<AckResult> EvaluateAckAsync(
    long version, Guid? attemptId, DateTime now, CancellationToken ct)
  {
    string? raw;
    try
    {
      raw = await publisher.ReadMapAckAsync(ct);
    }
    catch (OperationCanceledException) when (ct.IsCancellationRequested)
    {
      throw;
    }
    catch (Exception ex)
    {
      return new AckResult(AckKind.Unreadable, ex.Message);
    }
    var ack = MapBarrierAck.TryParse(raw);
    if (ack is null)
      return new AckResult(AckKind.Missing, "no confirmation from VmsMap");
    if (ack.Version != (ulong)version
        || (attemptId is { } id && !string.Equals(ack.AttemptId, id.ToString(), StringComparison.OrdinalIgnoreCase)))
      return new AckResult(AckKind.Missing, "confirmation belongs to another barrier version");
    if (ack.ExpiresAtUtc <= now)
      return new AckResult(AckKind.Stale, "VmsMap confirmation lease expired");
    if (string.Equals(ack.Phase, MapBarrierAck.Aborted, StringComparison.OrdinalIgnoreCase))
      return new AckResult(AckKind.Aborted,
        string.IsNullOrWhiteSpace(ack.Reason) ? "VmsMap reported a barrier violation" : ack.Reason!);
    if (ack.Phase != MapBarrierAck.Drained || ack.Participants < 1)
      return new AckResult(AckKind.Missing, "VmsMap has not confirmed all replicas drained");
    return new AckResult(AckKind.Confirmed, $"confirmed by {ack.Participants} replica(s)");
  }

  private async Task MarkConfirmationLostAsync(DbMaintenanceState row, DateTime now, AckResult check)
  {
    await using var db = await dbFactory.CreateDbContextAsync(CancellationToken.None);
    var updated = await db.MaintenanceStates
      .Where(m => m.Id == 1 && m.Active && m.Token == row.Token && m.Version == row.Version
                  && m.ConfirmationLostAt == null)
      .ExecuteUpdateAsync(s => s.SetProperty(m => m.ConfirmationLostAt, now), CancellationToken.None);
    if (updated > 0 && row.AttemptId is { } attempt)
    {
      await db.BackupRuns
        .Where(r => r.AttemptId == attempt && r.State == DbBackupRun.Running)
        .ExecuteUpdateAsync(s => s.SetProperty(r => r.BarrierConfirmed, false), CancellationToken.None);
      logger.LogError(
        "Backup barrier version {Version} lost its confirmation: {Detail}", row.Version, check.Detail);
    }
  }

  /// <summary>
  /// Called periodically while a pause is active: verifies that VmsMap's confirmation is still fresh
  /// and records a lost confirmation on the attempt so no success can be published for it. Never
  /// clears a known pause because a read failed.
  /// </summary>
  internal async Task MonitorOnceAsync(DateTime now, CancellationToken ct)
  {
    long version;
    Guid? attemptId;
    DbMaintenanceState snapshot;
    await using (var db = await dbFactory.CreateDbContextAsync(ct))
    {
      snapshot = await db.MaintenanceStates.AsNoTracking().SingleAsync(m => m.Id == 1, ct);
      if (!snapshot.Active || snapshot.ExpiresAt is not { } exp || exp <= now || snapshot.Phase != BackupStates.PhaseActive)
      {
        lock (_monitorLock)
        {
          _monitorVersion = (ulong)snapshot.Version;
          _monitorGraceStarted = false;
          _monitorLastConfirmedAtUtc = DateTime.MinValue;
        }
        return;
      }
      version = snapshot.Version;
      attemptId = snapshot.AttemptId;
    }
    if (snapshot.ConfirmationLostAt is not null)
      return;
    var check = await EvaluateAckAsync(version, attemptId, now, ct);
    if (check.Kind == AckKind.Confirmed)
    {
      lock (_monitorLock)
      {
        _monitorVersion = (ulong)version;
        _monitorLastConfirmedAtUtc = now;
        _monitorGraceStarted = true;
      }
      return;
    }
    var lost = check.Kind is AckKind.Missing or AckKind.Stale or AckKind.Aborted;
    if (check.Kind == AckKind.Unreadable)
    {
      lock (_monitorLock)
      {
        if (_monitorVersion != (ulong)version || !_monitorGraceStarted)
        {
          _monitorVersion = (ulong)version;
          _monitorLastConfirmedAtUtc = now;
          _monitorGraceStarted = true;
        }
        else if (now - _monitorLastConfirmedAtUtc > AckLease + MapAckRefresh)
        {
          lost = true;
        }
      }
    }
    if (lost)
      await MarkConfirmationLostAsync(snapshot, now, check);
  }

  public async Task<MaintenanceState> BeginMaintenanceAsync(
    uint timeoutSeconds, string? reason, string attemptId, CancellationToken ct)
  {
    if (!Guid.TryParse(attemptId, out var attempt) || attempt == Guid.Empty)
      throw new RpcException(new Status(StatusCode.InvalidArgument, "attempt_id must be a non-empty UUID"));
    var timeout = timeoutSeconds == 0
      ? DefaultMaintenanceTimeoutSeconds
      : (int)Math.Clamp(timeoutSeconds, MinMaintenanceTimeoutSeconds, MaxMaintenanceTimeoutSeconds);
    var why = string.IsNullOrWhiteSpace(reason) ? "site backup" : reason.Trim();
    var now = DateTime.UtcNow;
    var expires = now.AddSeconds(timeout);
    var token = Guid.NewGuid();

    return await WithCoordinatorAsync(async innerCt =>
    {
      await using var db = await dbFactory.CreateDbContextAsync(innerCt);
      var running = await db.BackupRuns.AsNoTracking()
        .AnyAsync(r => r.AttemptId == attempt && r.State == DbBackupRun.Running, innerCt);
      if (!running)
        throw new RpcException(new Status(StatusCode.FailedPrecondition,
          $"backup attempt '{attempt}' is not running"));

      var taken = await db.MaintenanceStates
        .Where(m => m.Id == 1 && (!m.Active || m.ExpiresAt == null || m.ExpiresAt <= now))
        .ExecuteUpdateAsync(s => s
          .SetProperty(m => m.Active, true)
          .SetProperty(m => m.Token, token)
          .SetProperty(m => m.Version, m => m.Version + 1)
          .SetProperty(m => m.AttemptId, attempt)
          .SetProperty(m => m.Phase, BackupStates.PhasePreparing)
          .SetProperty(m => m.Reason, why)
          .SetProperty(m => m.StartedAt, now)
          .SetProperty(m => m.ExpiresAt, expires)
          .SetProperty(m => m.ConfirmedAt, (DateTime?)null)
          .SetProperty(m => m.ConfirmationLostAt, (DateTime?)null), innerCt);
      if (taken == 0)
      {
        var existing = await db.MaintenanceStates.AsNoTracking().SingleAsync(m => m.Id == 1, innerCt);
        throw new RpcException(new Status(StatusCode.FailedPrecondition,
          $"maintenance pause is already active until {existing.ExpiresAt:O} ({existing.Reason})"));
      }
      var version = (ulong)await db.MaintenanceStates.AsNoTracking()
        .Where(m => m.Id == 1).Select(m => m.Version).SingleAsync(innerCt);

      async Task RollbackAsync()
      {
        await using var rollbackDb = await dbFactory.CreateDbContextAsync(CancellationToken.None);
        var cleared = await rollbackDb.MaintenanceStates
          .Where(m => m.Id == 1 && m.Active && m.Token == token && m.Version == (long)version)
          .ExecuteUpdateAsync(s => s
            .SetProperty(m => m.Active, false)
            .SetProperty(m => m.Token, (Guid?)null)
            .SetProperty(m => m.Phase, BackupStates.PhaseReleased)
            .SetProperty(m => m.Reason, string.Empty)
            .SetProperty(m => m.StartedAt, (DateTime?)null)
            .SetProperty(m => m.ExpiresAt, (DateTime?)null)
            .SetProperty(m => m.AttemptId, (Guid?)null), CancellationToken.None);
        await rollbackDb.BackupRuns
          .Where(r => r.AttemptId == attempt && r.State == DbBackupRun.Running)
          .ExecuteUpdateAsync(s => s.SetProperty(r => r.BarrierConfirmed, false), CancellationToken.None);
        if (cleared > 0)
        {
          try { await publisher.ClearAsync(version, CancellationToken.None); }
          catch (Exception ex) { logger.LogWarning(ex, "Clearing a rolled-back maintenance signal failed"); }
        }
      }

      var prepareDeadline = DateTime.UtcNow + PrepareTimeout;
      if (prepareDeadline > expires) prepareDeadline = expires;
      try
      {
        await publisher.SetAsync(
          new MaintenanceSignal(version, attempt.ToString(), token.ToString(),
            BackupStates.PhasePreparing, expires), innerCt);
      }
      catch (Exception ex)
      {
        await RollbackAsync();
        logger.LogError(ex, "Publishing the maintenance pause failed; pause was not activated");
        throw new RpcException(new Status(StatusCode.Unavailable,
          $"could not publish the maintenance pause to the other services: {ex.Message}"));
      }

      // Wait for writes already inside VmsCfg on every replica. The exclusive advisory lock is
      // granted only after every shared lock of an in-flight write has been released.
      await using var writeFence = await LockedConnection.OpenAsync(dbFactory, innerCt);
      var fenceAcquired = false;
      while (!(fenceAcquired = await writeFence.TryAdvisoryLockAsync(shared: false, BarrierLockKey, innerCt)))
      {
        if (DateTime.UtcNow >= prepareDeadline)
          break;
        await Task.Delay(AckPollInterval, innerCt);
      }
      try
      {
        if (!fenceAcquired)
        {
          await RollbackAsync();
          throw new RpcException(new Status(StatusCode.Aborted,
            "VmsCfg still has writes in flight; maintenance pause was not started"));
        }

        // Wait for the VmsMap owner's confirmation that every live replica closed and drained.
        AckResult ack;
        while (true)
        {
          var remaining = prepareDeadline - DateTime.UtcNow;
          if (remaining <= TimeSpan.Zero)
          {
            ack = new AckResult(AckKind.Missing, "VmsMap did not confirm within the preparation deadline");
            break;
          }
          ack = await EvaluateAckAsync((long)version, attempt, DateTime.UtcNow, innerCt);
          if (ack.Kind == AckKind.Confirmed) break;
          if (ack.Kind == AckKind.Aborted)
            break;
          var delay = remaining < AckPollInterval ? remaining : AckPollInterval;
          if (delay > TimeSpan.Zero) await Task.Delay(delay, innerCt);
        }
        if (ack.Kind != AckKind.Confirmed)
        {
          await RollbackAsync();
          logger.LogWarning(
            "Maintenance pause version {Version} aborted during preparation: {Detail}", version, ack.Detail);
          throw new RpcException(new Status(
            ack.Kind == AckKind.Aborted ? StatusCode.Aborted : StatusCode.Unavailable,
            $"maintenance barrier was not confirmed: {ack.Detail}"));
        }

        var confirmedAt = DateTime.UtcNow;
        await using (var confirmDb = await dbFactory.CreateDbContextAsync(innerCt))
        {
          var confirmed = await confirmDb.MaintenanceStates
            .Where(m => m.Id == 1 && m.Active && m.Token == token && m.Version == (long)version)
            .ExecuteUpdateAsync(s => s
              .SetProperty(m => m.Phase, BackupStates.PhaseActive)
              .SetProperty(m => m.ConfirmedAt, confirmedAt), innerCt);
          if (confirmed == 0)
          {
            await RollbackAsync();
            throw new RpcException(new Status(StatusCode.Aborted,
              "maintenance pause changed during preparation"));
          }
          await confirmDb.BackupRuns
            .Where(r => r.AttemptId == attempt && r.State == DbBackupRun.Running)
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.BarrierConfirmed, true), innerCt);
        }
        try
        {
          await publisher.SetAsync(
            new MaintenanceSignal(version, attempt.ToString(), token.ToString(),
              BackupStates.PhaseActive, expires), innerCt);
        }
        catch (Exception ex)
        {
          await RollbackAsync();
          logger.LogError(ex, "Publishing the active maintenance barrier failed; pause was rolled back");
          throw new RpcException(new Status(StatusCode.Unavailable,
            $"could not publish the active maintenance pause: {ex.Message}"));
        }
        lock (_monitorLock)
        {
          _monitorVersion = version;
          _monitorLastConfirmedAtUtc = confirmedAt;
          _monitorGraceStarted = true;
        }
        logger.LogInformation(
          "Maintenance pause version {Version} active for {Seconds}s ({Reason})", version, timeout, why);
        return new MaintenanceState
        {
          Active = true,
          Token = token.ToString(),
          Reason = why,
          StartedAt = Timestamp(now),
          ExpiresAt = Timestamp(expires),
          AttemptId = attempt.ToString(),
          Version = version,
          Confirmed = true,
          Phase = BackupStates.PhaseActive,
        };
      }
      finally
      {
        if (fenceAcquired)
        {
          try { await writeFence.TryAdvisoryUnlockAsync(shared: false, BarrierLockKey, CancellationToken.None); }
          catch (Exception) { }
        }
      }
    }, ct);
  }

  public async Task<OperationStatus> EndMaintenanceAsync(string? token, ulong version, CancellationToken ct)
  {
    if (!Guid.TryParse(token, out var parsed) || validatedVersion(version) is false)
      return new OperationStatus { Success = false, Message = "maintenance token or version is malformed" };
    return await WithCoordinatorAsync(async innerCt =>
    {
      await using var db = await dbFactory.CreateDbContextAsync(innerCt);
      var row = await db.MaintenanceStates.AsNoTracking().SingleAsync(m => m.Id == 1, innerCt);
      if (!row.Active)
        return new OperationStatus { Success = true, Message = "no maintenance pause was active" };
      if (row.Token != parsed || (ulong)row.Version != version)
        return new OperationStatus
        {
          Success = false,
          Message = "maintenance token does not match the active pause version",
        };
      // Even an expired row clears with its own token; the pause is lifted either way.
      var cleared = await db.MaintenanceStates
        .Where(m => m.Id == 1 && m.Active && m.Token == parsed && m.Version == (long)version)
        .ExecuteUpdateAsync(s => s
          .SetProperty(m => m.Active, false)
          .SetProperty(m => m.Token, (Guid?)null)
          .SetProperty(m => m.Phase, BackupStates.PhaseReleased)
          .SetProperty(m => m.Reason, string.Empty)
          .SetProperty(m => m.StartedAt, (DateTime?)null)
          .SetProperty(m => m.ExpiresAt, (DateTime?)null)
          .SetProperty(m => m.AttemptId, (Guid?)null), innerCt);
      if (cleared == 0)
        return new OperationStatus
        {
          Success = false,
          Message = "maintenance pause changed before it could be ended",
        };
      try { await publisher.ClearAsync(version, innerCt); }
      catch (Exception ex)
      {
        logger.LogWarning(ex, "Clearing the maintenance state key failed; its expiry still ends the pause");
      }
      logger.LogInformation("Maintenance pause version {Version} ended", version);
      return new OperationStatus { Success = true };
    }, ct);
  }

  private static bool validatedVersion(ulong version) => version > 0;

  /// <summary>
  /// Startup writes of a new replica wait out an active pause and then run under the shared write
  /// side, so a process starting during an export cannot modify ta_cfg.
  /// </summary>
  public static async Task RunStartupWritesAsync(
    SiteBackupService backup, Func<Task> body, ILogger logger, CancellationToken ct)
  {
    while (true)
    {
      try
      {
        await backup.RunWriteAsync(async () =>
        {
          await body();
          return true;
        }, ct);
        return;
      }
      catch (RpcException ex) when (ex.StatusCode == StatusCode.FailedPrecondition)
      {
        logger.LogInformation("A maintenance pause is active; waiting before startup writes");
        await Task.Delay(200, ct);
      }
    }
  }

  /// <summary>
  /// Runs a mutating VmsCfg operation under the shared side of the barrier lock. Independent writes
  /// run concurrently; while a pause is active or being prepared they are refused at once.
  /// </summary>
  public async Task<T> RunWriteAsync<T>(Func<Task<T>> body, CancellationToken ct)
  {
    await using var gate = await LockedConnection.OpenAsync(dbFactory, ct);
    if (!await gate.TryAdvisoryLockAsync(shared: true, BarrierLockKey, ct))
      throw Paused();
    try
    {
      if (await IsPausedOnConnectionAsync(gate.Connection, ct))
        throw Paused();
      return await body();
    }
    finally
    {
      try { await gate.TryAdvisoryUnlockAsync(shared: true, BarrierLockKey, CancellationToken.None); }
      catch (Exception) { }
    }
  }

  private static async Task<bool> IsPausedOnConnectionAsync(NpgsqlConnection connection, CancellationToken ct)
  {
    // A fresh database has no schema yet: a query that names maintenance_state fails at parse
    // time, so the startup migration guard must check that the table exists first.
    await using (var exists = new NpgsqlCommand(
      "SELECT EXISTS(SELECT 1 FROM information_schema.tables WHERE table_schema = current_schema() AND table_name = 'maintenance_state')",
      connection))
    {
      if (await exists.ExecuteScalarAsync(ct) is not true) return false;
    }
    await using var cmd = new NpgsqlCommand(
      "SELECT EXISTS(SELECT 1 FROM maintenance_state WHERE id = 1 AND active AND expires_at IS NOT NULL AND expires_at > now())",
      connection);
    return await cmd.ExecuteScalarAsync(ct) is true;
  }

  private static RpcException Paused() => new(new Status(StatusCode.FailedPrecondition,
    "maintenance pause is active while a Site backup is exported; retry shortly"));

  /// <summary>
  /// Startup guard for migrations: holds the shared barrier lock while the schema migrates and waits
  /// if a pause is active, so a newly started replica never writes schema during an export.
  /// </summary>
  public static async Task RunStartupMigrationAsync(
    NpgsqlDataSource dataSource, Func<CancellationToken, Task> migrate, ILogger logger, CancellationToken ct)
  {
    await using var connection = await dataSource.OpenConnectionAsync(ct);
    while (true)
    {
      await using (var lockCmd = new NpgsqlCommand("SELECT pg_advisory_lock_shared(@key)", connection))
      {
        lockCmd.Parameters.AddWithValue("key", BarrierLockKey);
        await lockCmd.ExecuteNonQueryAsync(ct);
      }
      if (await IsPausedOnConnectionAsync(connection, ct))
      {
        await using (var unlock = new NpgsqlCommand("SELECT pg_advisory_unlock_shared(@key)", connection))
        {
          unlock.Parameters.AddWithValue("key", BarrierLockKey);
          await unlock.ExecuteNonQueryAsync(ct);
        }
        logger.LogInformation("A maintenance pause is active; waiting before migrating the schema");
        await Task.Delay(200, ct);
        continue;
      }
      try
      {
        await migrate(ct);
        return;
      }
      finally
      {
        try
        {
          await using var unlock = new NpgsqlCommand("SELECT pg_advisory_unlock_shared(@key)", connection);
          unlock.Parameters.AddWithValue("key", BarrierLockKey);
          await unlock.ExecuteNonQueryAsync(CancellationToken.None);
        }
        catch (Exception) { }
      }
    }
  }
}
