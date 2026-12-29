using VmsLog;
using Dapr.Client;
using Vms.Cfg;
using Vms.Fs;

namespace VmsOnvif;

/// <summary>The VmsAnalytics instance of this node, or null when the node names none.</summary>
/// <remarks>
/// An interface rather than the gRPC client itself so the ONVIF forwarders can be tested without
/// a sidecar; <see cref="ServerPairRegistry"/> fills it in after InitAsync.
/// </remarks>
public interface IAnalyticsClientProvider
{
  Vms.Analytics.VmsAnalyticsService.VmsAnalyticsServiceClient? AnalyticsClient { get; }
}

/// The VmsFs this instance talks to, and the VmsAnalytics of this node.
///
/// One entry rather than a map: VmsOnvif is pinned to a node now, and the only cameras it ever sees
/// are that node's, so every FS call goes to that node's VmsFs and every ONVIF forward goes to that
/// node's VmsAnalytics. Resolved from VmsCfg at startup so the pairing stays declared in one place
/// (MEDIA_SERVER_PAIRS) instead of a second env var that could drift from it.
public class ServerPairRegistry(CfgService.CfgServiceClient cfg, string ownServerId) : IAnalyticsClientProvider
{
  private string? _fsId;
  private string? _analyticsId;
  private Vms.Analytics.VmsAnalyticsService.VmsAnalyticsServiceClient? _analyticsClient;

  public async Task InitAsync(CancellationToken ct = default)
  {
    var resp = await cfg.ListMediaServersAsync(new ListMediaServersRequest(), cancellationToken: ct);

    var own = resp.Servers.FirstOrDefault(
      s => string.Equals(s.ServerId, ownServerId, StringComparison.OrdinalIgnoreCase));
    if (own is null)
      throw new InvalidOperationException(
        $"Server '{ownServerId}' is not listed in MEDIA_SERVER_PAIRS — check OWN_SERVER_ID");
    if (string.IsNullOrWhiteSpace(own.FsId))
      throw new InvalidOperationException($"Server '{ownServerId}' has no FS paired in MEDIA_SERVER_PAIRS");

    _fsId = own.FsId;
    _analyticsId = own.AnalyticsId;
    _analyticsClient = null;
  }

  public FsService.FsServiceClient GetFsClient()
  {
    var fsId = _fsId ?? throw new InvalidOperationException("ServerPairRegistry not initialized");
    return new FsService.FsServiceClient(DaprInvocation.CreateInvoker(fsId));
  }

  /// <summary>The analytics app id of this node; empty when the node runs no analytics.</summary>
  public string AnalyticsId => _analyticsId ?? string.Empty;

  /// <summary>
  /// Client of this node's VmsAnalytics, or null when none is paired. Null means ONVIF forwarding
  /// is off — a documented optional feature, like a node naming no roi_id.
  /// </summary>
  public Vms.Analytics.VmsAnalyticsService.VmsAnalyticsServiceClient? AnalyticsClient =>
    string.IsNullOrWhiteSpace(_analyticsId)
      ? null
      : _analyticsClient ??= new Vms.Analytics.VmsAnalyticsService.VmsAnalyticsServiceClient(
          DaprInvocation.CreateInvoker(_analyticsId));
}
