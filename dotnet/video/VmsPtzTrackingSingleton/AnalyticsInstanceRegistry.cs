using VmsLog;
using System.Collections.Concurrent;
using Dapr.Client;
using Vms.Analytics;
using Vms.Cfg;

namespace VmsPtzTrackingSingleton;

/// <summary>The VmsAnalytics instances this service reads live detections from.</summary>
public interface IAnalyticsInstances
{
  /// <summary>Why archive analytics is disabled in this profile, or null when it is available.</summary>
  string? UnavailableReason { get; }
  IReadOnlyList<string> Ids { get; }
  Task RefreshAsync(CancellationToken ct);
  VmsAnalyticsService.VmsAnalyticsServiceClient ClientFor(string analyticsId);
}

/// <summary>
/// Discovers the VmsAnalytics instances from VmsCfg's node registry (MediaServerNode.analytics_id).
/// A failed read keeps the previous list: an unavailable VmsCfg must not tear down the live
/// streaming pumps. A changed analytics_id or a removed node is applied on the next successful
/// response.
/// </summary>
public sealed class AnalyticsInstanceRegistry : IAnalyticsInstances
{
  internal static readonly TimeSpan RefreshInterval = TimeSpan.FromSeconds(30);
  private static readonly TimeSpan RetryAfterFailure = TimeSpan.FromSeconds(5);

  private readonly Func<CancellationToken, Task<ListMediaServersResponse>> _list;
  private readonly ILogger<AnalyticsInstanceRegistry> _logger;
  private readonly Func<string, VmsAnalyticsService.VmsAnalyticsServiceClient> _clientFactory;
  private readonly AnalyticsAvailability _availability;
  private readonly ConcurrentDictionary<string, VmsAnalyticsService.VmsAnalyticsServiceClient> _clients = new(StringComparer.OrdinalIgnoreCase);
  private readonly SemaphoreSlim _refreshLock = new(1, 1);
  private volatile IReadOnlyList<string> _ids = [];
  private volatile IReadOnlyDictionary<string, string> _serversByAnalytics =
    new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
  private long _nextRefreshTicks;

  public AnalyticsInstanceRegistry(
    CfgService.CfgServiceClient cfg, ILogger<AnalyticsInstanceRegistry> logger,
    IServiceInvokerFactory invokers)
    : this(
      ct => cfg.ListMediaServersAsync(new ListMediaServersRequest(), cancellationToken: ct).ResponseAsync,
      logger, null, null, invokers)
  {
  }

  internal AnalyticsInstanceRegistry(
    Func<CancellationToken, Task<ListMediaServersResponse>> list,
    ILogger<AnalyticsInstanceRegistry> logger,
    Func<string, VmsAnalyticsService.VmsAnalyticsServiceClient>? clientFactory,
    AnalyticsAvailability? availability = null,
    IServiceInvokerFactory? invokers = null)
  {
    _list = list;
    _logger = logger;
    _availability = availability ?? AnalyticsAvailability.FromEnvironment();
    _clientFactory = clientFactory
      ?? (appId => new VmsAnalyticsService.VmsAnalyticsServiceClient(
        invokers is null
          ? DaprInvocation.CreateInvoker(appId)
          : invokers.Get(ServiceTarget.Node(
            ServiceKinds.Analytics, appId,
            _serversByAnalytics.TryGetValue(appId, out var serverId) ? serverId : null))));
  }

  public string? UnavailableReason => _availability.Unavailable ? _availability.Reason : null;

  public IReadOnlyList<string> Ids => _availability.Unavailable ? [] : _ids;

  /// <summary>Marks the next RefreshAsync as due now (a device-config-changed signal).</summary>
  public void RequestRefresh() => Interlocked.Exchange(ref _nextRefreshTicks, 0);

  public VmsAnalyticsService.VmsAnalyticsServiceClient ClientFor(string analyticsId)
  {
    if (_availability.Unavailable)
      throw new InvalidOperationException(_availability.Reason);
    var serverId = _serversByAnalytics.TryGetValue(analyticsId, out var mapped) ? mapped : string.Empty;
    return _clients.GetOrAdd(analyticsId + "\n" + serverId, _ => _clientFactory(analyticsId));
  }

  public async Task RefreshAsync(CancellationToken ct)
  {
    if (_availability.Unavailable)
    {
      // New Site before 47f: no node analytics are addressed, even if a test pair names one.
      _ids = [];
      return;
    }

    var now = DateTime.UtcNow.Ticks;
    var next = Interlocked.Read(ref _nextRefreshTicks);
    if (now < next)
      return;

    await _refreshLock.WaitAsync(ct);
    try
    {
      now = DateTime.UtcNow.Ticks;
      if (now < _nextRefreshTicks)
        return;

      try
      {
        var resp = await _list(ct);
        var pairs = resp.Servers
          .Where(s => !string.IsNullOrWhiteSpace(s.AnalyticsId))
          .GroupBy(s => s.AnalyticsId, StringComparer.OrdinalIgnoreCase)
          .ToDictionary(g => g.Key, g => g.First().ServerId, StringComparer.OrdinalIgnoreCase);
        _serversByAnalytics = pairs;
        _ids = pairs.Keys.OrderBy(id => id, StringComparer.Ordinal).ToList();
        _nextRefreshTicks = now + RefreshInterval.Ticks;
      }
      catch (OperationCanceledException) when (ct.IsCancellationRequested)
      {
        throw;
      }
      catch (Exception ex)
      {
        // Keep the previous list: transient VmsCfg outage must not stop working streams.
        _logger.LogWarning(ex, "Reading the analytics instances from VmsCfg failed; keeping the previous list");
        _nextRefreshTicks = now + RetryAfterFailure.Ticks;
      }
    }
    finally
    {
      _refreshLock.Release();
    }
  }
}
