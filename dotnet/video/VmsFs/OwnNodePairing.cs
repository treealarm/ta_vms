using Vms.Cfg;

namespace VmsFs;

/// <summary>
/// Resolves the node this VmsFs belongs to from its own MEDIA_SERVER_PAIRS entry in VmsCfg.
/// VmsFs is started with APP_ID equal to its paired fs_id (never the video server id, which is the
/// video service's APP_ID); the match is against <see cref="MediaServerNode.FsId"/>, and the
/// returned server id scopes liveness, edge import and ROI work to this node.
/// </summary>
public static class OwnNodePairing
{
  public static MediaServerNode? Find(
    IEnumerable<MediaServerNode> servers, string fsAppId) =>
    servers.FirstOrDefault(s =>
      string.Equals(s.FsId, fsAppId, StringComparison.OrdinalIgnoreCase));

  public static (string ServerId, string OnvifAppId, string? RoiAppId)? Resolve(
    IEnumerable<MediaServerNode> servers, string fsAppId)
  {
    var match = Find(servers, fsAppId);
    if (match is null || string.IsNullOrWhiteSpace(match.OnvifId))
      return null;
    return (match.ServerId, match.OnvifId, string.IsNullOrWhiteSpace(match.RoiId) ? null : match.RoiId);
  }
}
