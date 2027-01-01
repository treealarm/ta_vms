using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Google.Protobuf;
using Microsoft.Extensions.Logging.Abstractions;
using Vms.Cfg;
using Vms.Live;
using VmsLog;
using VmsSingleton.Live;
using VmsSingleton.Tests;

namespace VmsSingleton.Tests;

public sealed class LiveSessionExecutorTests
{
  private const string MemberServer = "vms-east";
  private const string CameraId = "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa";
  private const string StreamName = "main";
  private const string SitePrefix = "11111111-1111-1111-1111-111111111111";
  private const string OfferSdp = "v=0\r\no=- 1 1 IN IP4 127.0.0.1\r\n";

  private sealed class ManualTime : TimeProvider
  {
    public DateTimeOffset Now { get; set; } = new(2027, 1, 1, 12, 0, 0, TimeSpan.Zero);
    public override DateTimeOffset GetUtcNow() => Now;
  }

  private sealed class Harness : IDisposable
  {
    public InMemoryLiveSessionBackend Backend { get; } = new();
    public InMemoryLiveHttpHandler Handler { get; } = new();
    public ManualTime Time { get; } = new();
    public Dictionary<string, int> Order { get; } = new(StringComparer.Ordinal);
    public LiveSessionExecutor Executor { get; }

    public Harness(string? sitePrefix = SitePrefix)
    {
      Backend.Server = new Vms.Cfg.MediaMtxServer
      {
        Id = "33333333-3333-3333-3333-333333333333",
        Name = "shared-media",
        Host = "media.example",
        WebrtcPort = 8889,
        ReadUser = "vms_read",
        ReadPass = "read-secret",
        SitePrefix = sitePrefix ?? string.Empty,
        SharedAcrossSites = !string.IsNullOrEmpty(sitePrefix),
        External = !string.IsNullOrEmpty(sitePrefix),
      };
      Backend.Time = Time;
      Executor = new LiveSessionExecutor(
        Backend,
        new HttpClient(Handler),
        new LiveNodeIdentity(MemberServer),
        Time,
        NullLogger<LiveSessionExecutor>.Instance);
    }

    public LiveOpenRequest Request(string camera = CameraId, string stream = StreamName) => new()
    {
      CameraId = camera,
      StreamName = stream,
      Owner = "operator",
      OfferSdp = ByteString.CopyFromUtf8(OfferSdp),
      AssignmentRevision = 2,
      ExpectedMediaMtxServerId = Backend.Server!.Id,
    };

    public void Dispose() => Handler.Dispose();
  }

  [Fact]
  public async Task Open_posts_with_prefix_and_auth_binds_verified_location_before_returning_sdp()
  {
    using var h = new Harness();
    string? stateAtPost = null;
    h.Handler.Handler = request =>
    {
      stateAtPost = h.Backend.Sessions.Single().State;
      var path = request.RequestUri!.AbsolutePath[..^"/whep".Length];
      var content = new ByteArrayContent(Encoding.UTF8.GetBytes("v=0\r\nanswer"));
      content.Headers.ContentType = new MediaTypeHeaderValue("application/sdp");
      var response = new HttpResponseMessage(HttpStatusCode.Created) { Content = content };
      response.Headers.Location = new Uri($"{path}/whep/sess-abc?token=xyz", UriKind.Relative);
      return response;
    };

    var result = await h.Executor.OpenAsync(h.Request(), CancellationToken.None);

    Assert.Equal(LiveSessionExecutor.OutcomeOk, result.Outcome);
    Assert.Equal("pending", stateAtPost);
    Assert.Equal("v=0\r\nanswer", Encoding.UTF8.GetString(result.Sdp.ToByteArray()));
    Assert.Equal("application/sdp", result.ContentType);
    Assert.Equal(201, result.HttpStatus);

    var post = Assert.Single(h.Handler.Requests);
    Assert.Equal(HttpMethod.Post, post.Method);
    Assert.Equal($"/{SitePrefix}/{CameraId}/{StreamName}/whep", post.Uri.AbsolutePath);
    var expectedAuth = new AuthenticationHeaderValue(
      "Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes("vms_read:read-secret"))).ToString();
    Assert.Equal(expectedAuth, post.Authorization);
    Assert.Equal("application/sdp", post.ContentType);

    var lease = h.Backend.Sessions.Single();
    Assert.Equal("open", lease.State);
    Assert.Equal($"/{SitePrefix}/{CameraId}/{StreamName}/whep/sess-abc?token=xyz", lease.LocationPath);
    Assert.Equal(SitePrefix + "/" + CameraId + "/" + StreamName, lease.PhysicalPath);
  }

  [Fact]
  public async Task Dedicated_server_keeps_the_short_path()
  {
    using var h = new Harness(sitePrefix: null);
    var result = await h.Executor.OpenAsync(h.Request(), CancellationToken.None);
    Assert.Equal(LiveSessionExecutor.OutcomeOk, result.Outcome);
    Assert.Equal($"/{CameraId}/{StreamName}/whep", h.Handler.Requests.Single().Uri.AbsolutePath);
    Assert.Equal($"/{CameraId}/{StreamName}/whep/sess-1", h.Backend.Sessions.Single().LocationPath);
  }

  [Theory]
  [InlineData(null)]
  [InlineData("")]
  [InlineData("http://other.example:8889/{PATH}/whep/sess-1")]
  [InlineData("https://media.example:8889/{PATH}/whep/sess-1")]
  [InlineData("http://media.example:9999/{PATH}/whep/sess-1")]
  [InlineData("//evil.example/{PATH}/whep/sess-1")]
  [InlineData("../outside/sess-1")]
  [InlineData("/{OTHER}/x/whep/sess-1")]
  [InlineData("/{PREFIX}/{CAMERA}/{STREAM}/whep/../other/whep/sess-1")]
  public async Task Unverified_or_missing_location_never_returns_sdp_or_sends_delete(string? template)
  {
    using var h = new Harness();
    h.Handler.HandlePost((request, path) =>
    {
      var content = new ByteArrayContent(Encoding.UTF8.GetBytes("v=0\r\nanswer"));
      content.Headers.ContentType = new MediaTypeHeaderValue("application/sdp");
      var response = new HttpResponseMessage(HttpStatusCode.Created) { Content = content };
      if (template is not null)
      {
        var raw = template
          .Replace("{PATH}", path.Trim('/'))
          .Replace("{PREFIX}", SitePrefix)
          .Replace("{CAMERA}", CameraId)
          .Replace("{STREAM}", StreamName)
          .Replace("{OTHER}", "other-prefix");
        response.Headers.TryAddWithoutValidation("Location", raw);
      }
      return response;
    });

    var result = await h.Executor.OpenAsync(h.Request(), CancellationToken.None);

    Assert.Equal(LiveSessionExecutor.OutcomeBindingFailed, result.Outcome);
    Assert.True(result.Sdp.IsEmpty);
    Assert.DoesNotContain(h.Handler.Requests, r => r.Method == HttpMethod.Delete);
    Assert.Equal("close_unconfirmed", h.Backend.Sessions.Single().State);
  }

  [Fact]
  public async Task Failure_between_post_and_binding_save_closes_the_exact_session_and_never_returns_sdp()
  {
    using var h = new Harness();
    h.Backend.CompleteException = new InvalidOperationException("local VmsCfg unavailable");
    var result = await h.Executor.OpenAsync(h.Request(), CancellationToken.None);

    Assert.Equal(LiveSessionExecutor.OutcomeBindingFailed, result.Outcome);
    Assert.True(result.Sdp.IsEmpty);
    var delete = Assert.Single(h.Handler.Requests, r => r.Method == HttpMethod.Delete);
    Assert.Equal(
      $"/{SitePrefix}/{CameraId}/{StreamName}/whep/sess-1",
      delete.Uri.AbsolutePath);
    Assert.Equal("closed", h.Backend.Sessions.Single().State);
  }

  [Fact]
  public async Task Renew_extends_open_and_stale_assignment_closes_the_stored_session()
  {
    using var h = new Harness();
    var opened = await h.Executor.OpenAsync(h.Request(), CancellationToken.None);
    var lease = h.Backend.Sessions.Single();
    var firstExpiry = lease.ExpiresAt;
    h.Time.Now = h.Time.Now.AddSeconds(30);

    var renewed = await h.Executor.RenewAsync(Ref(opened.SessionId), CancellationToken.None);
    Assert.Equal("ok", renewed.Outcome);
    Assert.Equal("open", renewed.State);
    Assert.Equal(LiveSessionExecutor.OpenLeaseSeconds, renewed.LeaseSeconds);
    Assert.True(h.Backend.Sessions.Single().ExpiresAt.ToDateTime() > firstExpiry.ToDateTime());

    h.Backend.RenewStillCurrent = false;
    h.Backend.RenewDetail = "camera assignment revision changed";
    var stale = await h.Executor.RenewAsync(Ref(opened.SessionId), CancellationToken.None);
    Assert.Equal("stale_assignment", stale.Outcome);
    Assert.Equal("closed", stale.State);
    var delete = Assert.Single(h.Handler.Requests, r => r.Method == HttpMethod.Delete);
    Assert.Equal(
      $"/{SitePrefix}/{CameraId}/{StreamName}/whep/sess-1",
      delete.Uri.AbsolutePath);
    Assert.Equal("closed", h.Backend.Sessions.Single().State);
  }

  [Fact]
  public async Task Close_uses_stored_server_and_location_and_sweep_retries_unconfirmed()
  {
    using var h = new Harness();
    var opened = await h.Executor.OpenAsync(h.Request(), CancellationToken.None);
    var lease = h.Backend.Sessions.Single();
    Assert.Equal("open", lease.State);

    // Close with DELETE unavailable leaves close_unconfirmed; the server row's address can change
    // or the camera can move, because close uses the recorded server id/origin/path.
    h.Handler.DeleteFails = true;
    var failed = await h.Executor.CloseAsync(Ref(opened.SessionId), CancellationToken.None);
    Assert.Equal(LiveSessionExecutor.OutcomeCloseUnconfirmed, failed.Outcome);
    Assert.Equal("close_unconfirmed", failed.State);

    h.Handler.DeleteFails = false;
    h.Time.Now = h.Time.Now.AddSeconds(61);
    await h.Executor.SweepAsync(CancellationToken.None);

    var closed = h.Backend.Sessions.Single();
    Assert.Equal("closed", closed.State);
    Assert.Equal(2, h.Handler.Requests.Count(r => r.Method == HttpMethod.Delete));
    Assert.All(h.Handler.Requests.Where(r => r.Method == HttpMethod.Delete), r =>
      Assert.Equal($"/{SitePrefix}/{CameraId}/{StreamName}/whep/sess-1", r.Uri.AbsolutePath));
  }

  [Fact]
  public async Task Sweep_closes_expired_open_and_marks_orphan_pending_without_delete()
  {
    using var h = new Harness();
    // Expired open session.
    var opened = await h.Executor.OpenAsync(h.Request(), CancellationToken.None);
    var openLease = h.Backend.Sessions.Single(s => s.SessionId == opened.SessionId);
    Assert.Equal("open", openLease.State);

    // A pending session with no verified Location (crash before result recorded): no DELETE is
    // possible and none is sent to an unverified address; it is recorded as close_unconfirmed.
    var orphan = Guid.NewGuid().ToString("N");
    await h.Backend.BeginAsync(new BeginLiveSessionRequest
    {
      SessionId = orphan,
      OwnerServerId = MemberServer,
      CameraId = Guid.NewGuid().ToString("D"),
      StreamName = StreamName,
      Owner = "operator",
      ExpectedMediaMtxServerId = h.Backend.Server!.Id,
      ExpectedAssignmentRevision = 2,
      LeaseSeconds = 30,
    }, CancellationToken.None);

    h.Time.Now = h.Time.Now.AddSeconds(61);
    await h.Executor.SweepAsync(CancellationToken.None);

    Assert.Equal("closed", h.Backend.Sessions.Single(s => s.SessionId == opened.SessionId).State);
    var marked = h.Backend.Sessions.Single(s => s.SessionId == orphan);
    Assert.Equal("close_unconfirmed", marked.State);
    Assert.Contains("pending", marked.CloseDetail);
    Assert.Single(h.Handler.Requests, r => r.Method == HttpMethod.Delete);
  }

  [Fact]
  public async Task Close_rejects_wrong_owner_or_camera_and_never_uses_foreign_location()
  {
    using var h = new Harness();
    var opened = await h.Executor.OpenAsync(h.Request(), CancellationToken.None);

    var wrongOwner = await h.Executor.CloseAsync(
      new LiveSessionRef { SessionId = opened.SessionId, OwnerServerId = "other", CameraId = CameraId },
      CancellationToken.None);
    Assert.Equal(LiveSessionExecutor.OutcomeForbidden, wrongOwner.Outcome);

    var wrongCamera = await h.Executor.CloseAsync(
      new LiveSessionRef { SessionId = opened.SessionId, OwnerServerId = MemberServer, CameraId = "other-camera" },
      CancellationToken.None);
    Assert.Equal(LiveSessionExecutor.OutcomeForbidden, wrongCamera.Outcome);
    Assert.DoesNotContain(h.Handler.Requests, r => r.Method == HttpMethod.Delete);
  }

  private static LiveSessionRef Ref(string sessionId) => new()
  {
    SessionId = sessionId,
    OwnerServerId = MemberServer,
    CameraId = CameraId,
  };
}

internal static class InMemoryLiveHttpHandlerExtensions
{
  public static void HandlePost(
    this InMemoryLiveHttpHandler handler,
    Func<HttpRequestMessage, string, HttpResponseMessage> postHandler)
  {
    handler.Handler = request => request.Method == HttpMethod.Post &&
                                 request.RequestUri!.AbsolutePath.EndsWith("/whep", StringComparison.Ordinal)
      ? postHandler(request, request.RequestUri.AbsolutePath[..^"/whep".Length])
      : new HttpResponseMessage(HttpStatusCode.OK);
  }
}
