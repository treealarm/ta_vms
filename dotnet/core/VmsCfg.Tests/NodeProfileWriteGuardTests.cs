using Grpc.Core;
using Grpc.Core.Interceptors;

namespace VmsCfg.Tests;

/// <summary>
/// On a Node the local VmsCfg serves reads and the narrow runtime API; administrative writes and
/// Site-only operations are refused before reaching the service.
/// </summary>
public sealed class NodeProfileWriteGuardTests
{
  private const string ListDevices = "/vms.cfg.CfgService/ListDevices";
  private const string GetDevice = "/vms.cfg.CfgService/GetDevice";
  private const string GetCamState = "/vms.cfg.CfgService/GetCamState";
  private const string ListStorages = "/vms.cfg.StorageService/ListStorages";
  private const string GetCameraStorages = "/vms.cfg.StorageService/GetCameraStorages";
  private const string ResolveIntegrationRoute = "/vms.cfg.CfgService/ResolveIntegrationRoute";
  private const string ActivateAlarmOverride = "/vms.cfg.CfgService/ActivateAlarmOverride";
  private const string RecordLinkSession = "/vms.cfg.CfgService/RecordLinkSession";
  private const string RegisterIntegration = "/vms.cfg.CfgService/RegisterIntegration";
  private const string Heartbeat = "/vms.cfg.CfgService/Heartbeat";
  private const string ReportNodeConfigConsumer = "/vms.cfg.CfgService/ReportNodeConfigConsumer";
  private const string ReportCameraAssignmentStop = "/vms.cfg.CfgService/ReportCameraAssignmentStop";
  private const string ListCameraAssignmentStops = "/vms.cfg.CfgService/ListCameraAssignmentStops";
  private const string ReportCameraAssignmentTailDrained =
    "/vms.cfg.CfgService/ReportCameraAssignmentTailDrained";
  private const string ListCameraAssignmentTails = "/vms.cfg.CfgService/ListCameraAssignmentTails";
  private const string GetNodeConfigApplyState = "/vms.cfg.CfgService/GetNodeConfigApplyState";
  private const string GetNodeConfigCommandAdmission = "/vms.cfg.CfgService/GetNodeConfigCommandAdmission";
  private const string ApplyNodeConfigArtifact = "/vms.cfg.CfgService/ApplyNodeConfigArtifact";

  private static readonly DeploymentProfile NodeProfile = DeploymentProfile.FromRole("node", null);
  private static readonly DeploymentProfile SiteProfile = DeploymentProfile.FromRole("site", "standalone");

  [Fact]
  public async Task Node_profile_allows_reads_and_the_narrow_runtime_api()
  {
    var guard = new NodeProfileWriteGuard(NodeProfile);
    var allowed = new[]
    {
      ListDevices, GetDevice, GetCamState, ListStorages, GetCameraStorages,
      ResolveIntegrationRoute, ActivateAlarmOverride, RecordLinkSession, RegisterIntegration,
      Heartbeat, ReportNodeConfigConsumer, GetNodeConfigApplyState, GetNodeConfigCommandAdmission,
      ReportCameraAssignmentStop, ListCameraAssignmentStops,
      ReportCameraAssignmentTailDrained, ListCameraAssignmentTails,
    };
    foreach (var method in allowed)
    {
      var response = await guard.UnaryServerHandler(
        "request", new RoutedContext(method),
        (string request, ServerCallContext _) => Task.FromResult(request + ":ok"));
      Assert.Equal("request:ok", response);
    }
  }

  [Fact]
  public async Task Node_profile_refuses_administrative_writes_and_site_only_operations()
  {
    var guard = new NodeProfileWriteGuard(NodeProfile);
    var denied = new[]
    {
      "/vms.cfg.CfgService/UpsertRecordingProfile",
      "/vms.cfg.CfgService/SetCameraContinuousRecording",
      "/vms.cfg.CfgService/SetStreamOverride",
      "/vms.cfg.CfgService/EnrollNode",
      "/vms.cfg.CfgService/ReserveLinkSession",
      "/vms.cfg.CfgService/PrepareNodeConfigArtifact",
      "/vms.cfg.CfgService/InstallDemo",
      "/vms.cfg.CfgService/SetCamArmed",
      "/vms.cfg.CfgService/ReportNodeConfigStatus",
      "/vms.cfg.CfgService/BeginCameraMove",
      "/vms.cfg.CfgService/CancelCameraMove",
      "/vms.cfg.CfgService/GetCameraMove",
      "/vms.cfg.StorageService/AddStorage",
      "/vms.cfg.StorageService/SetCameraStorages",
    };
    foreach (var method in denied)
    {
      var error = await Assert.ThrowsAsync<RpcException>(() => guard.UnaryServerHandler(
        "request", new RoutedContext(method),
        (string request, ServerCallContext _) => Task.FromResult(request)));
      Assert.Equal(StatusCode.FailedPrecondition, error.StatusCode);
      Assert.Contains("not allowed on a Node", error.Status.Detail);
    }
  }

  [Fact]
  public async Task Node_profile_allows_local_client_streaming_artifact_apply()
  {
    var guard = new NodeProfileWriteGuard(NodeProfile);
    var response = await guard.ClientStreamingServerHandler(
      new NoopStreamReader<string>(), new RoutedContext(ApplyNodeConfigArtifact),
      (IAsyncStreamReader<string> _, ServerCallContext _) => Task.FromResult("applied"));
    Assert.Equal("applied", response);
  }

  [Fact]
  public async Task Node_profile_refuses_streaming_artifact_fetch()
  {
    var guard = new NodeProfileWriteGuard(NodeProfile);
    var error = await Assert.ThrowsAsync<RpcException>(() => guard.ServerStreamingServerHandler(
      "request", new NoopStreamWriter<string>(),
      new RoutedContext("/vms.cfg.CfgService/FetchNodeConfigArtifact"),
      (string request, IServerStreamWriter<string> _, ServerCallContext _) => Task.CompletedTask));
    Assert.Equal(StatusCode.FailedPrecondition, error.StatusCode);
  }

  [Fact]
  public async Task Site_profile_keeps_every_operation()
  {
    var guard = new NodeProfileWriteGuard(SiteProfile);
    foreach (var method in new[]
    {
      "/vms.cfg.CfgService/UpsertRecordingProfile",
      "/vms.cfg.CfgService/PrepareNodeConfigArtifact",
      "/vms.cfg.StorageService/AddStorage",
    })
    {
      var response = await guard.UnaryServerHandler(
        "request", new RoutedContext(method),
        (string request, ServerCallContext _) => Task.FromResult(request + ":ok"));
      Assert.Equal("request:ok", response);
    }
  }

  private sealed class RoutedContext(string method) : ServerCallContext
  {
    protected override string MethodCore => method;
    protected override string HostCore => "localhost";
    protected override string PeerCore => "ipv4:127.0.0.1:1";
    protected override DateTime DeadlineCore => DateTime.UtcNow.AddMinutes(1);
    protected override Metadata RequestHeadersCore { get; } = [];
    protected override CancellationToken CancellationTokenCore => default;
    protected override Metadata ResponseTrailersCore { get; } = [];
    protected override Status StatusCore { get; set; }
    protected override WriteOptions? WriteOptionsCore { get; set; }
    protected override AuthContext AuthContextCore => null!;
    protected override ContextPropagationToken CreatePropagationTokenCore(
      ContextPropagationOptions? options) => throw new NotSupportedException();
    protected override Task WriteResponseHeadersAsyncCore(Metadata responseHeaders) => Task.CompletedTask;
  }

  private sealed class NoopStreamWriter<T> : IServerStreamWriter<T>
  {
    public WriteOptions? WriteOptions { get; set; }
    public Task WriteAsync(T message) => Task.CompletedTask;
  }

  private sealed class NoopStreamReader<T> : IAsyncStreamReader<T>
  {
    public T Current => default!;
    public Task<bool> MoveNext(CancellationToken cancellationToken) => Task.FromResult(false);
  }
}
