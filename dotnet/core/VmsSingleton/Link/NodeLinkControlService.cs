using System.Security.Cryptography.X509Certificates;
using Grpc.Core;
using Vms.Link;
using VmsLog;

namespace VmsSingleton.Link;

public sealed record NodeAuthenticatedCall(LinkMember Self, LinkSession Session);

/// <summary>
/// Shared admission of every RPC arriving on the Node's link entry: the peer must be the
/// membership Site with the pinned certificate, the membership must be active, the request must
/// carry the id of the current open session (whose time-bound admission and trust binding are
/// re-checked) and the pinned target server id.
/// </summary>
public sealed class NodeLinkAuthenticator(
  LinkOptions options,
  LinkTlsMaterial material,
  ILinkMembership membership,
  NodeLinkState state,
  TimeProvider time)
{
  public async Task<NodeAuthenticatedCall> AuthenticateAsync(
    ServerCallContext context, CancellationToken ct)
  {
    var cert = await context.GetHttpContext().Connection.GetClientCertificateAsync(ct)
      ?? throw new RpcException(new Status(StatusCode.Unauthenticated, "client certificate is required"));

    var snapshot = await membership.LoadSnapshotAsync(ct);
    var document = snapshot.Document;
    var self = document.FindByIdentity(options.Identity)
      ?? throw new RpcException(new Status(
        StatusCode.FailedPrecondition, "this node identity is not present in the membership fixture"));
    if (!self.Active)
      throw new RpcException(new Status(StatusCode.PermissionDenied, "link membership is not active"));

    if (!LinkTlsMaterial.TryValidate(
          cert, material.Authority, client: true, document.Site.CertSha256, out _) ||
        !string.Equals(
          cert.GetNameInfo(X509NameType.SimpleName, false),
          document.Site.Identity,
          StringComparison.Ordinal))
      throw new RpcException(new Status(StatusCode.Unauthenticated, "peer certificate is not the membership Site"));

    var sessionId = LinkInvocation.GetSingle(context.RequestHeaders, LinkInvocation.SessionHeader)
      ?? throw new RpcException(new Status(StatusCode.Aborted, "link session metadata is required"));
    var session = state.RequireCurrent(sessionId);
    if (!string.Equals(session.MembershipId, self.MembershipId, StringComparison.Ordinal) ||
        !string.Equals(session.LinkId, self.LinkId, StringComparison.Ordinal) ||
        !string.Equals(session.ServerId, self.ServerId, StringComparison.Ordinal))
      throw new RpcException(new Status(StatusCode.Aborted, "link session membership does not match"));
    session.EnsureAdmission(time);
    var binding = LinkBindings.ForNodeMember(options, document, self);
    if (!string.Equals(binding, session.Binding, StringComparison.Ordinal))
    {
      session.Close(LinkCloseReason.BindingChanged);
      state.Clear(session.SessionId, LinkCloseReason.BindingChanged);
      throw session.ClosedException();
    }

    var serverId = LinkInvocation.GetSingle(context.RequestHeaders, LinkInvocation.TargetServerIdHeader);
    if (!string.Equals(serverId, self.ServerId, StringComparison.Ordinal))
      throw new RpcException(new Status(StatusCode.PermissionDenied, "target server does not match this node"));

    return new NodeAuthenticatedCall(self, session);
  }
}

/// <summary>Bounded typed probe of the reverse direction: answers only a peer that already passed
/// the same admission as any data RPC, proving the Site can reach the Node's pinned entry.</summary>
public sealed class NodeLinkControlService(
  LinkOptions options,
  NodeLinkAuthenticator authenticator,
  TimeProvider time) : LinkControl.LinkControlBase
{
  public override async Task<LinkProbeResponse> Probe(LinkProbeRequest request, ServerCallContext context)
  {
    var deadline = LinkCallHelper.ComputeDeadline(context, options, time);
    using var budget = LinkCallBudget.Create(deadline, time, context.CancellationToken);
    var call = await authenticator.AuthenticateAsync(context, budget.Token);
    return new LinkProbeResponse
    {
      ServerId = call.Self.ServerId,
      SessionId = call.Session.SessionId,
    };
  }
}
