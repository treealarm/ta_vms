using Vms.Cfg;

namespace VmsFs.Tests;

public sealed class OwnNodePairingTests
{
  private const string ServerId = "vms-hall";
  private const string FsId = "vmsfs-hall";
  private const string OnvifId = "vmsonvif-hall";
  private const string RoiId = "roitrc-hall";

  private static MediaServerNode Node(string? roiId = RoiId) => new()
  {
    ServerId = ServerId,
    FsId = FsId,
    OnvifId = OnvifId,
    LoggerId = "vmslogger-hall",
    RoiId = roiId ?? string.Empty,
  };

  [Fact]
  public void Resolves_the_node_by_the_fs_app_id_and_not_by_the_video_server_id()
  {
    var servers = new[] { Node() };

    var resolved = OwnNodePairing.Resolve(servers, FsId);

    Assert.NotNull(resolved);
    Assert.Equal(ServerId, resolved.Value.ServerId);
    Assert.Equal(OnvifId, resolved.Value.OnvifAppId);
    Assert.Equal(RoiId, resolved.Value.RoiAppId);
    Assert.Null(OwnNodePairing.Resolve(servers, ServerId));
  }

  [Fact]
  public void Matches_case_insensitively_like_the_pairing_parser()
  {
    var resolved = OwnNodePairing.Resolve(new[] { Node() }, FsId.ToUpperInvariant());

    Assert.NotNull(resolved);
    Assert.Equal(ServerId, resolved.Value.ServerId);
    Assert.Equal(OnvifId, resolved.Value.OnvifAppId);
  }

  [Fact]
  public void A_node_without_onvif_or_without_optional_roi_keeps_its_scope()
  {
    var withoutOnvif = new MediaServerNode { ServerId = ServerId, FsId = FsId, LoggerId = "l" };
    var withoutRoi = Node(roiId: string.Empty);

    Assert.Null(OwnNodePairing.Resolve(new[] { withoutOnvif }, FsId));
    var resolved = OwnNodePairing.Resolve(new[] { withoutRoi }, FsId);
    Assert.NotNull(resolved);
    Assert.Equal(ServerId, resolved.Value.ServerId);
    Assert.Equal(OnvifId, resolved.Value.OnvifAppId);
    Assert.Null(resolved.Value.RoiAppId);
  }
}
