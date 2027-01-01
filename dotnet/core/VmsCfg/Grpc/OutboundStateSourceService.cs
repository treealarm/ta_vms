using Grpc.Core;
using ProtoState = Vms.State;

namespace VmsCfg;

/// <summary>
/// Node owner API of the replaceable state channel (plan 47g §2). Local producers publish or
/// delete a structured state key; NodeLink pulls deltas and paginated snapshots through this
/// service without reading VmsCfg's tables.
/// </summary>
public sealed class OutboundStateSourceService(NodeStateStorage storage)
  : ProtoState.OutboundStateSource.OutboundStateSourceBase
{
  public override async Task<ProtoState.StateOperationStatus> PublishState(
    ProtoState.PublishStateRequest request, ServerCallContext context) =>
    await storage.PublishAsync(request, context.CancellationToken);

  public override async Task<ProtoState.StateOperationStatus> DeleteState(
    ProtoState.DeleteStateRequest request, ServerCallContext context) =>
    await storage.DeleteAsync(request, context.CancellationToken);

  public override async Task<ProtoState.StateChangeBatch> PullStateChanges(
    ProtoState.PullStateChangesRequest request, ServerCallContext context) =>
    await storage.PullChangesAsync(request, context.CancellationToken);

  public override async Task<ProtoState.StateSnapshotDescriptor> BeginStateSnapshot(
    ProtoState.BeginStateSnapshotRequest request, ServerCallContext context) =>
    await storage.BeginSnapshotAsync(request, context.CancellationToken);

  public override async Task<ProtoState.StateSnapshotPage> PullStateSnapshotPage(
    ProtoState.PullStateSnapshotPageRequest request, ServerCallContext context)
  {
    var page = await storage.PullSnapshotPageAsync(
      request.SnapshotId, request.PageIndex, context.CancellationToken);
    if (page is null)
      throw new RpcException(new Status(StatusCode.NotFound, "state snapshot page is not available"));
    return page;
  }

  public override async Task<ProtoState.StateSourceStatus> GetStateSourceStatus(
    ProtoState.GetStateSourceStatusRequest request, ServerCallContext context) =>
    await storage.GetSourceStatusAsync(request.SourceId, context.CancellationToken);
}
