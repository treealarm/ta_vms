using System.Collections.Concurrent;
using System.Security.Cryptography.X509Certificates;
using Grpc.Core;
using Grpc.Net.Client;
using Vms.Fs;
using VmsLog;

namespace VmsSingleton.Link;

/// <summary>
/// Local call interface for code running inside the Site's VmsSingleton. It reaches the linked
/// Node directly through the same mTLS path without addressing this process's own Dapr app id.
/// Only the explicitly allowlisted typed FS methods are exposed.
/// </summary>
public interface ISiteLinkFsClient
{
  Task<GetFsActivityResponse> GetFsActivityAsync(
    string targetAppId, GetFsActivityRequest request, DateTime? deadline,
    Metadata? callerHeaders, Metadata? responseTrailers, CancellationToken ct);

  Task ReadArchiveTsAsync(
    string targetAppId, ReadArchiveTsRequest request,
    IServerStreamWriter<ReadArchiveTsChunk> responseStream,
    DateTime? deadline, Metadata? callerHeaders, Metadata? responseTrailers, CancellationToken ct);
}

/// <summary>
/// Site side of the link: resolves a target app id through membership, binds the call to the
/// member's active control session, builds a fresh cross-contour metadata set and forwards the
/// call over mTLS to the Node's pinned reverse entry. It never takes the address from the
/// request and never proxies arbitrary methods.
/// </summary>
public sealed class SiteLinkService(
  LinkOptions options,
  LinkTlsMaterial material,
  ILinkMembership membership,
  SiteLinkState state,
  ILogger<SiteLinkService> logger) : ISiteLinkFsClient
{
  private sealed class ChannelLease(ConcurrentDictionary<string, Lazy<ChannelLease>> channels, string key, GrpcChannel channel)
    : IDisposable
  {
    private int _disposed;

    public CallInvoker Invoker { get; } = channel.CreateCallInvoker();

    public void Dispose()
    {
      if (Interlocked.Exchange(ref _disposed, 1) != 0)
        return;
      channels.TryRemove(key, out _);
      channel.Dispose();
    }
  }

  private readonly ConcurrentDictionary<string, Lazy<ChannelLease>> _channels = new(StringComparer.Ordinal);

  public async Task<(LinkMembershipDocument Document, LinkMember Member)> ResolveTargetAsync(
    Metadata? requestHeaders, CancellationToken ct)
  {
    var targetAppId = LinkInvocation.GetSingle(requestHeaders, LinkInvocation.TargetAppIdHeader);
    if (string.IsNullOrWhiteSpace(targetAppId))
      throw new RpcException(new Status(StatusCode.InvalidArgument, "target app id metadata is required"));
    return await ResolveTargetAppIdAsync(targetAppId, ct);
  }

  public async Task<(LinkMembershipDocument Document, LinkMember Member)> ResolveTargetAppIdAsync(
    string targetAppId, CancellationToken ct)
  {
    if (string.IsNullOrWhiteSpace(targetAppId))
      throw new RpcException(new Status(StatusCode.InvalidArgument, "target app id is required"));
    var document = await membership.LoadAsync(ct);
    var active = document.FindActiveByServiceAppId(targetAppId);
    if (active is null)
    {
      var inactive = document.Members.FirstOrDefault(m =>
        m.Services.Values.Any(id => string.Equals(id, targetAppId, StringComparison.OrdinalIgnoreCase)));
      if (inactive is not null)
        throw new RpcException(new Status(StatusCode.PermissionDenied, "link membership is not active"));
      throw new RpcException(new Status(StatusCode.NotFound, $"target '{targetAppId}' is not a linked node service"));
    }
    return (document, active);
  }

  public LinkSession RequireSession(LinkMember member)
  {
    var session = state.Get(member.ServerId);
    if (session is null)
      throw new RpcException(new Status(StatusCode.Unavailable, "node link session is offline"));
    if (!string.Equals(session.MembershipId, member.MembershipId, StringComparison.Ordinal) ||
        !string.Equals(session.LinkId, member.LinkId, StringComparison.Ordinal))
      throw new RpcException(new Status(StatusCode.Aborted, "link session belongs to another membership"));
    return session;
  }

  private CallInvoker GetInvoker(LinkMember member, LinkSession session)
  {
    var key = $"{member.ServerId}\n{session.SessionId}";
    var lazy = _channels.GetOrAdd(key, k => new Lazy<ChannelLease>(() =>
    {
      var http = LinkTlsMaterial.CreateHttpClient(
        member.ReverseAddress, member.CertSha256, material.Certificate, material.Authority);
      var channel = GrpcChannel.ForAddress(member.ReverseAddress, new GrpcChannelOptions
      {
        HttpClient = http,
        DisposeHttpClient = true,
      });
      var lease = new ChannelLease(_channels, k, channel);
      session.TrackResource(lease);
      return lease;
    }));
    return lazy.Value.Invoker;
  }

  private CallOptions BuildCallOptions(
    Metadata? callerHeaders, LinkMember member, LinkSession session, DateTime deadline, CancellationToken ct) =>
    new(
      headers: LinkInvocation.BuildCrossContourMetadata(callerHeaders, member.ServerId, session.SessionId),
      deadline: deadline,
      cancellationToken: ct);

  public Task<GetFsActivityResponse> GetFsActivityAsync(
    GetFsActivityRequest request, ServerCallContext context) =>
    GetFsActivityAsync(
      RequireTargetHeader(context.RequestHeaders),
      request,
      context.Deadline == DateTime.MaxValue ? null : context.Deadline,
      context.RequestHeaders,
      context.ResponseTrailers,
      context.CancellationToken);

  public async Task<GetFsActivityResponse> GetFsActivityAsync(
    string targetAppId, GetFsActivityRequest request, DateTime? deadline,
    Metadata? callerHeaders, Metadata? responseTrailers, CancellationToken ct)
  {
    var (_, member) = await ResolveTargetAppIdAsync(targetAppId, ct);
    var filtered = LinkRoutes.FilterGetFsActivityRequest(request, member.Scope);
    var session = RequireSession(member);
    using var lease = session.RegisterCall(ct);
    var client = new FsService.FsServiceClient(GetInvoker(member, session));
    try
    {
      using var call = client.GetFsActivityAsync(
        filtered,
        BuildCallOptions(
          callerHeaders, member, session, LinkCallHelper.ComputeDeadline(deadline, options), lease.Token));
      var response = await call.ResponseAsync;
      state.RecordReverse(member.ServerId, true);
      LinkCallHelper.CopyAllowedTrailers(call.GetTrailers(), responseTrailers);
      return LinkRoutes.FilterGetFsActivityResponse(response, member.Scope);
    }
    catch (Exception ex)
    {
      var mapped = LinkCallHelper.MapFailure(ex, ct, lease.Token);
      state.RecordReverse(member.ServerId, false, mapped.Status.Detail);
      if (ex is not RpcException and not OperationCanceledException)
        logger.LogWarning(ex, "SiteLink call to node '{ServerId}' failed", member.ServerId);
      throw mapped;
    }
  }

  public Task ReadArchiveTsAsync(
    ReadArchiveTsRequest request,
    IServerStreamWriter<ReadArchiveTsChunk> responseStream,
    ServerCallContext context) =>
    ReadArchiveTsAsync(
      RequireTargetHeader(context.RequestHeaders),
      request,
      responseStream,
      context.Deadline == DateTime.MaxValue ? null : context.Deadline,
      context.RequestHeaders,
      context.ResponseTrailers,
      context.CancellationToken);

  public async Task ReadArchiveTsAsync(
    string targetAppId, ReadArchiveTsRequest request,
    IServerStreamWriter<ReadArchiveTsChunk> responseStream,
    DateTime? deadline, Metadata? callerHeaders, Metadata? responseTrailers, CancellationToken ct)
  {
    var (_, member) = await ResolveTargetAppIdAsync(targetAppId, ct);
    var filtered = LinkRoutes.FilterReadArchiveTsRequest(request, member.Scope);
    var session = RequireSession(member);
    using var lease = session.RegisterCall(ct);
    var client = new FsService.FsServiceClient(GetInvoker(member, session));
    var limitBytes = filtered.Length == 0
      ? LinkRoutes.MaxArchiveTransferBytes
      : Math.Min(filtered.Length, LinkRoutes.MaxArchiveTransferBytes);
    AsyncServerStreamingCall<ReadArchiveTsChunk>? call = null;
    ulong transferred = 0;
    try
    {
      call = client.ReadArchiveTs(
        filtered,
        BuildCallOptions(
          callerHeaders, member, session, LinkCallHelper.ComputeDeadline(deadline, options), lease.Token));
      while (await call.ResponseStream.MoveNext(lease.Token))
      {
        var chunk = call.ResponseStream.Current;
        transferred += (ulong)chunk.Data.Length;
        if (transferred > limitBytes)
          throw new RpcException(new Status(
            StatusCode.ResourceExhausted, "archive transfer exceeded the link limit"));
        await responseStream.WriteAsync(chunk, ct);
      }
      state.RecordReverse(member.ServerId, true);
      LinkCallHelper.CopyAllowedTrailers(call.GetTrailers(), responseTrailers);
    }
    catch (Exception ex)
    {
      var mapped = LinkCallHelper.MapFailure(ex, ct, lease.Token);
      state.RecordReverse(member.ServerId, false, mapped.Status.Detail);
      if (ex is not RpcException and not OperationCanceledException)
        logger.LogWarning(ex, "SiteLink stream to node '{ServerId}' failed", member.ServerId);
      throw mapped;
    }
    finally
    {
      call?.Dispose();
    }
  }

  private static string RequireTargetHeader(Metadata? headers) =>
    LinkInvocation.GetSingle(headers, LinkInvocation.TargetAppIdHeader)
    ?? throw new RpcException(new Status(StatusCode.InvalidArgument, "target app id metadata is required"));
}

public sealed class SiteLinkFsGateway(SiteLinkService link) : FsService.FsServiceBase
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
