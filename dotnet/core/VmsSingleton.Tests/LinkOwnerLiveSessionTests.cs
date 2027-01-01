using System.Net;
using System.Text;
using Google.Protobuf;
using Grpc.Core;
using Vms.Cfg;
using Vms.Live;
using VmsLog;
using VmsSingleton.Link;

namespace VmsSingleton.Tests;

/// <summary>Owner-side WHEP session control through the authenticated 47c link: the Site checks
/// the member camera scope, the Node executor stores the lease and addresses the assigned
/// MediaMTX with its own credentials and path prefix (plan 47g §4).</summary>
[Collection("link-transport")]
public sealed class LinkOwnerLiveSessionTests
{
  private const string LiveAppId = "vmssingleton";
  private const string StreamName = "main";
  private const string SitePrefix = "11111111-1111-1111-1111-111111111111";
  private const ulong Revision = 7;

  private static Metadata Target() =>
    new()
    {
      { LinkInvocation.TargetAppIdHeader, LiveAppId },
      { LinkInvocation.TargetServerIdHeader, LinkTestData.MemberServerId },
    };

  private static LiveOpenRequest OpenRequest(string cameraId, string mediaMtxId) => new()
  {
    CameraId = cameraId,
    StreamName = StreamName,
    Owner = "operator",
    OfferSdp = ByteString.CopyFromUtf8("v=0\r\n"),
    AssignmentRevision = Revision,
    ExpectedMediaMtxServerId = mediaMtxId,
  };

  [Fact]
  public async Task Open_renew_close_go_through_the_owner_node_and_scope_denial_stops_at_the_site()
  {
    var cameraId = Guid.NewGuid().ToString("D");
    var deniedCamera = Guid.NewGuid().ToString("D");
    await using var world = new LinkTestWorld(scope: new LinkMembershipScope
    {
      CameraIds = [cameraId],
      ClipUids = [],
      MaxLimit = 200,
    });
    world.LiveBackend.Server = new MediaMtxServer
    {
      Id = "33333333-3333-3333-3333-333333333333",
      Name = "shared-media",
      Host = "media.example",
      WebrtcPort = 8889,
      ReadUser = "site-reader",
      ReadPass = "site-read-secret",
      SitePrefix = SitePrefix,
      External = true,
      SharedAcrossSites = true,
    };
    await world.StartBothAsync();

    using var channel = world.CreateSiteLocalChannel();
    var client = new LiveSessionService.LiveSessionServiceClient(channel);

    using var open = client.OpenSessionAsync(
      OpenRequest(cameraId, world.LiveBackend.Server.Id), new CallOptions(headers: Target()));
    var opened = await open.ResponseAsync;
    Assert.Equal("ok", opened.Outcome);
    Assert.Equal("open", opened.CloseState);
    Assert.Equal(world.LiveBackend.Server.Id, opened.MediaMtxServerId);
    Assert.Equal($"{SitePrefix}/{cameraId}/{StreamName}", opened.PhysicalPath);
    Assert.Equal(LinkTestData.MemberServerId, opened.OwnerServerId);
    Assert.False(opened.Sdp.IsEmpty);

    var post = Assert.Single(world.LiveHttp.Requests, r => r.Method == HttpMethod.Post);
    Assert.Equal($"/{SitePrefix}/{cameraId}/{StreamName}/whep", post.Uri.AbsolutePath);
    Assert.Equal(
      Convert.ToBase64String(Encoding.UTF8.GetBytes("site-reader:site-read-secret")),
      post.Authorization!.Replace("Basic ", string.Empty));
    var lease = Assert.Single(world.LiveBackend.Sessions);
    Assert.Equal("open", lease.State);
    Assert.Equal($"/{SitePrefix}/{cameraId}/{StreamName}/whep/sess-1", lease.LocationPath);

    // A camera outside the member scope is refused at the Site before the Node executor runs.
    using var denied = client.OpenSessionAsync(
      OpenRequest(deniedCamera, world.LiveBackend.Server.Id), new CallOptions(headers: Target()));
    var deniedError = await Assert.ThrowsAsync<RpcException>(async () => await denied.ResponseAsync);
    Assert.Equal(StatusCode.PermissionDenied, deniedError.StatusCode);
    Assert.Single(world.LiveBackend.Sessions);

    var leaseRef = new LiveSessionRef
    {
      SessionId = opened.SessionId,
      OwnerServerId = LinkTestData.MemberServerId,
      CameraId = cameraId,
    };
    using var renew = client.RenewSessionAsync(leaseRef, new CallOptions(headers: Target()));
    var renewed = await renew.ResponseAsync;
    Assert.Equal("ok", renewed.Outcome);
    Assert.Equal("open", renewed.State);

    using var close = client.CloseSessionAsync(leaseRef, new CallOptions(headers: Target()));
    var closed = await close.ResponseAsync;
    Assert.Equal("ok", closed.Outcome);
    Assert.Equal("closed", closed.State);
    var delete = Assert.Single(world.LiveHttp.Requests, r => r.Method == HttpMethod.Delete);
    Assert.Equal($"/{SitePrefix}/{cameraId}/{StreamName}/whep/sess-1", delete.Uri.AbsolutePath);
    Assert.Equal("closed", Assert.Single(world.LiveBackend.Sessions).State);
  }

  [Fact]
  public async Task Stale_assignment_on_renew_closes_the_exact_source_session_over_the_link()
  {
    var cameraId = Guid.NewGuid().ToString("D");
    await using var world = new LinkTestWorld(scope: new LinkMembershipScope
    {
      CameraIds = [cameraId],
      ClipUids = [],
      MaxLimit = 200,
    });
    world.LiveBackend.Server = new MediaMtxServer
    {
      Id = "33333333-3333-3333-3333-333333333333",
      Name = "shared-media",
      Host = "media.example",
      WebrtcPort = 8889,
      ReadUser = "site-reader",
      ReadPass = "site-read-secret",
      SitePrefix = SitePrefix,
      External = true,
      SharedAcrossSites = true,
    };
    await world.StartBothAsync();
    using var channel = world.CreateSiteLocalChannel();
    var client = new LiveSessionService.LiveSessionServiceClient(channel);

    using var open = client.OpenSessionAsync(
      OpenRequest(cameraId, world.LiveBackend.Server.Id), new CallOptions(headers: Target()));
    var opened = await open.ResponseAsync;
    Assert.Equal("ok", opened.Outcome);

    world.LiveBackend.RenewStillCurrent = false;
    world.LiveBackend.RenewDetail = "camera moved to another node";
    using var renew = client.RenewSessionAsync(new LiveSessionRef
    {
      SessionId = opened.SessionId,
      OwnerServerId = LinkTestData.MemberServerId,
      CameraId = cameraId,
    }, new CallOptions(headers: Target()));
    var stale = await renew.ResponseAsync;
    Assert.Equal("stale_assignment", stale.Outcome);
    Assert.Equal("closed", stale.State);
    var delete = Assert.Single(world.LiveHttp.Requests, r => r.Method == HttpMethod.Delete);
    Assert.Equal($"/{SitePrefix}/{cameraId}/{StreamName}/whep/sess-1", delete.Uri.AbsolutePath);
    Assert.Equal("closed", Assert.Single(world.LiveBackend.Sessions).State);
  }
}
