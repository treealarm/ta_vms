using Microsoft.EntityFrameworkCore;
using Vms.Cfg;

namespace VmsCfg;

/// <summary>One process's confirmation of the applied configuration generation it reconciled.</summary>
public sealed record NodeConfigConsumerConfirmation(
  string ConsumerId, ulong Generation, string Error, DateTime UpdatedAt);

public sealed record NodeConfigCommandAdmissionResult(
  bool Allowed,
  ulong AppliedGeneration,
  string BlockedBy,
  ulong ConfirmedGeneration,
  string Reason);

/// <summary>
/// Node-local confirmations of applied configuration generations. A report is monotonic per
/// consumer_id: an older generation is ignored and never overwrites a newer confirmation or its
/// execution error. A consumer that is still on an old generation reports that old value while
/// the Node already runs a newer one, which is what makes lag visible and gates dependent command
/// groups without blocking independent ones.
/// </summary>
public sealed class NodeConfigConsumerStorage(IDbContextFactory<VmsCfgDbContext> dbFactory)
{
  public const int MaxErrorLength = 2000;

  public async Task<OperationStatus> ReportAsync(
    string serverId, string consumerId, ulong generation, string error, CancellationToken ct)
  {
    var server = (serverId ?? string.Empty).Trim();
    var consumer = (consumerId ?? string.Empty).Trim();
    if (server.Length == 0 || consumer.Length == 0)
      return Failure("server_id and consumer_id are required");
    if (generation > long.MaxValue)
      return Failure("generation is out of range");
    var detail = Truncate(error ?? string.Empty);

    await using var db = await dbFactory.CreateDbContextAsync(ct);
    var state = await db.NodeConfigStates.AsNoTracking()
      .SingleOrDefaultAsync(s => s.Id == 1, ct);
    if (state is null
        || state.Status != NodeConfigApplyStatuses.Applied
        || !string.Equals(state.ActiveServerId, server, StringComparison.Ordinal)
        || state.ActiveGeneration is not { } active
        || active < 0)
      return Failure($"node configuration for '{server}' is not applied");
    if ((ulong)active < generation)
      return Failure(
        $"reported generation {generation} exceeds the applied generation {active}");

    // ON CONFLICT is the bulk upsert EF cannot express. The WHERE keeps a stale report from
    // lowering a newer confirmation or replacing its execution error.
    await db.Database.ExecuteSqlInterpolatedAsync($"""
      INSERT INTO node_config_consumer (consumer_id, generation, error, updated_at)
      VALUES ({consumer}, {(long)generation}, {detail}, now())
      ON CONFLICT (consumer_id) DO UPDATE SET
        generation = EXCLUDED.generation,
        error = EXCLUDED.error,
        updated_at = now()
      WHERE EXCLUDED.generation >= node_config_consumer.generation;
      """, ct);
    return new OperationStatus { Success = true };
  }

  public async Task<IReadOnlyList<NodeConfigConsumerConfirmation>> GetAsync(CancellationToken ct)
  {
    await using var db = await dbFactory.CreateDbContextAsync(ct);
    var rows = await db.NodeConfigConsumers.AsNoTracking()
      .OrderBy(c => c.ConsumerId)
      .ToListAsync(ct);
    return rows.Select(ToConfirmation).ToList();
  }

  public async Task<NodeConfigCommandAdmissionResult> CheckCommandAsync(
    string serverId, ulong requiredGeneration, IReadOnlyList<string> consumerIds, CancellationToken ct)
  {
    var server = (serverId ?? string.Empty).Trim();
    if (server.Length == 0)
      return Denied(0, string.Empty, 0, "server_id is required");
    if (requiredGeneration > long.MaxValue)
      return Denied(0, string.Empty, 0, "required_generation is out of range");

    await using var db = await dbFactory.CreateDbContextAsync(ct);
    var state = await db.NodeConfigStates.AsNoTracking()
      .SingleOrDefaultAsync(s => s.Id == 1, ct);
    if (state is null
        || state.Status != NodeConfigApplyStatuses.Applied
        || !string.Equals(state.ActiveServerId, server, StringComparison.Ordinal)
        || state.ActiveGeneration is not { } active
        || active < 0)
      return Denied(0, string.Empty, 0, $"node configuration for '{server}' is not applied");

    var applied = (ulong)active;
    if (applied < requiredGeneration)
      return Denied(
        applied, string.Empty, applied,
        $"node has applied generation {applied}, required {requiredGeneration}");

    var required = (consumerIds ?? [])
      .Select(id => (id ?? string.Empty).Trim())
      .Where(id => id.Length > 0)
      .Distinct(StringComparer.Ordinal)
      .ToList();
    if (required.Count == 0)
      return new NodeConfigCommandAdmissionResult(true, applied, string.Empty, applied, string.Empty);

    var rows = await db.NodeConfigConsumers.AsNoTracking()
      .Where(c => required.Contains(c.ConsumerId))
      .ToDictionaryAsync(c => c.ConsumerId, StringComparer.Ordinal, ct);

    ulong minimumConfirmed = ulong.MaxValue;
    foreach (var consumer in required)
    {
      if (!rows.TryGetValue(consumer, out var row))
        return Denied(
          applied, consumer, 0,
          $"consumer '{consumer}' has not confirmed any configuration generation");
      var confirmed = row.Generation > 0 ? (ulong)row.Generation : 0;
      minimumConfirmed = Math.Min(minimumConfirmed, confirmed);
      if (confirmed < requiredGeneration)
        return Denied(
          applied, consumer, confirmed,
          $"consumer '{consumer}' confirmed generation {confirmed}, required {requiredGeneration}");
    }
    return new NodeConfigCommandAdmissionResult(
      true, applied, string.Empty,
      minimumConfirmed == ulong.MaxValue ? applied : minimumConfirmed, string.Empty);
  }

  private static NodeConfigCommandAdmissionResult Denied(
    ulong applied, string blockedBy, ulong confirmed, string reason) =>
    new(false, applied, blockedBy, confirmed, reason);

  private static NodeConfigConsumerConfirmation ToConfirmation(DbNodeConfigConsumer row) =>
    new(row.ConsumerId, row.Generation > 0 ? (ulong)row.Generation : 0, row.Error, row.UpdatedAt);

  private static OperationStatus Failure(string message) => new() { Success = false, Message = message };

  private static string Truncate(string value) =>
    value.Length <= MaxErrorLength ? value : value[..MaxErrorLength];
}

/// <summary>Latest Node configuration observation persisted on the Site for its UI.</summary>
public sealed record NodeConfigSiteReport(
  string Status,
  string Detail,
  ulong AppliedGeneration,
  DateTime ObservedAt,
  IReadOnlyList<NodeConfigConsumerConfirmation> Consumers,
  DateTime? AppliedAt = null);

/// <summary>
/// Site-side storage of the Node's latest apply state and consumer confirmations, reported from
/// the link heartbeat. Kept separate from the Site's own authority generation so lag and
/// execution errors stay independent.
/// </summary>
public sealed class NodeConfigReportStorage(IDbContextFactory<VmsCfgDbContext> dbFactory)
{
  private static readonly HashSet<string> Statuses = new(StringComparer.Ordinal)
  {
    NodeConfigApplyStatuses.Unprovisioned,
    NodeConfigApplyStatuses.Applied,
    NodeConfigApplyStatuses.Corrupt,
  };

  public async Task<OperationStatus> ReportAsync(
    string serverId,
    string status,
    string detail,
    ulong appliedGeneration,
    IReadOnlyList<(string ConsumerId, ulong Generation, string Error)> consumers,
    CancellationToken ct,
    DateTime? appliedAt = null)
  {
    var server = (serverId ?? string.Empty).Trim();
    if (server.Length == 0)
      return new OperationStatus { Success = false, Message = "server_id is required" };
    var normalizedStatus = (status ?? string.Empty).Trim().ToLowerInvariant();
    if (!Statuses.Contains(normalizedStatus))
      return new OperationStatus
      {
        Success = false,
        Message = $"unknown node configuration status '{status}'",
      };
    if (appliedGeneration > long.MaxValue)
      return new OperationStatus { Success = false, Message = "applied_generation is out of range" };

    var normalized = new Dictionary<string, (ulong Generation, string Error)>(StringComparer.Ordinal);
    foreach (var consumer in consumers ?? [])
    {
      var id = (consumer.ConsumerId ?? string.Empty).Trim();
      if (id.Length == 0)
        return new OperationStatus { Success = false, Message = "consumer_id must not be empty" };
      if (consumer.Generation > long.MaxValue)
        return new OperationStatus { Success = false, Message = "consumer generation is out of range" };
      normalized[id] = (consumer.Generation, Truncate(consumer.Error ?? string.Empty));
    }

    await using var db = await dbFactory.CreateDbContextAsync(ct);
    if (!await db.MediaServerNodes.AsNoTracking().AnyAsync(n => n.ServerId == server, ct))
      return new OperationStatus { Success = false, Message = $"node '{server}' is not registered" };

    var detailText = Truncate(detail ?? string.Empty);
    await using var tx = await db.Database.BeginTransactionAsync(ct);
    await db.Database.ExecuteSqlInterpolatedAsync($"""
      INSERT INTO node_config_report
        (server_id, status, detail, applied_generation, observed_at, applied_at)
      VALUES ({server}, {normalizedStatus}, {detailText}, {(long)appliedGeneration}, now(), {appliedAt})
      ON CONFLICT (server_id) DO UPDATE SET
        status = EXCLUDED.status,
        detail = EXCLUDED.detail,
        applied_generation = EXCLUDED.applied_generation,
        observed_at = now(),
        applied_at = EXCLUDED.applied_at;
      """, ct);
    await db.Database.ExecuteSqlInterpolatedAsync(
      $"DELETE FROM node_config_report_consumer WHERE server_id = {server};", ct);
    foreach (var (consumerId, value) in normalized)
    {
      await db.Database.ExecuteSqlInterpolatedAsync($"""
        INSERT INTO node_config_report_consumer
          (server_id, consumer_id, generation, error, updated_at)
        VALUES ({server}, {consumerId}, {(long)value.Generation}, {value.Error}, now());
        """, ct);
    }
    await tx.CommitAsync(ct);
    return new OperationStatus { Success = true };
  }

  public async Task<IReadOnlyDictionary<string, NodeConfigSiteReport>> GetAsync(
    IReadOnlyCollection<string> serverIds, CancellationToken ct)
  {
    if (serverIds.Count == 0)
      return new Dictionary<string, NodeConfigSiteReport>(StringComparer.Ordinal);
    var ids = serverIds.Distinct(StringComparer.Ordinal).ToList();
    await using var db = await dbFactory.CreateDbContextAsync(ct);
    var reports = await db.NodeConfigReports.AsNoTracking()
      .Where(r => ids.Contains(r.ServerId))
      .ToListAsync(ct);
    if (reports.Count == 0)
      return new Dictionary<string, NodeConfigSiteReport>(StringComparer.Ordinal);
    var consumers = await db.NodeConfigReportConsumers.AsNoTracking()
      .Where(c => ids.Contains(c.ServerId))
      .ToListAsync(ct);
    var byServer = consumers
      .GroupBy(c => c.ServerId, StringComparer.Ordinal)
      .ToDictionary(
        g => g.Key,
        g => (IReadOnlyList<NodeConfigConsumerConfirmation>)g
          .OrderBy(c => c.ConsumerId, StringComparer.Ordinal)
          .Select(c => new NodeConfigConsumerConfirmation(
            c.ConsumerId, c.Generation > 0 ? (ulong)c.Generation : 0, c.Error, c.UpdatedAt))
          .ToList(),
        StringComparer.Ordinal);
    return reports.ToDictionary(
      r => r.ServerId,
      r => new NodeConfigSiteReport(
        r.Status,
        r.Detail,
        r.AppliedGeneration > 0 ? (ulong)r.AppliedGeneration : 0,
        r.ObservedAt,
        byServer.GetValueOrDefault(r.ServerId, []),
        r.AppliedAt),
      StringComparer.Ordinal);
  }

  private static string Truncate(string value) =>
    value.Length <= NodeConfigConsumerStorage.MaxErrorLength
      ? value
      : value[..NodeConfigConsumerStorage.MaxErrorLength];
}
