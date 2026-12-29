using VmsLog;
using System.Collections.Concurrent;
using Dapr.Client;
using Vms.Analytics;
using Vms.Cfg;

namespace VmsSingleton;

/// <summary>The deployment's VmsAnalytics instances, from VmsCfg's node registry.</summary>
public interface IAnalyticsInstanceDirectory
{
  Task<IReadOnlyList<string>> ListAnalyticsIdsAsync(CancellationToken ct);
  VmsAnalyticsService.VmsAnalyticsServiceClient ClientFor(string analyticsId);
}

/// <summary>
/// Reads the node registry (ListMediaServers -> analytics_id) for a short TTL. A failed read
/// throws rather than returning an empty list: the purge then keeps the device deleting instead
/// of treating an unavailable VmsCfg as "no analytics history left".
/// </summary>
public sealed class CfgAnalyticsInstanceDirectory(CfgService.CfgServiceClient cfg)
  : IAnalyticsInstanceDirectory
{
  private static readonly TimeSpan Ttl = TimeSpan.FromSeconds(30);
  private readonly SemaphoreSlim _lock = new(1, 1);
  private readonly ConcurrentDictionary<string, VmsAnalyticsService.VmsAnalyticsServiceClient> _clients =
    new(StringComparer.OrdinalIgnoreCase);
  private volatile IReadOnlyList<string>? _ids;
  private DateTime _fetchedAtUtc = DateTime.MinValue;

  public async Task<IReadOnlyList<string>> ListAnalyticsIdsAsync(CancellationToken ct)
  {
    var ids = _ids;
    if (ids is not null && DateTime.UtcNow - _fetchedAtUtc < Ttl)
      return ids;

    await _lock.WaitAsync(ct);
    try
    {
      ids = _ids;
      if (ids is not null && DateTime.UtcNow - _fetchedAtUtc < Ttl)
        return ids;

      var resp = await cfg.ListMediaServersAsync(new ListMediaServersRequest(), cancellationToken: ct);
      ids = resp.Servers
        .Where(s => !string.IsNullOrWhiteSpace(s.AnalyticsId))
        .Select(s => s.AnalyticsId)
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .OrderBy(id => id, StringComparer.Ordinal)
        .ToList();
      _ids = ids;
      _fetchedAtUtc = DateTime.UtcNow;
      return ids;
    }
    finally
    {
      _lock.Release();
    }
  }

  public VmsAnalyticsService.VmsAnalyticsServiceClient ClientFor(string analyticsId) =>
    _clients.GetOrAdd(analyticsId, static id =>
      new VmsAnalyticsService.VmsAnalyticsServiceClient(DaprInvocation.CreateInvoker(id)));
}

// VmsAnalytics's part of a device's history: detection rows, their embeddings and crop files. The
// watch check, processing-gate wait and file-before-row ordering live in each node's VmsAnalytics;
// this fans the purge out to every registered instance, because a row and its crop may have been
// written by the node the camera lived on before a move. Each instance purges only the rows with
// its own server_id (and deletes only files on its own disk).
public sealed class AnalyticsDeviceHistoryOwner(
  IAnalyticsInstanceDirectory directory,
  ILogger<AnalyticsDeviceHistoryOwner> logger) : IDeviceHistoryOwner
{
  private static readonly TimeSpan CallTimeout = TimeSpan.FromSeconds(15);

  public string Name => "analytics";

  public async Task<bool> PurgeBatchAsync(
    string kind, string id, int batchSize, CancellationToken ct)
  {
    IReadOnlyList<string> analyticsIds;
    try
    {
      analyticsIds = await directory.ListAnalyticsIdsAsync(ct);
    }
    catch (OperationCanceledException) when (ct.IsCancellationRequested)
    {
      throw;
    }
    catch (Exception ex)
    {
      // VmsCfg/its sidecar unreachable: keep the device deleting (remaining) rather than report
      // history gone while instances may still hold it.
      logger.LogWarning(ex, "Listing analytics instances for device purge failed; keeping {Kind} '{Id}'", kind, id);
      return true;
    }

    if (analyticsIds.Count == 0)
      return false;

    var request = new PurgeDeviceHistoryBatchRequest
    {
      SourceKind = kind,
      SourceId = id,
      BatchSize = batchSize,
    };

    var tasks = analyticsIds.Select(analyticsId => PurgeOnAsync(analyticsId, request, ct));
    var results = await Task.WhenAll(tasks);
    return results.Any(remaining => remaining);
  }

  private async Task<bool> PurgeOnAsync(
    string analyticsId, PurgeDeviceHistoryBatchRequest request, CancellationToken ct)
  {
    try
    {
      var response = await directory.ClientFor(analyticsId).PurgeDeviceHistoryBatchAsync(
        request,
        deadline: DateTime.UtcNow.Add(CallTimeout),
        cancellationToken: ct);
      return response.Remaining;
    }
    catch (OperationCanceledException) when (ct.IsCancellationRequested)
    {
      throw;
    }
    catch (Exception ex)
    {
      // One node not answering means its slice may still be there: keep remaining so the purge
      // is retried rather than marking the history deleted.
      logger.LogWarning(ex,
        "Analytics instance '{AnalyticsId}' failed to purge {Kind} '{Id}'; keeping the device deleting",
        analyticsId, request.SourceKind, request.SourceId);
      return true;
    }
  }
}
