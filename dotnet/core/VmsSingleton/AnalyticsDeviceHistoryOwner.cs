using VmsLog;
using System.Collections.Concurrent;
using Dapr.Client;
using Vms.Analytics;
using Vms.Cfg;
using VmsSingleton.Link;

namespace VmsSingleton;

/// <summary>
/// What the analytics history owner lookup found: addressable instances, proof that this
/// deployment never had analytics, or an owner that cannot be reached.
/// </summary>
public enum AnalyticsOwnerOutcome
{
  Instances,
  NeverExisted,
  Unavailable,
}

public sealed record AnalyticsOwnerLookup(
  AnalyticsOwnerOutcome Outcome, IReadOnlyList<string> Ids, string? Reason = null)
{
  public static AnalyticsOwnerLookup OfInstances(IReadOnlyList<string> ids) =>
    new(AnalyticsOwnerOutcome.Instances, ids);
  public static AnalyticsOwnerLookup NeverExisted { get; } =
    new(AnalyticsOwnerOutcome.NeverExisted, []);
  public static AnalyticsOwnerLookup Unavailable(string reason) =>
    new(AnalyticsOwnerOutcome.Unavailable, [], reason);
}

/// <summary>The deployment's VmsAnalytics instances, from VmsCfg's node registry.</summary>
public interface IAnalyticsInstanceDirectory
{
  Task<AnalyticsOwnerLookup> LookupAsync(CancellationToken ct);
  VmsAnalyticsService.VmsAnalyticsServiceClient ClientFor(string analyticsId);
}

/// <summary>
/// Reads the node registry for a short TTL: active nodes with analytics_id from ListMediaServers,
/// and every registered node's analytics_id (including historical rows) from ListNodes. A failed
/// read throws rather than answering "never existed": the purge then keeps the device deleting
/// instead of treating an unavailable VmsCfg as "no analytics history left".
/// </summary>
public sealed class CfgAnalyticsInstanceDirectory(
  CfgService.CfgServiceClient cfg,
  AnalyticsAvailability? availability = null,
  ISiteLinkMethodClient? directLink = null) : IAnalyticsInstanceDirectory
{
  private static readonly TimeSpan Ttl = TimeSpan.FromSeconds(30);
  private readonly AnalyticsAvailability _availability =
    availability ?? AnalyticsAvailability.FromEnvironment();
  private readonly SemaphoreSlim _lock = new(1, 1);
  private readonly ConcurrentDictionary<string, VmsAnalyticsService.VmsAnalyticsServiceClient> _clients =
    new(StringComparer.OrdinalIgnoreCase);
  private volatile AnalyticsOwnerLookup? _lookup;
  private volatile IReadOnlyDictionary<string, string> _serversByAnalytics =
    new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
  private DateTime _fetchedAtUtc = DateTime.MinValue;

  public async Task<AnalyticsOwnerLookup> LookupAsync(CancellationToken ct)
  {
    var lookup = _lookup;
    if (lookup is not null && DateTime.UtcNow - _fetchedAtUtc < Ttl)
      return lookup;

    await _lock.WaitAsync(ct);
    try
    {
      lookup = _lookup;
      if (lookup is not null && DateTime.UtcNow - _fetchedAtUtc < Ttl)
        return lookup;

      var active = await cfg.ListMediaServersAsync(new ListMediaServersRequest(), cancellationToken: ct);
      var activeIds = active.Servers
        .Where(s => !string.IsNullOrWhiteSpace(s.AnalyticsId))
        .Select(s => s.AnalyticsId)
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .OrderBy(id => id, StringComparer.Ordinal)
        .ToList();

      if (activeIds.Count > 0)
      {
        _serversByAnalytics = active.Servers
          .Where(s => !string.IsNullOrWhiteSpace(s.AnalyticsId))
          .GroupBy(s => s.AnalyticsId, StringComparer.OrdinalIgnoreCase)
          .ToDictionary(g => g.Key, g => g.First().ServerId, StringComparer.OrdinalIgnoreCase);
        lookup = _availability.Unavailable
          ? AnalyticsOwnerLookup.Unavailable(_availability.Reason!)
          : AnalyticsOwnerLookup.OfInstances(activeIds);
      }
      else
      {
        var nodes = await cfg.ListNodesAsync(new Google.Protobuf.WellKnownTypes.Empty(), cancellationToken: ct);
        var historical = nodes.Nodes
          .Where(n => !string.IsNullOrWhiteSpace(n.AnalyticsId))
          .ToList();
        if (historical.Count == 0)
        {
          lookup = AnalyticsOwnerLookup.NeverExisted;
        }
        else
        {
          lookup = _availability.Unavailable
            ? AnalyticsOwnerLookup.Unavailable(_availability.Reason!)
            : AnalyticsOwnerLookup.Unavailable(
              "analytics instances of historical or inactive nodes are not addressable");
        }
      }

      _lookup = lookup;
      _fetchedAtUtc = DateTime.UtcNow;
      return lookup;
    }
    finally
    {
      _lock.Release();
    }
  }

  public VmsAnalyticsService.VmsAnalyticsServiceClient ClientFor(string analyticsId)
  {
    if (_availability.Unavailable)
      throw new InvalidOperationException(_availability.Reason);
    if (directLink is not null)
    {
      var serverId = _serversByAnalytics.TryGetValue(analyticsId, out var mapped) ? mapped : null;
      return _clients.GetOrAdd(analyticsId + "\n" + serverId, _ =>
        new VmsAnalyticsService.VmsAnalyticsServiceClient(
          new LinkDirectCallInvoker(directLink, analyticsId, serverId)));
    }
    return _clients.GetOrAdd(analyticsId, static id =>
      new VmsAnalyticsService.VmsAnalyticsServiceClient(DaprInvocation.CreateInvoker(id)));
  }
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
    AnalyticsOwnerLookup lookup;
    try
    {
      lookup = await directory.LookupAsync(ct);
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

    switch (lookup.Outcome)
    {
      case AnalyticsOwnerOutcome.NeverExisted:
        // No active or historical node names an analytics instance: this deployment never had
        // analytics history to purge.
        logger.LogDebug(
          "No analytics history owner exists in this deployment; {Kind} '{Id}' has nothing to purge",
          kind, id);
        return false;

      case AnalyticsOwnerOutcome.Unavailable:
        // The owner exists or may exist (historical pair, disabled Site profile) but cannot be
        // asked or is explicitly off until 47f: completion would be a false success.
        logger.LogWarning(
          "Analytics history owner is unavailable ({Reason}); keeping {Kind} '{Id}' deleting",
          lookup.Reason, kind, id);
        return true;

      case AnalyticsOwnerOutcome.Instances:
        break;

      default:
        throw new InvalidOperationException($"Unknown analytics owner outcome {lookup.Outcome}");
    }

    var analyticsIds = lookup.Ids;
    if (analyticsIds.Count == 0)
      return true;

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
