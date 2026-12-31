using System.Security.Cryptography.X509Certificates;
using Grpc.Core;
using VmsLog;

namespace VmsSingleton.Link;

public sealed record SiteAuthenticatedCall(
  LinkMembershipDocument Document, LinkMember Member, LinkSession Session);

/// <summary>
/// Admission of a data RPC the Node sends to the Site's link entry. The member is resolved only
/// from the validated client certificate and the membership fixture, never from a caller-supplied
/// server id; the request must carry the id of that member's current open session and the same
/// server id as metadata, and its session admission and trust binding are re-checked.
/// </summary>
public sealed class SiteLinkAuthenticator(
  LinkOptions options,
  LinkTlsMaterial material,
  ILinkMembership membership,
  SiteLinkState state,
  TimeProvider time)
{
  public async Task<SiteAuthenticatedCall> AuthenticateAsync(
    ServerCallContext context, CancellationToken ct)
  {
    var cert = await context.GetHttpContext().Connection.GetClientCertificateAsync(ct)
      ?? throw new RpcException(new Status(StatusCode.Unauthenticated, "client certificate is required"));

    var snapshot = await membership.LoadSnapshotAsync(ct);
    var document = snapshot.Document;
    if (!string.Equals(document.Site.Identity, options.Identity, StringComparison.Ordinal))
      throw new RpcException(new Status(
        StatusCode.FailedPrecondition, "Site identity does not match the membership fixture"));

    var identity = cert.GetNameInfo(X509NameType.SimpleName, false);
    LinkMember? member = null;
    foreach (var candidate in document.Members.Where(m =>
               string.Equals(m.Identity, identity, StringComparison.Ordinal)))
    {
      if (!LinkTlsMaterial.TryValidate(
            cert, material.Authority, client: true, candidate.CertSha256, out _))
        continue;
      if (member is not null)
        throw new RpcException(new Status(
          StatusCode.FailedPrecondition, "peer certificate matches more than one member"));
      member = candidate;
    }
    if (member is null)
      throw new RpcException(new Status(
        StatusCode.Unauthenticated, "peer certificate does not match a membership member"));
    if (!member.Active)
      throw new RpcException(new Status(StatusCode.PermissionDenied, "member is not active"));

    var sessionId = LinkInvocation.GetSingle(context.RequestHeaders, LinkInvocation.SessionHeader)
      ?? throw new RpcException(new Status(StatusCode.Aborted, "link session metadata is required"));
    var session = state.Get(member.ServerId);
    if (session is null ||
        !state.IsCurrentSession(member.ServerId, sessionId) ||
        !string.Equals(session.SessionId, sessionId, StringComparison.Ordinal))
      throw new RpcException(new Status(StatusCode.Aborted, "link session is not the active session"));
    if (!string.Equals(session.MembershipId, member.MembershipId, StringComparison.Ordinal) ||
        !string.Equals(session.LinkId, member.LinkId, StringComparison.Ordinal) ||
        !string.Equals(session.ServerId, member.ServerId, StringComparison.Ordinal))
      throw new RpcException(new Status(StatusCode.Aborted, "link session membership does not match"));
    session.EnsureAdmission(time);
    var binding = LinkBindings.ForSiteMember(options, document, member);
    if (!string.Equals(binding, session.Binding, StringComparison.Ordinal))
    {
      session.Close(LinkCloseReason.BindingChanged);
      state.Remove(member.ServerId, session.SessionId, LinkCloseReason.BindingChanged);
      throw session.ClosedException();
    }

    var serverId = LinkInvocation.GetSingle(context.RequestHeaders, LinkInvocation.TargetServerIdHeader);
    if (!string.Equals(serverId, member.ServerId, StringComparison.Ordinal))
      throw new RpcException(new Status(
        StatusCode.PermissionDenied, "target server does not match the authenticated member"));

    return new SiteAuthenticatedCall(document, member, session);
  }
}
