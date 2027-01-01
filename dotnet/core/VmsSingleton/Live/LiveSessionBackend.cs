using Grpc.Core;
using Vms.Cfg;

namespace VmsSingleton.Live;

/// <summary>The Node-side view of its local VmsCfg live-session lease API and assigned servers.</summary>
public interface ILiveSessionBackend
{
  Task<LiveSessionRecord> BeginAsync(BeginLiveSessionRequest request, CancellationToken ct);
  Task<LiveSessionRecord> CompleteAsync(CompleteLiveSessionRequest request, CancellationToken ct);
  Task<RenewLiveSessionResponse> RenewAsync(RenewLiveSessionRequest request, CancellationToken ct);
  Task<LiveSessionRecord> CloseAsync(CloseLiveSessionRequest request, CancellationToken ct);
  Task<LiveSessionRecord> GetAsync(string sessionId, string ownerServerId, CancellationToken ct);
  Task<ListLiveSessionsResponse> ListAsync(ListLiveSessionsRequest request, CancellationToken ct);
  Task<MediaMtxServer?> GetMediaMtxServerAsync(string serverId, CancellationToken ct);
}

/// <summary>Production backend: the Node's own local VmsCfg (never the Site's).</summary>
public sealed class CfgLiveSessionBackend(CfgService.CfgServiceClient cfg) : ILiveSessionBackend
{
  private static readonly TimeSpan CallTimeout = TimeSpan.FromSeconds(5);

  private static CallOptions Options(CancellationToken ct) =>
    new(deadline: DateTime.UtcNow.Add(CallTimeout), cancellationToken: ct);

  public Task<LiveSessionRecord> BeginAsync(BeginLiveSessionRequest request, CancellationToken ct) =>
    cfg.BeginLiveSessionAsync(request, Options(ct)).ResponseAsync;

  public Task<LiveSessionRecord> CompleteAsync(CompleteLiveSessionRequest request, CancellationToken ct) =>
    cfg.CompleteLiveSessionAsync(request, Options(ct)).ResponseAsync;

  public Task<RenewLiveSessionResponse> RenewAsync(RenewLiveSessionRequest request, CancellationToken ct) =>
    cfg.RenewLiveSessionAsync(request, Options(ct)).ResponseAsync;

  public Task<LiveSessionRecord> CloseAsync(CloseLiveSessionRequest request, CancellationToken ct) =>
    cfg.CloseLiveSessionAsync(request, Options(ct)).ResponseAsync;

  public Task<LiveSessionRecord> GetAsync(string sessionId, string ownerServerId, CancellationToken ct) =>
    cfg.GetLiveSessionAsync(
      new GetLiveSessionRequest { SessionId = sessionId, OwnerServerId = ownerServerId },
      Options(ct)).ResponseAsync;

  public Task<ListLiveSessionsResponse> ListAsync(ListLiveSessionsRequest request, CancellationToken ct) =>
    cfg.ListLiveSessionsAsync(request, Options(ct)).ResponseAsync;

  public async Task<MediaMtxServer?> GetMediaMtxServerAsync(string serverId, CancellationToken ct)
  {
    var response = await cfg.ListMediaMtxServersAsync(
      new ListMediaMtxServersRequest(), Options(ct)).ResponseAsync;
    return response.Servers.FirstOrDefault(s =>
      string.Equals(s.Id, serverId, StringComparison.OrdinalIgnoreCase));
  }
}

/// <summary>Server id of the Node hosting this executor, resolved from the link membership.</summary>
public sealed record LiveNodeIdentity(string ServerId);
