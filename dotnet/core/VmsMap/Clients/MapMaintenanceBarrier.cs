using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Data.Common;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Dapr.Client;
using Grpc.Core;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace VmsMap.Clients;

/// <summary>
/// The barrier signal VmsCfg publishes ("maintenance-mode"). Its version is monotonic, the attempt
/// ties the pause to one backup run and the expiry bounds it.
/// </summary>
public sealed record MaintenanceBarrierRecord(
  ulong Version, string AttemptId, string Token, string Phase, DateTime ExpiresAtUtc)
{
  private static readonly JsonSerializerOptions Json = new()
  {
    PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true,
  };

  public static MaintenanceBarrierRecord? TryParse(string? raw)
  {
    if (string.IsNullOrWhiteSpace(raw)) return null;
    try
    {
      var record = JsonSerializer.Deserialize<MaintenanceBarrierRecord>(raw, Json);
      if (record is null || string.IsNullOrWhiteSpace(record.AttemptId)) return null;
      return record with { ExpiresAtUtc = DateTime.SpecifyKind(record.ExpiresAtUtc.ToUniversalTime(), DateTimeKind.Utc) };
    }
    catch (JsonException)
    {
      return null;
    }
  }
}

/// <summary>The confirmation VmsMap writes ("maintenance-ack:map") with a short lease.</summary>
public sealed record MapBarrierConfirmation(
  ulong Version, string AttemptId, string Phase, int Participants, DateTime ExpiresAtUtc,
  string? Reason = null)
{
  public const string Drained = "drained";
  public const string Aborted = "aborted";
  private static readonly JsonSerializerOptions Json = new()
  {
    PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
  };

  public string ToJson() => JsonSerializer.Serialize(this, Json);
}

public sealed record MaintenanceParticipant(Guid InstanceId, long DrainedVersion, long ViolationVersion);

public interface IMapBarrierStateSource
{
  Task<string?> ReadSignalAsync(CancellationToken ct);
  Task WriteConfirmationAsync(MapBarrierConfirmation confirmation, CancellationToken ct);
}

public interface IMapBarrierParticipantStore
{
  Task RegisterAsync(Guid instanceId, string instanceKey, DateTime expiresAtUtc,
    long drainedVersion, long violationVersion, CancellationToken ct);
  Task<bool> HeartbeatAsync(Guid instanceId, DateTime expiresAtUtc, CancellationToken ct);
  Task MarkDrainedAsync(Guid instanceId, ulong version, CancellationToken ct);
  Task RemoveAsync(Guid instanceId, CancellationToken ct);
  Task<IReadOnlyList<MaintenanceParticipant>> GetLiveAsync(DateTime nowUtc, CancellationToken ct);
}

/// <summary>Shared state store access: the signal VmsCfg writes and the confirmation VmsMap writes.</summary>
public sealed class DaprMapBarrierStateSource(DaprClient dapr, string stateStoreName) : IMapBarrierStateSource
{
  public const string SignalKey = "maintenance-mode";
  public const string AckKey = "maintenance-ack:map";

  public async Task<string?> ReadSignalAsync(CancellationToken ct) =>
    await dapr.GetStateAsync<string>(stateStoreName, SignalKey, cancellationToken: ct);

  public Task WriteConfirmationAsync(MapBarrierConfirmation confirmation, CancellationToken ct) =>
    dapr.SaveStateAsync(stateStoreName, AckKey, confirmation.ToJson(), cancellationToken: ct);
}

/// <summary>
/// The participant table in ta_map: which VmsMap replicas are alive, which barrier version each
/// one drained, and whether a newly started replica saw a barrier begin while it migrated. The
/// table belongs to the owner; no other service reads or writes it.
/// </summary>
public sealed class PostgresMapBarrierParticipantStore(NpgsqlDataSource dataSource) : IMapBarrierParticipantStore
{
  public async Task RegisterAsync(Guid instanceId, string instanceKey, DateTime expiresAtUtc,
    long drainedVersion, long violationVersion, CancellationToken ct)
  {
    await using var cmd = dataSource.CreateCommand("""
      INSERT INTO maintenance_participant
        (instance_id, instance_key, heartbeat_at, expires_at, drained_version, violation_version)
      VALUES ($1, $2, now(), $3, $4, $5)
      ON CONFLICT (instance_id) DO UPDATE SET
        instance_key = EXCLUDED.instance_key,
        heartbeat_at = now(),
        expires_at = EXCLUDED.expires_at,
        drained_version = GREATEST(maintenance_participant.drained_version, EXCLUDED.drained_version),
        violation_version = GREATEST(maintenance_participant.violation_version, EXCLUDED.violation_version);
      """);
    cmd.Parameters.AddWithValue(instanceId);
    cmd.Parameters.AddWithValue(instanceKey);
    cmd.Parameters.AddWithValue(expiresAtUtc);
    cmd.Parameters.AddWithValue(drainedVersion);
    cmd.Parameters.AddWithValue(violationVersion);
    await cmd.ExecuteNonQueryAsync(ct);
  }

  public async Task<bool> HeartbeatAsync(Guid instanceId, DateTime expiresAtUtc, CancellationToken ct)
  {
    await using var cmd = dataSource.CreateCommand("""
      UPDATE maintenance_participant SET heartbeat_at = now(), expires_at = $2
      WHERE instance_id = $1;
      """);
    cmd.Parameters.AddWithValue(instanceId);
    cmd.Parameters.AddWithValue(expiresAtUtc);
    return await cmd.ExecuteNonQueryAsync(ct) > 0;
  }

  public async Task MarkDrainedAsync(Guid instanceId, ulong version, CancellationToken ct)
  {
    await using var cmd = dataSource.CreateCommand("""
      UPDATE maintenance_participant
      SET drained_version = GREATEST(drained_version, $2)
      WHERE instance_id = $1;
      """);
    cmd.Parameters.AddWithValue(instanceId);
    cmd.Parameters.AddWithValue((long)version);
    await cmd.ExecuteNonQueryAsync(ct);
  }

  public async Task RemoveAsync(Guid instanceId, CancellationToken ct)
  {
    await using var cmd = dataSource.CreateCommand(
      "DELETE FROM maintenance_participant WHERE instance_id = $1;");
    cmd.Parameters.AddWithValue(instanceId);
    await cmd.ExecuteNonQueryAsync(ct);
  }

  public async Task<IReadOnlyList<MaintenanceParticipant>> GetLiveAsync(DateTime nowUtc, CancellationToken ct)
  {
    await using (var cleanup = dataSource.CreateCommand(
      "DELETE FROM maintenance_participant WHERE expires_at <= $1;"))
    {
      cleanup.Parameters.AddWithValue(nowUtc);
      await cleanup.ExecuteNonQueryAsync(ct);
    }
    await using var cmd = dataSource.CreateCommand("""
      SELECT instance_id, drained_version, violation_version
      FROM maintenance_participant WHERE expires_at > $1;
      """);
    cmd.Parameters.AddWithValue(nowUtc);
    var list = new List<MaintenanceParticipant>();
    await using var reader = await cmd.ExecuteReaderAsync(ct);
    while (await reader.ReadAsync(ct))
    {
      list.Add(new MaintenanceParticipant(
        reader.GetGuid(0), reader.GetInt64(1), reader.GetInt64(2)));
    }
    return list;
  }
}

/// <summary>
/// The VmsMap write barrier. Every mutating RPC and every database writer on every replica enters
/// it; while a barrier is observed unexpired new admissions are refused and in-flight writes are
/// counted until they finish. Replicas register in ta_map, mark the version they drained and
/// publish one confirmation with a short lease once every live replica has drained. A state-store
/// read error never clears a known pause; an expired signal still opens admission on its deadline.
/// </summary>
public sealed class MapMaintenanceGate
{
  private const string PhasePreparing = "preparing";
  private const string PhaseActive = "active";

  private readonly IMapBarrierStateSource _source;
  private readonly IMapBarrierParticipantStore _store;
  private readonly ILogger<MapMaintenanceGate> _logger;
  private readonly object _lock = new();
  private readonly AsyncLocal<bool> _reentrant = new();
  private bool _closed;
  private ulong _closedVersion;
  private string _closedAttemptId = "";
  private DateTime _closedExpiresAtUtc = DateTime.MinValue;
  private int _inFlight;
  private ulong _observedVersion;
  private ulong _drainedVersion;
  private ulong _violationVersion;
  private bool _registered;

  public Guid InstanceId { get; } = Guid.NewGuid();
  public string InstanceKey { get; } = $"{Environment.MachineName}:{Environment.ProcessId}";

  internal TimeSpan PollInterval { get; set; } = TimeSpan.FromMilliseconds(200);
  internal TimeSpan HeartbeatInterval { get; set; } = TimeSpan.FromSeconds(2);
  internal TimeSpan HeartbeatTtl { get; set; } = TimeSpan.FromSeconds(10);
  internal TimeSpan ConfirmationLease { get; set; } = TimeSpan.FromSeconds(5);
  internal TimeSpan StartupRetryTimeout { get; set; } = TimeSpan.FromSeconds(30);
  internal TimeSpan StartupRetryDelay { get; set; } = TimeSpan.FromMilliseconds(500);

  internal bool IsClosedForTest
  {
    get { lock (_lock) return _closed; }
  }

  internal int InFlightForTest
  {
    get { lock (_lock) return _inFlight; }
  }

  public MapMaintenanceGate(
    IMapBarrierStateSource source, IMapBarrierParticipantStore store, ILogger<MapMaintenanceGate> logger)
  {
    _source = source;
    _store = store;
    _logger = logger;
  }

  private static RpcException Paused(ulong version) => new(new Status(StatusCode.FailedPrecondition,
    $"map is in maintenance pause (barrier version {version}) while a Site backup is exported; retry shortly"));

  /// <summary>
  /// Admits a write. Throws FailedPrecondition while a barrier is closed; an already admitted unit
  /// of work may nest further entries without waiting or counting again.
  /// </summary>
  public IDisposable Enter()
  {
    if (_reentrant.Value)
      return NestedLease.Instance;
    ulong closedVersion;
    lock (_lock)
    {
      if (_closed)
      {
        // Automatic expiry even when the state store cannot be read.
        if (DateTime.UtcNow < _closedExpiresAtUtc)
          throw Paused(_closedVersion);
        _closed = false;
        _closedVersion = 0;
        _closedExpiresAtUtc = DateTime.MinValue;
      }
      _inFlight++;
      closedVersion = _closedVersion;
    }
    _ = closedVersion;
    _reentrant.Value = true;
    return new Lease(this);
  }

  private void Release()
  {
    _reentrant.Value = false;
    lock (_lock)
    {
      if (_inFlight > 0) _inFlight--;
    }
  }

  private sealed class Lease(MapMaintenanceGate gate) : IDisposable
  {
    private int _disposed;
    public void Dispose()
    {
      if (Interlocked.Exchange(ref _disposed, 1) == 0)
        gate.Release();
    }
  }

  private sealed class NestedLease : IDisposable
  {
    public static readonly NestedLease Instance = new();
    public void Dispose() { }
  }

  /// <summary>
  /// Called before migrations: a newly started replica waits while a barrier is active and fails
  /// closed if the shared state cannot be read at all.
  /// </summary>
  public async Task StartupAsync(CancellationToken ct)
  {
    var deadline = DateTime.UtcNow + StartupRetryTimeout;
    while (true)
    {
      string? raw;
      try
      {
        raw = await _source.ReadSignalAsync(ct);
      }
      catch (OperationCanceledException) when (ct.IsCancellationRequested)
      {
        throw;
      }
      catch (Exception ex)
      {
        if (DateTime.UtcNow >= deadline)
          throw new InvalidOperationException(
            $"Cannot read the backup maintenance barrier before starting VmsMap: {ex.Message}", ex);
        _logger.LogWarning(ex, "Reading the backup maintenance barrier at startup failed; retrying");
        await Task.Delay(StartupRetryDelay, ct);
        continue;
      }
      var record = MaintenanceBarrierRecord.TryParse(raw);
      var now = DateTime.UtcNow;
      if (IsActive(record, now))
      {
        lock (_lock)
        {
          _observedVersion = Math.Max(_observedVersion, record!.Version);
          _closed = true;
          _closedVersion = record.Version;
          _closedAttemptId = record.AttemptId;
          _closedExpiresAtUtc = record.ExpiresAtUtc;
        }
        _logger.LogInformation(
          "Maintenance barrier version {Version} is active; waiting before migrating VmsMap", record!.Version);
        await Task.Delay(PollInterval, ct);
        continue;
      }
      lock (_lock)
      {
        if (record is not null) _observedVersion = Math.Max(_observedVersion, record.Version);
        _closed = false;
        _closedVersion = 0;
        _closedExpiresAtUtc = DateTime.MinValue;
      }
      return;
    }
  }

  /// <summary>
  /// Called after migrations: registers this replica as a participant, or records a violation if
  /// a barrier began while the schema migration was running.
  /// </summary>
  public async Task AfterMigrationsAsync(CancellationToken ct)
  {
    string? raw;
    try
    {
      raw = await _source.ReadSignalAsync(ct);
    }
    catch (OperationCanceledException) when (ct.IsCancellationRequested)
    {
      throw;
    }
    catch (Exception ex)
    {
      throw new InvalidOperationException(
        $"Cannot verify the backup maintenance barrier after migrations: {ex.Message}", ex);
    }
    var record = MaintenanceBarrierRecord.TryParse(raw);
    var now = DateTime.UtcNow;
    var active = IsActive(record, now);
    lock (_lock)
    {
      if (record is not null) _observedVersion = Math.Max(_observedVersion, record.Version);
      if (active)
      {
        _closed = true;
        _closedVersion = record!.Version;
        _closedAttemptId = record.AttemptId;
        _closedExpiresAtUtc = record.ExpiresAtUtc;
        _violationVersion = record.Version;
      }
    }
    if (active)
    {
      await _store.RegisterAsync(InstanceId, InstanceKey, now + HeartbeatTtl,
        drainedVersion: 0, violationVersion: (long)record!.Version, ct);
      _logger.LogError(
        "A maintenance barrier version {Version} began while VmsMap was migrating; recording a violation",
        record.Version);
    }
    else
    {
      await _store.RegisterAsync(InstanceId, InstanceKey, now + HeartbeatTtl,
        drainedVersion: 0, violationVersion: 0, ct);
    }
    lock (_lock) _registered = true;
  }

  private static bool IsActive(MaintenanceBarrierRecord? record, DateTime now) =>
    record is not null
    && (record.Phase == PhasePreparing || record.Phase == PhaseActive)
    && record.ExpiresAtUtc > now;

  public async Task HeartbeatAsync(CancellationToken ct) => await HeartbeatAtAsync(DateTime.UtcNow, ct);

  internal async Task HeartbeatAtAsync(DateTime nowUtc, CancellationToken ct)
  {
    if (!_registered) return;
    var updated = await _store.HeartbeatAsync(InstanceId, nowUtc + HeartbeatTtl, ct);
    if (updated) return;
    long drained, violation;
    lock (_lock)
    {
      drained = (long)_drainedVersion;
      violation = (long)_violationVersion;
    }
    await _store.RegisterAsync(InstanceId, InstanceKey, nowUtc + HeartbeatTtl, drained, violation, ct);
  }

  /// <summary>
  /// One barrier evaluation: reads the current signal, closes or opens admission, records the
  /// drained version once no write is in flight and publishes the owner's confirmation.
  /// </summary>
  public async Task MonitorOnceAsync(DateTime nowUtc, CancellationToken ct)
  {
    string? raw;
    try
    {
      raw = await _source.ReadSignalAsync(ct);
    }
    catch (OperationCanceledException) when (ct.IsCancellationRequested)
    {
      throw;
    }
    catch (Exception ex)
    {
      // Never clear a known pause because the state store could not be read: the admission state
      // stays closed until a successful read releases it or its own deadline expires.
      _logger.LogWarning(ex, "Reading the maintenance barrier failed; keeping the current admission state");
      lock (_lock)
      {
        if (_closed && nowUtc >= _closedExpiresAtUtc)
        {
          _closed = false;
          _closedVersion = 0;
          _closedExpiresAtUtc = DateTime.MinValue;
        }
      }
      return;
    }

    var record = MaintenanceBarrierRecord.TryParse(raw);
    bool closed;
    ulong version = 0;
    string attemptId = "";
    lock (_lock)
    {
      if (record is not null && record.Version < _observedVersion)
        return;
      if (record is not null)
        _observedVersion = Math.Max(_observedVersion, record.Version);
      if (IsActive(record, nowUtc))
      {
        if (!_closed || _closedVersion != record!.Version)
          _logger.LogInformation(
            "Maintenance barrier version {Version} ({Phase}) closed map writes", record.Version, record.Phase);
        _closed = true;
        _closedVersion = record!.Version;
        _closedAttemptId = record.AttemptId;
        _closedExpiresAtUtc = record.ExpiresAtUtc;
        closed = true;
        version = record.Version;
        attemptId = record.AttemptId;
      }
      else
      {
        if (_closed)
          _logger.LogInformation("Maintenance barrier version {Version} released map writes", _closedVersion);
        _closed = false;
        _closedVersion = 0;
        _closedExpiresAtUtc = DateTime.MinValue;
        closed = false;
      }
    }
    if (!closed) return;

    bool quiescent;
    lock (_lock)
      quiescent = _inFlight == 0;
    if (!quiescent)
      return;
    bool needDrain;
    lock (_lock)
      needDrain = _drainedVersion < version;
    if (needDrain)
    {
      await _store.MarkDrainedAsync(InstanceId, version, ct);
      lock (_lock) _drainedVersion = Math.Max(_drainedVersion, version);
    }

    var live = await _store.GetLiveAsync(nowUtc, ct);
    if (live.Count == 0)
      return;
    var violating = live.FirstOrDefault(p => p.ViolationVersion == (long)version);
    if (violating is not null)
    {
      await PublishAsync(new MapBarrierConfirmation(
        version, attemptId, MapBarrierConfirmation.Aborted, live.Count,
        nowUtc + ConfirmationLease,
        $"replica {violating.InstanceId} started or migrated during the barrier"), ct);
      return;
    }
    if (!live.All(p => p.DrainedVersion >= (long)version))
      return;
    await PublishAsync(new MapBarrierConfirmation(
      version, attemptId, MapBarrierConfirmation.Drained, live.Count,
      nowUtc + ConfirmationLease), ct);
  }

  private async Task PublishAsync(MapBarrierConfirmation confirmation, CancellationToken ct)
  {
    try
    {
      await _source.WriteConfirmationAsync(confirmation, ct);
    }
    catch (OperationCanceledException) when (ct.IsCancellationRequested)
    {
      throw;
    }
    catch (Exception ex)
    {
      // Without a refreshed lease VmsCfg aborts the attempt; the pause stays closed.
      _logger.LogWarning(ex, "Publishing the VmsMap barrier confirmation failed");
    }
  }

  public async Task StopAsync(CancellationToken ct)
  {
    try
    {
      await _store.RemoveAsync(InstanceId, ct);
    }
    catch (Exception ex)
    {
      _logger.LogWarning(ex, "Removing the VmsMap maintenance participant failed");
    }
  }
}

/// <summary>Heartbeats this replica and evaluates the barrier continuously.</summary>
public sealed class MapMaintenanceBarrierService(
  MapMaintenanceGate gate, ILogger<MapMaintenanceBarrierService> logger) : BackgroundService
{
  public override async Task StartAsync(CancellationToken cancellationToken)
  {
    // Evaluate once before the gRPC server starts accepting requests so the admission state is
    // current before the first write can arrive.
    try
    {
      await gate.HeartbeatAsync(cancellationToken);
      await gate.MonitorOnceAsync(DateTime.UtcNow, cancellationToken);
    }
    catch (Exception ex) when (ex is not OperationCanceledException)
    {
      logger.LogWarning(ex, "Initial maintenance barrier evaluation failed");
    }
    await base.StartAsync(cancellationToken);
  }

  protected override async Task ExecuteAsync(CancellationToken stoppingToken)
  {
    var lastHeartbeat = DateTime.UtcNow;
    try
    {
      while (!stoppingToken.IsCancellationRequested)
      {
        try
        {
          var now = DateTime.UtcNow;
          if (now - lastHeartbeat >= gate.HeartbeatInterval)
          {
            await gate.HeartbeatAtAsync(now, stoppingToken);
            lastHeartbeat = now;
          }
          await gate.MonitorOnceAsync(now, stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
          return;
        }
        catch (Exception ex)
        {
          logger.LogWarning(ex, "Maintenance barrier monitor tick failed");
        }
        try { await Task.Delay(gate.PollInterval, stoppingToken); }
        catch (OperationCanceledException) { return; }
      }
    }
    finally
    {
      await gate.StopAsync(CancellationToken.None);
    }
  }
}

/// <summary>Shared state so a SaveChanges hold also covers the commands it executes.</summary>
public sealed class MapMaintenanceWriteState
{
  internal ConcurrentDictionary<DbContext, IDisposable> Saves { get; } = new();
}

/// <summary>Holds the write gate for a whole SaveChanges (including its implicit commit).</summary>
public sealed class MapMaintenanceSaveInterceptor(
  MapMaintenanceGate gate, MapMaintenanceWriteState state) : SaveChangesInterceptor
{
  public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
    DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
  {
    Acquire(eventData.Context);
    return base.SavingChangesAsync(eventData, result, cancellationToken);
  }

  public override InterceptionResult<int> SavingChanges(
    DbContextEventData eventData, InterceptionResult<int> result)
  {
    Acquire(eventData.Context);
    return base.SavingChanges(eventData, result);
  }

  private void Acquire(DbContext? context)
  {
    if (context is null) return;
    if (state.Saves.ContainsKey(context)) return;
    state.Saves[context] = gate.Enter();
  }

  public override ValueTask<int> SavedChangesAsync(
    SaveChangesCompletedEventData eventData, int result, CancellationToken cancellationToken = default)
  {
    Release(eventData.Context);
    return base.SavedChangesAsync(eventData, result, cancellationToken);
  }

  public override int SavedChanges(SaveChangesCompletedEventData eventData, int result)
  {
    Release(eventData.Context);
    return base.SavedChanges(eventData, result);
  }

  public override Task SaveChangesFailedAsync(
    DbContextErrorEventData eventData, CancellationToken cancellationToken = default)
  {
    Release(eventData.Context);
    return base.SaveChangesFailedAsync(eventData, cancellationToken);
  }

  public override void SaveChangesFailed(DbContextErrorEventData eventData)
  {
    Release(eventData.Context);
    base.SaveChangesFailed(eventData);
  }

  private void Release(DbContext? context)
  {
    if (context is not null && state.Saves.TryRemove(context, out var hold))
      hold.Dispose();
  }
}

/// <summary>
/// Holds the write gate for standalone DML commands (ExecuteUpdate, ExecuteDelete, raw SQL) that
/// do not go through SaveChanges; commands inside a held SaveChanges are already covered.
/// </summary>
public sealed class MapMaintenanceCommandInterceptor(
  MapMaintenanceGate gate, MapMaintenanceWriteState state) : DbCommandInterceptor
{
  private readonly ConcurrentDictionary<(DbContext? Context, DbCommand Command), IDisposable> _commands = new();

  private static bool IsDmlWrite(string sql)
  {
    var span = sql.AsSpan().TrimStart();
    while (span.StartsWith("--"))
    {
      var newline = span.IndexOf('\n');
      if (newline < 0) return false;
      span = span[(newline + 1)..].TrimStart();
    }
    if (span.Length == 0) return false;
    if (span.StartsWith("INSERT", StringComparison.OrdinalIgnoreCase)) return true;
    if (span.StartsWith("UPDATE", StringComparison.OrdinalIgnoreCase)) return true;
    if (span.StartsWith("DELETE", StringComparison.OrdinalIgnoreCase)) return true;
    if (span.StartsWith("TRUNCATE", StringComparison.OrdinalIgnoreCase)) return true;
    if (span.StartsWith("COPY", StringComparison.OrdinalIgnoreCase)) return true;
    return false;
  }

  public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
    DbCommand command, CommandEventData eventData, InterceptionResult<int> result,
    CancellationToken cancellationToken = default)
  {
    Acquire(command, eventData.Context);
    return base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
  }

  public override InterceptionResult<int> NonQueryExecuting(
    DbCommand command, CommandEventData eventData, InterceptionResult<int> result)
  {
    Acquire(command, eventData.Context);
    return base.NonQueryExecuting(command, eventData, result);
  }

  private void Acquire(DbCommand command, DbContext? context)
  {
    if (context is not null && state.Saves.ContainsKey(context)) return;
    if (!IsDmlWrite(command.CommandText)) return;
    if (_commands.ContainsKey((context, command))) return;
    _commands[(context, command)] = gate.Enter();
  }

  public override ValueTask<int> NonQueryExecutedAsync(
    DbCommand command, CommandExecutedEventData eventData, int result,
    CancellationToken cancellationToken = default)
  {
    Release(command, eventData.Context);
    return base.NonQueryExecutedAsync(command, eventData, result, cancellationToken);
  }

  public override int NonQueryExecuted(
    DbCommand command, CommandExecutedEventData eventData, int result)
  {
    Release(command, eventData.Context);
    return base.NonQueryExecuted(command, eventData, result);
  }

  public override Task CommandFailedAsync(
    DbCommand command, CommandErrorEventData eventData, CancellationToken cancellationToken = default)
  {
    Release(command, eventData.Context);
    return base.CommandFailedAsync(command, eventData, cancellationToken);
  }

  public override void CommandFailed(DbCommand command, CommandErrorEventData eventData)
  {
    Release(command, eventData.Context);
    base.CommandFailed(command, eventData);
  }

  private void Release(DbCommand command, DbContext? context)
  {
    if (_commands.TryRemove((context, command), out var hold))
      hold.Dispose();
  }
}
