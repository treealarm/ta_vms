using Grpc.Core;
using ProtoState = Vms.State;

namespace VmsCfg;

/// <summary>
/// Site projection ingress of the replaceable state channel (plan 47g §2). SiteLink validates the
/// authenticated member and routes state batches here; this service owns only the Site's local
/// projection tables, never a Node owner's state.
/// </summary>
public sealed class OutboundStateIngressService(NodeStateStorage storage)
  : ProtoState.OutboundStateIngress.OutboundStateIngressBase
{
  public override async Task<ProtoState.StateOperationStatus> DeliverStateChanges(
    ProtoState.StateChangeBatch request, ServerCallContext context) =>
    await storage.DeliverChangesAsync(request, context.CancellationToken);

  public override async Task<ProtoState.StateOperationStatus> DeliverStateSnapshotPage(
    ProtoState.StateSnapshotPage request, ServerCallContext context) =>
    await storage.DeliverSnapshotPageAsync(request, context.CancellationToken);

  public override async Task<ProtoState.StateIngressStatus> GetStateIngressStatus(
    ProtoState.GetStateIngressStatusRequest request, ServerCallContext context) =>
    await storage.GetIngressStatusAsync(request.SourceId, context.CancellationToken);
}
