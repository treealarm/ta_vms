using Grpc.Core;
using Grpc.Core.Interceptors;

namespace VmsCfg;

/// <summary>
/// On a Node profile VmsCfg serves the verified Site slice read-only: reads and the narrow local
/// runtime calls (alarm override activation, link session record, adapter registration) pass,
/// while administrative writes, membership reservation and Site artifact assembly are refused.
/// The Node's declarative tables change only through applying a verified artifact.
/// </summary>
public sealed class NodeProfileWriteGuard(DeploymentProfile profile) : Interceptor
{
  private static readonly HashSet<string> RuntimeWrites = new(StringComparer.Ordinal)
  {
    "ActivateAlarmOverride",
    "ExpireAlarmOverrides",
    "AcknowledgeAlarmOverrideExpiry",
    "NotifyCameraRuntimeChanged",
    "RecordLinkSession",
    "MarkLinkSessionLive",
    "ClearLinkSessionLive",
    "RegisterIntegration",
    "Heartbeat",
    "ReportNodeConfigConsumer",
    "ReportCameraAssignmentStop",
    "ReportCameraAssignmentTailDrained",
    "ReportDevicePurgeStop",
    "AdmitCameraAssignmentFact",
    // Local live-session leases: the Node's VmsSingleton records pending/open/close state in its
    // own ta_cfg; the lease is runtime state, not declarative configuration from the Site.
    "BeginLiveSession",
    "CompleteLiveSession",
    "RenewLiveSession",
    "CloseLiveSession",
    // Local backup runtime: the Node's own scheduler reports executor/target verification and
    // claims/completes a backup period in its local backup_settings/backup_runs tables. The
    // declarative schedule/target still comes only from the applied Site artifact.
    "BeginBackupPeriod",
    "CompleteNodeBackupPeriod",
    "ReportBackupExecutor",
    // Local apply of the verified Site slice received over the link; CfgServiceImpl further
    // requires the local VmsSingleton caller and a current membership session before commit.
    "ApplyNodeConfigArtifact",
    // Local arming-plan runtime (plan 47e §2): the Node's VmsSingleton drives due bypass
    // boundaries of the applied map slice through its local VmsCfg.
    "ApplyDueNodeArmingBoundaries",
    // Local replaceable runtime state owner (plan 47g §2): local producers publish state and the
    // Node's link pulls deltas and paginated snapshots through this API.
    "PublishState",
    "DeleteState",
    "PullStateChanges",
    "BeginStateSnapshot",
    "PullStateSnapshotPage",
  };

  private static readonly HashSet<string> NodeDeniedReads = new(StringComparer.Ordinal)
  {
    "GetCameraMove",
  };

  private bool IsAllowed(string method)
  {
    if (!profile.NodeProfile)
      return true;
    var name = method[(method.LastIndexOf('/') + 1)..];
    if (NodeDeniedReads.Contains(name))
      return false;
    return name.StartsWith("List", StringComparison.Ordinal) ||
           name.StartsWith("Get", StringComparison.Ordinal) ||
           name.StartsWith("Resolve", StringComparison.Ordinal) ||
           RuntimeWrites.Contains(name);
  }

  private static RpcException Denied(string method)
  {
    var name = method[(method.LastIndexOf('/') + 1)..];
    return new RpcException(new Status(
      StatusCode.FailedPrecondition,
      $"'{name}' is not allowed on a Node: its configuration is applied from the Site slice"));
  }

  public override async Task<TResponse> UnaryServerHandler<TRequest, TResponse>(
    TRequest request, ServerCallContext context, UnaryServerMethod<TRequest, TResponse> continuation)
  {
    if (!IsAllowed(context.Method))
      throw Denied(context.Method);
    return await continuation(request, context);
  }

  public override async Task<TResponse> ClientStreamingServerHandler<TRequest, TResponse>(
    IAsyncStreamReader<TRequest> requestStream, ServerCallContext context,
    ClientStreamingServerMethod<TRequest, TResponse> continuation)
  {
    if (!IsAllowed(context.Method))
      throw Denied(context.Method);
    return await continuation(requestStream, context);
  }

  public override async Task ServerStreamingServerHandler<TRequest, TResponse>(
    TRequest request, IServerStreamWriter<TResponse> responseStream, ServerCallContext context,
    ServerStreamingServerMethod<TRequest, TResponse> continuation)
  {
    if (!IsAllowed(context.Method))
      throw Denied(context.Method);
    await continuation(request, responseStream, context);
  }

  public override async Task DuplexStreamingServerHandler<TRequest, TResponse>(
    IAsyncStreamReader<TRequest> requestStream, IServerStreamWriter<TResponse> responseStream,
    ServerCallContext context, DuplexStreamingServerMethod<TRequest, TResponse> continuation)
  {
    if (!IsAllowed(context.Method))
      throw Denied(context.Method);
    await continuation(requestStream, responseStream, context);
  }
}
