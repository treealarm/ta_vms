using System.Net;
using System.Text;
using Google.Protobuf;
using Grpc.Core;
using Vms.Cfg;
using Vms.Live;
using VmsLog;
using web_srv.Types.Dto;

namespace web_srv.Tests;

public sealed class WhepProxyTests
{
  private const string CameraId = "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa";
  private const string StreamName = "main";
  private const string Owner = "operator";
  private const string OwnerServer = "vms-east";
  private const string MediaMtxId = "33333333-3333-3333-3333-333333333333";
  private const string Prefix = "11111111-1111-1111-1111-111111111111";
  private const ulong Revision = 3;
  private const string OfferSdp = "v=0\r\no=- 1 1 IN IP4 127.0.0.1\r\n";
  private const string AnswerSdp = "v=0\r\no=- 2 2 IN IP4 127.0.0.1\r\n";

  private sealed record RecordedCall(string Method, object Request, CallOptions Options);

  private sealed class FakeLiveInvoker : CallInvoker
  {
    private readonly object _gate = new();
    private readonly List<RecordedCall> _calls = [];
    public Func<string, object, object>? Handler { get; set; }
    public IReadOnlyList<RecordedCall> Calls
    {
      get { lock (_gate) return _calls.ToList(); }
    }

    public override AsyncUnaryCall<TResponse> AsyncUnaryCall<TRequest, TResponse>(
      Method<TRequest, TResponse> method, string? host, CallOptions options, TRequest request)
    {
      lock (_gate) _calls.Add(new RecordedCall(method.Name, request!, options));
      try
      {
        var response = Handler is null
          ? (object)new LiveSessionStatus { Outcome = "ok", State = "closed" }
          : Handler(method.Name, request!);
        return new AsyncUnaryCall<TResponse>(
          Task.FromResult((TResponse)response),
          Task.FromResult(new Metadata()),
          () => Status.DefaultSuccess,
          () => new Metadata(),
          () => { });
      }
      catch (Exception ex)
      {
        return new AsyncUnaryCall<TResponse>(
          Task.FromException<TResponse>(ex),
          Task.FromResult(new Metadata()),
          () => new Status(StatusCode.Unknown, ex.Message),
          () => new Metadata(),
          () => { });
      }
    }

    public override TResponse BlockingUnaryCall<TRequest, TResponse>(
      Method<TRequest, TResponse> method, string? host, CallOptions options, TRequest request) =>
      throw new NotSupportedException();
    public override AsyncServerStreamingCall<TResponse> AsyncServerStreamingCall<TRequest, TResponse>(
      Method<TRequest, TResponse> method, string? host, CallOptions options, TRequest request) =>
      throw new NotSupportedException();
    public override AsyncClientStreamingCall<TRequest, TResponse> AsyncClientStreamingCall<TRequest, TResponse>(
      Method<TRequest, TResponse> method, string? host, CallOptions options) => throw new NotSupportedException();
    public override AsyncDuplexStreamingCall<TRequest, TResponse> AsyncDuplexStreamingCall<TRequest, TResponse>(
      Method<TRequest, TResponse> method, string? host, CallOptions options) => throw new NotSupportedException();
  }

  private sealed class LiveFactory(FakeLiveInvoker live, bool forwarded) : IServiceInvokerFactory
  {
    public CallInvoker Get(string appId) => live;
    public CallInvoker Get(ServiceTarget target) => live;
    public bool IsForwarded(ServiceTarget target) =>
      forwarded && target.Contour == ServiceContour.Node && target.ServiceKind == ServiceKinds.Live;
  }

  private sealed class FakeCameras : ICameraManager
  {
    public CameraSetupDto? Camera { get; set; }
    public MediaMtxServerDto? Server { get; set; }
    public List<MediaMtxServerDto> Servers { get; } = [];

    public Task<CameraSetupDto?> Get(string id, CancellationToken ct = default) =>
      Task.FromResult(Camera is not null && Camera.CameraId == id ? Camera : null);
    public Task<MediaMtxServerDto?> GetCameraMediaMtxServer(string cameraId, CancellationToken ct = default) =>
      Task.FromResult(Server);
    public Task<List<MediaMtxServerDto>> ListMediaMtxServers(CancellationToken ct = default) =>
      Task.FromResult(Servers.ToList());
    public Task<bool> Add(CameraSetupDto dto, CancellationToken ct = default) => throw new NotSupportedException();
    public Task<bool> Remove(string id, CancellationToken ct = default) => throw new NotSupportedException();
    public Task<List<CameraSetupDto>> List(CancellationToken ct = default) => throw new NotSupportedException();
    public Task<IReadOnlyList<string>> CameraIdsOnServer(string serverId, CancellationToken ct = default) =>
      throw new NotSupportedException();
    public Task<HashSet<string>> AnalyticsEnabledCameraIds(CancellationToken ct = default) => Task.FromResult(new HashSet<string>());
    public Task<bool> HasEnabledAnalyticsWatch(string cameraId, CancellationToken ct = default) => Task.FromResult(false);
    public Task<List<MediaServerNodeDto>> ListServers(CancellationToken ct = default) => throw new NotSupportedException();
    public Task<bool> SetSetup(CameraSetupDto dto, CancellationToken ct = default) => throw new NotSupportedException();
    public Task<CameraMoveDto> BeginCameraMove(string cameraId, string toServerId, CancellationToken ct = default) =>
      throw new NotSupportedException();
    public Task<CameraMoveDto?> GetCameraMove(string cameraId, CancellationToken ct = default) => throw new NotSupportedException();
    public Task<CameraMoveDto> CancelCameraMove(string moveId, CancellationToken ct = default) => throw new NotSupportedException();
    public Task<bool?> GetArmed(string cameraId, CancellationToken ct = default) => Task.FromResult<bool?>(null);
    public Task<(bool Success, string Message)> UpsertMediaMtxServer(MediaMtxServerDto dto, CancellationToken ct = default) =>
      throw new NotSupportedException();
    public Task<(bool Success, string Message)> RemoveMediaMtxServer(string id, CancellationToken ct = default) =>
      throw new NotSupportedException();
    public Task<ulong> GetNodeConfigGeneration(string serverId, CancellationToken ct = default) => Task.FromResult(0UL);
  }

  private sealed class FakeHttpHandler : HttpMessageHandler
  {
    public List<(HttpMethod Method, Uri Uri, string? Authorization)> Requests { get; } = [];
    public Func<HttpRequestMessage, HttpResponseMessage> Handler { get; set; } =
      _ => new HttpResponseMessage(HttpStatusCode.NotFound);

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
      Requests.Add((request.Method, request.RequestUri!, request.Headers.Authorization?.ToString()));
      return Task.FromResult(Handler(request));
    }
  }

  private sealed class Factory(FakeHttpHandler handler) : IHttpClientFactory
  {
    public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
  }

  private sealed class Harness
  {
    public FakeCameras Cameras { get; } = new();
    public FakeLiveInvoker Live { get; } = new();
    public FakeHttpHandler Http { get; } = new();
    public WhepSessionToken Tokens { get; } =
      WhepSessionToken.FromBase64Key(Convert.ToBase64String(new byte[32]));
    public WhepProxyService Service { get; }

    public Harness(bool linked, bool forwarded = true)
    {
      var factory = new LiveFactory(Live, forwarded);
      var cfgInvoker = new EmptyCfgInvoker();
      var registry = new ServerPairRegistry(
        new CfgService.CfgServiceClient(cfgInvoker), Microsoft.Extensions.Logging.Abstractions.NullLogger<ServerPairRegistry>.Instance,
        factory);
      Service = new WhepProxyService(Cameras, new Factory(Http), Tokens, registry);
      Cameras.Camera = new CameraSetupDto
      {
        CameraId = CameraId,
        ServerId = linked ? OwnerServer : OwnerServer,
        AssignmentRevision = Revision,
        EffectiveMediaMtxServerId = MediaMtxId,
        Streams =
        [
          new CameraStreamDto { StreamName = StreamName, WebRtc = true },
        ],
      };
      Cameras.Server = new MediaMtxServerDto
      {
        Id = MediaMtxId,
        Name = "media",
        Host = "media.example",
        WebrtcPort = 8889,
        ApiPort = 9997,
        ReadUser = "vms_read",
        ReadPass = "read-secret",
        SitePrefix = Prefix,
        SharedAcrossSites = true,
        External = true,
      };
      Cameras.Servers.Add(Cameras.Server);
    }

    private sealed class EmptyCfgInvoker : CallInvoker
    {
      public override AsyncUnaryCall<TResponse> AsyncUnaryCall<TRequest, TResponse>(
        Method<TRequest, TResponse> method, string? host, CallOptions options, TRequest request) =>
        throw new NotSupportedException();
      public override TResponse BlockingUnaryCall<TRequest, TResponse>(
        Method<TRequest, TResponse> method, string? host, CallOptions options, TRequest request) =>
        throw new NotSupportedException();
      public override AsyncServerStreamingCall<TResponse> AsyncServerStreamingCall<TRequest, TResponse>(
        Method<TRequest, TResponse> method, string? host, CallOptions options, TRequest request) =>
        throw new NotSupportedException();
      public override AsyncClientStreamingCall<TRequest, TResponse> AsyncClientStreamingCall<TRequest, TResponse>(
        Method<TRequest, TResponse> method, string? host, CallOptions options) => throw new NotSupportedException();
      public override AsyncDuplexStreamingCall<TRequest, TResponse> AsyncDuplexStreamingCall<TRequest, TResponse>(
        Method<TRequest, TResponse> method, string? host, CallOptions options) => throw new NotSupportedException();
    }
  }

  [Fact]
  public async Task Linked_open_renews_and_closes_by_session_id_without_carrying_source_path()
  {
    var h = new Harness(linked: true);
    var sessionId = Guid.NewGuid().ToString("N");
    h.Live.Handler = (method, request) => method switch
    {
      "OpenSession" => new LiveOpenResponse
      {
        Outcome = "ok",
        SessionId = sessionId,
        OwnerServerId = OwnerServer,
        CameraId = CameraId,
        MediaMtxServerId = MediaMtxId,
        PhysicalPath = $"{Prefix}/{CameraId}/{StreamName}",
        AssignmentRevision = Revision,
        HttpStatus = 201,
        ContentType = "application/sdp",
        Sdp = ByteString.CopyFromUtf8(AnswerSdp),
        CloseState = "open",
        LeaseSeconds = 60,
      },
      "RenewSession" => new LiveSessionStatus
      {
        Outcome = "ok",
        SessionId = sessionId,
        OwnerServerId = OwnerServer,
        CameraId = CameraId,
        State = "open",
        LeaseSeconds = 60,
      },
      "CloseSession" => new LiveSessionStatus
      {
        Outcome = "ok",
        SessionId = sessionId,
        OwnerServerId = OwnerServer,
        CameraId = CameraId,
        State = "closed",
      },
      _ => throw new NotSupportedException(method),
    };

    using var offer = new MemoryStream(Encoding.UTF8.GetBytes(OfferSdp));
    var result = await h.Service.CreateOfferAsync(CameraId, StreamName, offer, Owner, CancellationToken.None);
    Assert.Equal(WhepProxyOutcome.Success, result.Outcome);
    Assert.Equal(201, result.StatusCode);
    Assert.Equal(AnswerSdp, Encoding.UTF8.GetString(result.Body!));
    Assert.NotNull(result.SessionToken);

    var opened = Assert.Single(h.Live.Calls, c => c.Method == "OpenSession");
    var request = Assert.IsType<LiveOpenRequest>(opened.Request);
    Assert.Equal(CameraId, request.CameraId);
    Assert.Equal(StreamName, request.StreamName);
    Assert.Equal(Revision, request.AssignmentRevision);
    Assert.Equal(MediaMtxId, request.ExpectedMediaMtxServerId);

    Assert.True(h.Service.TryOpenOwnedSession(result.SessionToken!, Owner, out var session));
    Assert.True(session.ManagedByNode);
    Assert.Equal(sessionId, session.SessionId);
    Assert.Equal(OwnerServer, session.OwnerServerId);
    Assert.Equal(string.Empty, session.LegacySessionPath);
    Assert.False(h.Service.TryOpenOwnedSession(result.SessionToken!, "another-user", out _));

    var renewed = await h.Service.RenewSessionAsync(session, CancellationToken.None);
    Assert.Equal(WhepRenewOutcome.Renewed, renewed.Outcome);
    Assert.Equal(60u, renewed.LeaseSeconds);

    var deleted = await h.Service.DeleteSessionAsync(result.SessionToken!, Owner, CancellationToken.None);
    Assert.Equal(WhepProxyOutcome.Success, deleted.Outcome);
    var closed = Assert.Single(h.Live.Calls, c => c.Method == "CloseSession");
    Assert.Equal(sessionId, Assert.IsType<LiveSessionRef>(closed.Request).SessionId);
    Assert.Empty(h.Http.Requests);
  }

  [Fact]
  public async Task Linked_open_maps_node_outcomes_and_validates_stream_and_assignment()
  {
    var h = new Harness(linked: true);
    h.Live.Handler = (_, _) => new LiveOpenResponse { Outcome = "stream_not_ready", Detail = "not published" };
    var result = await h.Service.CreateOfferAsync(
      CameraId, StreamName, new MemoryStream(Encoding.UTF8.GetBytes(OfferSdp)), Owner, CancellationToken.None);
    Assert.Equal(WhepProxyOutcome.MediaMtxStreamNotReady, result.Outcome);

    h.Live.Handler = (_, _) => new LiveOpenResponse { Outcome = "binding_failed", Detail = "no Location" };
    result = await h.Service.CreateOfferAsync(
      CameraId, StreamName, new MemoryStream(Encoding.UTF8.GetBytes(OfferSdp)), Owner, CancellationToken.None);
    Assert.Equal(WhepProxyOutcome.BindingRejected, result.Outcome);

    h.Live.Handler = (_, _) => new LiveOpenResponse { Outcome = "stale_assignment", Detail = "changed" };
    result = await h.Service.CreateOfferAsync(
      CameraId, StreamName, new MemoryStream(Encoding.UTF8.GetBytes(OfferSdp)), Owner, CancellationToken.None);
    Assert.Equal(WhepProxyOutcome.StaleAssignment, result.Outcome);

    // A client-supplied path with a slash, an unknown stream or a non-WebRTC stream is refused
    // before any owner call.
    var before = h.Live.Calls.Count;
    result = await h.Service.CreateOfferAsync(
      CameraId + "/" + StreamName, StreamName, new MemoryStream(Encoding.UTF8.GetBytes(OfferSdp)), Owner, CancellationToken.None);
    Assert.Equal(WhepProxyOutcome.InvalidPath, result.Outcome);
    result = await h.Service.CreateOfferAsync(
      CameraId, "missing", new MemoryStream(Encoding.UTF8.GetBytes(OfferSdp)), Owner, CancellationToken.None);
    Assert.Equal(WhepProxyOutcome.StreamNotFound, result.Outcome);
    h.Cameras.Camera = h.Cameras.Camera! with
    {
      Streams = [new CameraStreamDto { StreamName = StreamName, WebRtc = false }],
    };
    result = await h.Service.CreateOfferAsync(
      CameraId, StreamName, new MemoryStream(Encoding.UTF8.GetBytes(OfferSdp)), Owner, CancellationToken.None);
    Assert.Equal(WhepProxyOutcome.StreamNotFound, result.Outcome);
    Assert.Equal(before, h.Live.Calls.Count);

    h.Cameras.Camera = h.Cameras.Camera! with
    {
      Streams = [new CameraStreamDto { StreamName = StreamName, WebRtc = true }],
      EffectiveMediaMtxServerId = null,
    };
    result = await h.Service.CreateOfferAsync(
      CameraId, StreamName, new MemoryStream(Encoding.UTF8.GetBytes(OfferSdp)), Owner, CancellationToken.None);
    Assert.Equal(WhepProxyOutcome.NoAssignment, result.Outcome);
  }

  [Fact]
  public async Task Linked_close_unconfirmed_and_transport_failure_are_reported_not_silently_successful()
  {
    var h = new Harness(linked: true);
    var sessionId = Guid.NewGuid().ToString("N");
    h.Live.Handler = (method, _) => method switch
    {
      "OpenSession" => new LiveOpenResponse
      {
        Outcome = "ok",
        SessionId = sessionId,
        OwnerServerId = OwnerServer,
        CameraId = CameraId,
        MediaMtxServerId = MediaMtxId,
        AssignmentRevision = Revision,
        HttpStatus = 201,
        ContentType = "application/sdp",
        Sdp = ByteString.CopyFromUtf8(AnswerSdp),
        CloseState = "open",
        LeaseSeconds = 60,
      },
      "CloseSession" => new LiveSessionStatus
      {
        Outcome = "close_unconfirmed",
        SessionId = sessionId,
        OwnerServerId = OwnerServer,
        CameraId = CameraId,
        State = "close_unconfirmed",
        CloseDetail = "MediaMTX is unavailable",
      },
      _ => throw new NotSupportedException(method),
    };
    var open = await h.Service.CreateOfferAsync(
      CameraId, StreamName, new MemoryStream(Encoding.UTF8.GetBytes(OfferSdp)), Owner, CancellationToken.None);
    var closed = await h.Service.DeleteSessionAsync(open.SessionToken!, Owner, CancellationToken.None);
    Assert.Equal(WhepProxyOutcome.CloseUnconfirmed, closed.Outcome);
    Assert.Contains("MediaMTX is unavailable", closed.Detail);

    h.Live.Handler = (_, _) => throw new RpcException(new Status(StatusCode.Unavailable, "node offline"));
    var offline = await h.Service.DeleteSessionAsync(open.SessionToken!, Owner, CancellationToken.None);
    Assert.Equal(WhepProxyOutcome.CloseUnconfirmed, offline.Outcome);
    Assert.Contains("unconfirmed", offline.Detail);
  }

  [Fact]
  public async Task Local_direct_uses_prefix_and_requires_verified_same_origin_location()
  {
    var h = new Harness(linked: false, forwarded: false);
    var expectedPath = $"/{Prefix}/{CameraId}/{StreamName}/whep/sess-1";
    h.Http.Handler = request =>
    {
      if (request.Method == HttpMethod.Delete)
        return new HttpResponseMessage(HttpStatusCode.OK);
      var response = new HttpResponseMessage(HttpStatusCode.Created)
      {
        Content = new StringContent(AnswerSdp, Encoding.UTF8, "application/sdp"),
      };
      response.Headers.Location = new Uri(expectedPath, UriKind.Relative);
      return response;
    };
    var open = await h.Service.CreateOfferAsync(
      CameraId, StreamName, new MemoryStream(Encoding.UTF8.GetBytes(OfferSdp)), Owner, CancellationToken.None);
    Assert.Equal(WhepProxyOutcome.Success, open.Outcome);
    var post = Assert.Single(h.Http.Requests);
    Assert.Equal(HttpMethod.Post, post.Method);
    Assert.Equal($"/{Prefix}/{CameraId}/{StreamName}/whep", post.Uri.AbsolutePath);
    Assert.Equal(
      "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("vms_read:read-secret")),
      post.Authorization);

    Assert.True(h.Service.TryOpenOwnedSession(open.SessionToken!, Owner, out var session));
    Assert.False(session.ManagedByNode);
    Assert.Equal(expectedPath, session.LegacySessionPath);

    // The camera can be reassigned; DELETE still targets the stored MediaMTX row and path.
    h.Cameras.Server = new MediaMtxServerDto
    {
      Id = Guid.NewGuid().ToString(), Name = "replacement", Host = "other.example", WebrtcPort = 8889,
    };
    var deleted = await h.Service.DeleteSessionAsync(open.SessionToken!, Owner, CancellationToken.None);
    Assert.Equal(WhepProxyOutcome.Success, deleted.Outcome);
    var delete = h.Http.Requests.Single(r => r.Method == HttpMethod.Delete);
    Assert.Equal("media.example", delete.Uri.Host);
    Assert.Equal(expectedPath, delete.Uri.AbsolutePath);
  }

  [Theory]
  [InlineData(null)]
  [InlineData("http://other.example:8889/{PREFIX}/{CAMERA}/{STREAM}/whep/sess-1")]
  [InlineData("http://media.example:9999/{PREFIX}/{CAMERA}/{STREAM}/whep/sess-1")]
  [InlineData("/{PREFIX}/{CAMERA}/{STREAM}/whep/../other/whep/sess-1")]
  [InlineData("/{PREFIX}/{CAMERA}/other/whep/sess-1")]
  public async Task Local_direct_refuses_missing_or_unverified_location_without_sdp_or_delete(string? location)
  {
    var h = new Harness(linked: false, forwarded: false);
    h.Http.Handler = request =>
    {
      if (request.Method == HttpMethod.Delete)
        return new HttpResponseMessage(HttpStatusCode.OK);
      var response = new HttpResponseMessage(HttpStatusCode.Created)
      {
        Content = new StringContent(AnswerSdp, Encoding.UTF8, "application/sdp"),
      };
      if (location is not null)
      {
        response.Headers.Location = new Uri(
          location.Replace("{PREFIX}", Prefix).Replace("{CAMERA}", CameraId).Replace("{STREAM}", StreamName),
          UriKind.RelativeOrAbsolute);
      }
      return response;
    };
    var result = await h.Service.CreateOfferAsync(
      CameraId, StreamName, new MemoryStream(Encoding.UTF8.GetBytes(OfferSdp)), Owner, CancellationToken.None);
    Assert.Equal(WhepProxyOutcome.BindingRejected, result.Outcome);
    Assert.Null(result.Body);
    Assert.DoesNotContain(h.Http.Requests, r => r.Method == HttpMethod.Delete);
  }
}
