using Grpc.Core;
using Microsoft.Extensions.Logging.Abstractions;
using Vms.Cfg;
using Vms.Utils;

namespace VmsUtils.Tests;

/// <summary>
/// Plan 47g §4 GetMediaMtxPathsInfo contract: request/response keys stay (camera_id, stream_name),
/// the physical path uses the assigned Site prefix, and an external or shared server's shared
/// /v3/paths/list is never read — viewer counts become an explicit unavailable reason instead.
/// </summary>
public sealed class UtilsServiceImplTests
{
  private const string Camera = "camera-1";
  private const string Stream = "main";
  private const string SitePrefix = "11111111-1111-1111-1111-111111111111";

  private sealed class StubCache : MediaMtxServerCache
  {
    private readonly MediaMtxServer? _server;

    public StubCache(MediaMtxServer? server) : base(
      null!, null!, string.Empty, NullLogger<MediaMtxServerCache>.Instance)
    {
      _server = server;
    }

    public override Task<MediaMtxServer?> GetAsync(string cameraId, CancellationToken ct) =>
      Task.FromResult(_server);
  }

  private sealed class StubSnapshots(Func<string, string, string, Task<IReadOnlyDictionary<string, MediaMtxPathState>?>> fetch)
    : MediaMtxPathSnapshotCache(new NullFactory(), NullLogger<MediaMtxPathSnapshotCache>.Instance)
  {
    public int Calls { get; private set; }
    public string? LastUrl { get; private set; }

    public override Task<IReadOnlyDictionary<string, MediaMtxPathState>?> GetAsync(
      string apiUrl, string readUser, string readPass, CancellationToken ct)
    {
      Calls++;
      LastUrl = apiUrl;
      return fetch(apiUrl, readUser, readPass);
    }
  }

  private sealed class NullFactory : IHttpClientFactory
  {
    public HttpClient CreateClient(string name) => new(new NullHandler(), disposeHandler: true);
  }

  private sealed class NullHandler : HttpMessageHandler
  {
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
      throw new NotSupportedException("snapshot cache must not be called for an isolated API test");
  }

  private static MediaMtxServer Server(string id = "33333333-3333-3333-3333-333333333333") => new()
  {
    Id = id,
    Name = "media",
    Host = "media.example",
    WebrtcPort = 8889,
    ApiPort = 9997,
    ReadUser = "vms_read",
    ReadPass = "read-secret",
    SitePrefix = SitePrefix,
    SharedAcrossSites = true,
    External = true,
  };

  private sealed class CallContext : ServerCallContext
  {
    protected override string MethodCore => "GetMediaMtxPathsInfo";
    protected override string HostCore => "localhost";
    protected override string PeerCore => "ipv4:127.0.0.1:1";
    protected override DateTime DeadlineCore => DateTime.UtcNow.AddSeconds(5);
    protected override Metadata RequestHeadersCore { get; } = [];
    protected override CancellationToken CancellationTokenCore => CancellationToken.None;
    protected override Metadata ResponseTrailersCore { get; } = [];
    protected override Status StatusCore { get; set; }
    protected override WriteOptions? WriteOptionsCore { get; set; }
    protected override AuthContext AuthContextCore => null!;
    protected override ContextPropagationToken CreatePropagationTokenCore(
      ContextPropagationOptions? options) => throw new NotSupportedException();
    protected override Task WriteResponseHeadersAsyncCore(Metadata responseHeaders) => Task.CompletedTask;
  }

  private static GetMediaMtxPathsInfoResponse Call(
    MediaMtxServer? server, StubSnapshots snapshots)
  {
    var service = new UtilsServiceImpl(new StubCache(server), snapshots, NullLogger<UtilsServiceImpl>.Instance);
    return service.GetMediaMtxPathsInfo(new GetMediaMtxPathsInfoRequest
    {
      Paths = { new MediaMtxPathRef { CameraId = Camera, StreamName = Stream } },
    }, new CallContext()).GetAwaiter().GetResult();
  }

  [Fact]
  public void Dedicated_server_reads_snapshot_by_physical_prefixed_path_and_keeps_camera_key()
  {
    var server = Server();
    server.External = false;
    server.SharedAcrossSites = false;
    var snapshots = new StubSnapshots((apiUrl, user, pass) =>
      Task.FromResult<IReadOnlyDictionary<string, MediaMtxPathState>?>(
        new Dictionary<string, MediaMtxPathState> { [$"{SitePrefix}/{Camera}/{Stream}"] = new(3, true) }));
    var response = Call(server, snapshots);
    var info = Assert.Single(response.Paths);
    Assert.Equal(Camera, info.CameraId);
    Assert.Equal(Stream, info.StreamName);
    Assert.True(info.Success);
    Assert.True(info.ApiConfigured);
    Assert.Equal(3, info.ReadersCount);
    Assert.True(info.HasSource);
    Assert.Equal("http://media.example:9997", snapshots.LastUrl);
  }

  [Theory]
  [InlineData(true, true, UtilsServiceImpl.ReasonExternalServer)]
  [InlineData(false, true, UtilsServiceImpl.ReasonSharedApiNotIsolated)]
  [InlineData(false, false, UtilsServiceImpl.ReasonNoApi)]
  public void External_shared_or_unconfigured_api_never_lists_and_reports_the_reason(
    bool external, bool shared, string expectedReason)
  {
    var server = Server();
    server.External = external;
    server.SharedAcrossSites = shared;
    if (expectedReason == UtilsServiceImpl.ReasonNoApi)
      server.ApiPort = 0;
    var snapshots = new StubSnapshots((_, _, _) =>
      throw new InvalidOperationException("shared /v3/paths/list must not be read"));
    var response = Call(server, snapshots);
    var info = Assert.Single(response.Paths);
    Assert.Equal(Camera, info.CameraId);
    Assert.Equal(Stream, info.StreamName);
    Assert.True(info.Success);
    Assert.False(info.ApiConfigured);
    Assert.Equal(expectedReason, info.ViewerCountUnavailableReason);
    Assert.Equal(0, snapshots.Calls);
  }

  [Fact]
  public void Missing_assignment_reports_no_answer_not_an_always_on_server()
  {
    var snapshots = new StubSnapshots((_, _, _) =>
      Task.FromResult<IReadOnlyDictionary<string, MediaMtxPathState>?>(null));
    var response = Call(null, snapshots);
    var info = Assert.Single(response.Paths);
    Assert.Equal(Camera, info.CameraId);
    Assert.Equal(Stream, info.StreamName);
    Assert.False(info.Success);
    Assert.False(info.ApiConfigured);
    Assert.Equal(0, snapshots.Calls);
  }
}
