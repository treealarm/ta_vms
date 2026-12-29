using System.Security.Cryptography.X509Certificates;
using Grpc.Core;
using Vms.Fs;
using VmsLog;

namespace VmsSingleton.Link;

/// <summary>
/// Node side of the link listener: authenticates the Site's certificate against the membership
/// fixture, requires the active control session and the pinned server id, resolves the local app
/// id only from this node's own pair and calls its own Dapr sidecar with no inherited metadata.
/// </summary>
public sealed class NodeLinkService(
  LinkOptions options,
  LinkTlsMaterial material,
  ILinkMembership membership,
  NodeLinkState state,
  ILocalServiceResolver localServices,
  IServiceInvokerFactory invokers,
  ILogger<NodeLinkService> logger)
{
  private sealed record AdmittedCall(LinkMember Member, LinkSession Session, string LocalAppId);

  private async Task<AdmittedCall> AdmitAsync(ServerCallContext context, string methodPath)
  {
    var route = LinkRoutes.RequireRoute(methodPath);
    var cert = await context.GetHttpContext().Connection.GetClientCertificateAsync(context.CancellationToken)
      ?? throw new RpcException(new Status(StatusCode.Unauthenticated, "client certificate is required"));

    var document = await membership.LoadAsync(context.CancellationToken);
    var self = document.FindByIdentity(options.Identity)
      ?? throw new RpcException(new Status(
        StatusCode.FailedPrecondition, "this node identity is not present in the membership fixture"));
    if (!self.Active)
      throw new RpcException(new Status(StatusCode.PermissionDenied, "link membership is not active"));

    if (!LinkTlsMaterial.Validate(cert, material.Authority, client: true, document.Site.CertSha256) ||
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

    var serverId = LinkInvocation.GetSingle(context.RequestHeaders, LinkInvocation.TargetServerIdHeader);
    if (!string.Equals(serverId, self.ServerId, StringComparison.Ordinal))
      throw new RpcException(new Status(StatusCode.PermissionDenied, "target server does not match this node"));

    var localAppId = localServices.ResolveAppId(route.ServiceKind);
    if (self.Services.TryGetValue(route.ServiceKind, out var configured) &&
        !string.Equals(configured, localAppId, StringComparison.OrdinalIgnoreCase))
      throw new RpcException(new Status(
        StatusCode.FailedPrecondition, "local node pair does not match the membership service app id"));

    return new AdmittedCall(self, session, localAppId);
  }

  private CallOptions BuildCallOptions(LinkMember member, ServerCallContext context, CancellationToken ct) =>
    new(
      headers: null,
      deadline: LinkCallHelper.ComputeDeadline(context, options),
      cancellationToken: ct);

  public async Task<GetFsActivityResponse> GetFsActivityAsync(
    GetFsActivityRequest request, ServerCallContext context)
  {
    var admitted = await AdmitAsync(context, LinkRoutes.GetFsActivity);
    var filtered = LinkRoutes.FilterGetFsActivityRequest(request, admitted.Member.Scope);
    using var lease = admitted.Session.RegisterCall(context.CancellationToken);
    var client = new FsService.FsServiceClient(invokers.Get(admitted.LocalAppId));
    try
    {
      using var call = client.GetFsActivityAsync(
        filtered, BuildCallOptions(admitted.Member, context, lease.Token));
      var response = await call.ResponseAsync;
      LinkCallHelper.CopyAllowedTrailers(call.GetTrailers(), context.ResponseTrailers);
      return LinkRoutes.FilterGetFsActivityResponse(response, admitted.Member.Scope);
    }
    catch (Exception ex)
    {
      if (ex is not RpcException and not OperationCanceledException)
        logger.LogWarning(ex, "NodeLink local call for '{ServerId}' failed", admitted.Member.ServerId);
      throw LinkCallHelper.MapFailure(ex, context.CancellationToken, lease.Token);
    }
  }

  public async Task ReadArchiveTsAsync(
    ReadArchiveTsRequest request,
    IServerStreamWriter<ReadArchiveTsChunk> responseStream,
    ServerCallContext context)
  {
    var admitted = await AdmitAsync(context, LinkRoutes.ReadArchiveTs);
    var filtered = LinkRoutes.FilterReadArchiveTsRequest(request, admitted.Member.Scope);
    using var lease = admitted.Session.RegisterCall(context.CancellationToken);
    var client = new FsService.FsServiceClient(invokers.Get(admitted.LocalAppId));
    var limitBytes = filtered.Length == 0
      ? LinkRoutes.MaxArchiveTransferBytes
      : Math.Min(filtered.Length, LinkRoutes.MaxArchiveTransferBytes);
    using var call = client.ReadArchiveTs(
      filtered, BuildCallOptions(admitted.Member, context, lease.Token));
    ulong transferred = 0;
    try
    {
      while (await call.ResponseStream.MoveNext(lease.Token))
      {
        var chunk = call.ResponseStream.Current;
        transferred += (ulong)chunk.Data.Length;
        if (transferred > limitBytes)
          throw new RpcException(new Status(
            StatusCode.ResourceExhausted, "archive transfer exceeded the link limit"));
        await responseStream.WriteAsync(chunk, context.CancellationToken);
      }
      LinkCallHelper.CopyAllowedTrailers(call.GetTrailers(), context.ResponseTrailers);
    }
    catch (Exception ex)
    {
      if (ex is not RpcException and not OperationCanceledException)
        logger.LogWarning(ex, "NodeLink local stream for '{ServerId}' failed", admitted.Member.ServerId);
      throw LinkCallHelper.MapFailure(ex, context.CancellationToken, lease.Token);
    }
  }
}

public sealed class NodeLinkFsGateway(NodeLinkService link) : FsService.FsServiceBase
{
  public override Task<GetFsActivityResponse> GetFsActivity(
    GetFsActivityRequest request, ServerCallContext context) =>
    link.GetFsActivityAsync(request, context);

  public override Task ReadArchiveTs(
    ReadArchiveTsRequest request,
    IServerStreamWriter<ReadArchiveTsChunk> responseStream,
    ServerCallContext context) =>
    link.ReadArchiveTsAsync(request, responseStream, context);
}
