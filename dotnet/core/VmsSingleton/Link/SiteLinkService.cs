using System.Collections.Concurrent;
using Grpc.Core;
using Grpc.Net.Client;
using Vms.Fs;
using Vms.Link;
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

  Task<ListDirectoriesResponse> ListDirectoriesAsync(
    string targetAppId, ListDirectoriesRequest request, DateTime? deadline,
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
  TimeProvider time,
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
    Metadata? requestHeaders, string methodPath, CancellationToken ct)
  {
    var route = LinkRoutes.RequireRoute(methodPath);
    var targetAppId = LinkInvocation.GetSingle(requestHeaders, LinkInvocation.TargetAppIdHeader);
    if (string.IsNullOrWhiteSpace(targetAppId))
      throw new RpcException(new Status(StatusCode.InvalidArgument, "target app id metadata is required"));
    return await ResolveTargetAsync(route, targetAppId, ct);
  }

  public async Task<(LinkMembershipDocument Document, LinkMember Member)> ResolveTargetAsync(
    LinkRoute route, string targetAppId, CancellationToken ct)
  {
    if (string.IsNullOrWhiteSpace(targetAppId))
      throw new RpcException(new Status(StatusCode.InvalidArgument, "target app id is required"));
    var document = await membership.LoadAsync(ct);
    var member = LinkRoutes.ResolveTargetMember(document, route.ServiceKind, targetAppId);
    return (document, member);
  }

  public LinkSession RequireSession(LinkMember member, LinkMembershipDocument? document = null)
  {
    var session = state.Get(member.ServerId);
    if (session is null)
      throw new RpcException(new Status(StatusCode.Unavailable, "node link session is offline"));
    if (!string.Equals(session.MembershipId, member.MembershipId, StringComparison.Ordinal) ||
        !string.Equals(session.LinkId, member.LinkId, StringComparison.Ordinal))
      throw new RpcException(new Status(StatusCode.Aborted, "link session belongs to another membership"));
    if (!session.IsOpen)
      throw session.ClosedException();
    session.EnsureAdmission(time);
    if (document is not null)
    {
      var binding = LinkBindings.ForSiteMember(options, document, member);
      if (!string.Equals(binding, session.Binding, StringComparison.Ordinal))
      {
        session.Close(LinkCloseReason.BindingChanged);
        state.Remove(member.ServerId, session.SessionId, LinkCloseReason.BindingChanged);
        throw session.ClosedException();
      }
    }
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

  private static CallOptions BuildCallOptions(
    Metadata? callerHeaders, LinkMember member, LinkSession session, DateTime deadline, CancellationToken ct) =>
    new(
      headers: LinkInvocation.BuildCrossContourMetadata(callerHeaders, member.ServerId, session.SessionId),
      deadline: deadline,
      cancellationToken: ct);

  public Task<GetFsActivityResponse> GetFsActivityAsync(
    GetFsActivityRequest request, ServerCallContext context) =>
    GetFsActivityAsync(
      LinkRoutes.RequireRoute(LinkRoutes.GetFsActivity),
      RequireTargetHeader(context.RequestHeaders),
      request,
      context.Deadline == DateTime.MaxValue ? null : context.Deadline,
      context.RequestHeaders,
      context.ResponseTrailers,
      context.CancellationToken);

  public Task<GetFsActivityResponse> GetFsActivityAsync(
    string targetAppId, GetFsActivityRequest request, DateTime? deadline,
    Metadata? callerHeaders, Metadata? responseTrailers, CancellationToken ct) =>
    GetFsActivityAsync(
      LinkRoutes.RequireRoute(LinkRoutes.GetFsActivity),
      targetAppId, request, deadline, callerHeaders, responseTrailers, ct);

  private async Task<GetFsActivityResponse> GetFsActivityAsync(
    LinkRoute route, string targetAppId, GetFsActivityRequest request, DateTime? deadline,
    Metadata? callerHeaders, Metadata? responseTrailers, CancellationToken ct)
  {
    var callDeadline = LinkCallHelper.ComputeDeadline(deadline, options, time);
    using var budget = LinkCallBudget.Create(callDeadline, time, ct);
    LinkMembershipDocument document;
    LinkMember member;
    try
    {
      (document, member) = await ResolveTargetAsync(route, targetAppId, budget.Token);
    }
    catch (OperationCanceledException) when (budget.Expired)
    {
      throw new RpcException(new Status(StatusCode.DeadlineExceeded, "link call deadline exceeded"));
    }
    catch (OperationCanceledException) when (ct.IsCancellationRequested)
    {
      throw new RpcException(new Status(StatusCode.Cancelled, "call cancelled"));
    }
    var filtered = LinkRoutes.FilterGetFsActivityRequest(request, member.Scope);
    var session = RequireSession(member, document);
    using var lease = session.RegisterCall(budget.Token);
    var client = new FsService.FsServiceClient(GetInvoker(member, session));
    try
    {
      using var call = client.GetFsActivityAsync(
        filtered,
        BuildCallOptions(callerHeaders, member, session, callDeadline, lease.Token));
      var response = await call.ResponseAsync;
      var scoped = LinkRoutes.FilterGetFsActivityResponse(response, member.Scope, filtered.Limit);
      state.RecordReverse(member.ServerId, session, true, null, "ok");
      LinkCallHelper.CopyAllowedTrailers(call.GetTrailers(), responseTrailers);
      return scoped;
    }
    catch (Exception ex)
    {
      var mapped = LinkCallHelper.MapFailure(ex, ct, lease, budget);
      RecordCallOutcome(member, session, ex, mapped, budget);
      if (ex is not RpcException and not OperationCanceledException)
        logger.LogWarning(ex, "SiteLink call to node '{ServerId}' failed", member.ServerId);
      throw mapped;
    }
  }

  public Task<ListDirectoriesResponse> ListDirectoriesAsync(
    ListDirectoriesRequest request, ServerCallContext context) =>
    ListDirectoriesAsync(
      LinkRoutes.RequireRoute(LinkRoutes.ListDirectories),
      RequireTargetHeader(context.RequestHeaders),
      request,
      context.Deadline == DateTime.MaxValue ? null : context.Deadline,
      context.RequestHeaders,
      context.ResponseTrailers,
      context.CancellationToken);

  public Task<ListDirectoriesResponse> ListDirectoriesAsync(
    string targetAppId, ListDirectoriesRequest request, DateTime? deadline,
    Metadata? callerHeaders, Metadata? responseTrailers, CancellationToken ct) =>
    ListDirectoriesAsync(
      LinkRoutes.RequireRoute(LinkRoutes.ListDirectories),
      targetAppId, request, deadline, callerHeaders, responseTrailers, ct);

  private async Task<ListDirectoriesResponse> ListDirectoriesAsync(
    LinkRoute route, string targetAppId, ListDirectoriesRequest request, DateTime? deadline,
    Metadata? callerHeaders, Metadata? responseTrailers, CancellationToken ct)
  {
    var callDeadline = LinkCallHelper.ComputeDeadline(deadline, options, time);
    using var budget = LinkCallBudget.Create(callDeadline, time, ct);
    LinkMembershipDocument document;
    LinkMember member;
    try
    {
      (document, member) = await ResolveTargetAsync(route, targetAppId, budget.Token);
    }
    catch (OperationCanceledException) when (budget.Expired)
    {
      throw new RpcException(new Status(StatusCode.DeadlineExceeded, "link call deadline exceeded"));
    }
    catch (OperationCanceledException) when (ct.IsCancellationRequested)
    {
      throw new RpcException(new Status(StatusCode.Cancelled, "call cancelled"));
    }
    var filtered = LinkRoutes.FilterListDirectoriesRequest(request);
    var session = RequireSession(member, document);
    using var lease = session.RegisterCall(budget.Token);
    var client = new FsService.FsServiceClient(GetInvoker(member, session));
    try
    {
      using var call = client.ListDirectoriesAsync(
        filtered,
        BuildCallOptions(callerHeaders, member, session, callDeadline, lease.Token));
      var response = await call.ResponseAsync;
      state.RecordReverse(member.ServerId, session, true, null, "ok");
      LinkCallHelper.CopyAllowedTrailers(call.GetTrailers(), responseTrailers);
      return response;
    }
    catch (Exception ex)
    {
      var mapped = LinkCallHelper.MapFailure(ex, ct, lease, budget);
      RecordCallOutcome(member, session, ex, mapped, budget);
      if (ex is not RpcException and not OperationCanceledException)
        logger.LogWarning(ex, "SiteLink list directories call to node '{ServerId}' failed", member.ServerId);
      throw mapped;
    }
  }

  public Task ReadArchiveTsAsync(
    ReadArchiveTsRequest request,
    IServerStreamWriter<ReadArchiveTsChunk> responseStream,
    ServerCallContext context) =>
    ReadArchiveTsAsync(
      LinkRoutes.RequireRoute(LinkRoutes.ReadArchiveTs),
      RequireTargetHeader(context.RequestHeaders),
      request,
      responseStream,
      context.Deadline == DateTime.MaxValue ? null : context.Deadline,
      context.RequestHeaders,
      context.ResponseTrailers,
      context.CancellationToken);

  public Task ReadArchiveTsAsync(
    string targetAppId, ReadArchiveTsRequest request,
    IServerStreamWriter<ReadArchiveTsChunk> responseStream,
    DateTime? deadline, Metadata? callerHeaders, Metadata? responseTrailers, CancellationToken ct) =>
    ReadArchiveTsAsync(
      LinkRoutes.RequireRoute(LinkRoutes.ReadArchiveTs),
      targetAppId, request, responseStream, deadline, callerHeaders, responseTrailers, ct);

  private async Task ReadArchiveTsAsync(
    LinkRoute route, string targetAppId, ReadArchiveTsRequest request,
    IServerStreamWriter<ReadArchiveTsChunk> responseStream,
    DateTime? deadline, Metadata? callerHeaders, Metadata? responseTrailers, CancellationToken ct)
  {
    var callDeadline = LinkCallHelper.ComputeDeadline(deadline, options, time);
    using var budget = LinkCallBudget.Create(callDeadline, time, ct);
    LinkMembershipDocument document;
    LinkMember member;
    try
    {
      (document, member) = await ResolveTargetAsync(route, targetAppId, budget.Token);
    }
    catch (OperationCanceledException) when (budget.Expired)
    {
      throw new RpcException(new Status(StatusCode.DeadlineExceeded, "link call deadline exceeded"));
    }
    catch (OperationCanceledException) when (ct.IsCancellationRequested)
    {
      throw new RpcException(new Status(StatusCode.Cancelled, "call cancelled"));
    }
    var filtered = LinkRoutes.FilterReadArchiveTsRequest(request, member.Scope);
    var session = RequireSession(member, document);
    using var lease = session.RegisterCall(budget.Token);
    var client = new FsService.FsServiceClient(GetInvoker(member, session));
    var limitBytes = filtered.Length == 0
      ? LinkRoutes.MaxArchiveTransferBytes
      : Math.Min(filtered.Length, LinkRoutes.MaxArchiveTransferBytes);
    AsyncServerStreamingCall<ReadArchiveTsChunk>? call = null;
    ulong transferred = 0;
    try
    {
      // Prove the record's owner from the Node's FS index before streaming any byte. The camera
      // comes from the indexed recording, never from a caller-supplied field.
      using var lookupCall = client.GetRecordingByUidAsync(
        new GetRecordingByUidRequest { ClipUids = { filtered.ClipUid } },
        BuildCallOptions(callerHeaders, member, session, callDeadline, lease.Token));
      var lookup = await lookupCall.ResponseAsync;
      LinkRoutes.RequireAllowedRecording(lookup.Recordings, filtered.ClipUid, member.Scope);

      call = client.ReadArchiveTs(
        filtered,
        BuildCallOptions(callerHeaders, member, session, callDeadline, lease.Token));
      while (await call.ResponseStream.MoveNext(lease.Token))
      {
        var chunk = call.ResponseStream.Current;
        transferred += (ulong)chunk.Data.Length;
        if (transferred > limitBytes)
          throw new RpcException(new Status(
            StatusCode.ResourceExhausted, "archive transfer exceeded the link limit"));
        await responseStream.WriteAsync(chunk, lease.Token);
      }
      state.RecordReverse(member.ServerId, session, true, null, "ok");
      LinkCallHelper.CopyAllowedTrailers(call.GetTrailers(), responseTrailers);
    }
    catch (Exception ex)
    {
      var mapped = LinkCallHelper.MapFailure(ex, ct, lease, budget);
      RecordCallOutcome(member, session, ex, mapped, budget);
      if (ex is not RpcException and not OperationCanceledException)
        logger.LogWarning(ex, "SiteLink stream to node '{ServerId}' failed", member.ServerId);
      throw mapped;
    }
    finally
    {
      call?.Dispose();
    }
  }

  /// <summary>
  /// Bounded typed probe of the reverse direction after a welcome. It uses the same pinned
  /// address and session binding as data calls, never blocks the control duplex, and its result is
  /// recorded only while the session is still current.
  /// </summary>
  public async Task ProbeReverseAsync(LinkMember member, LinkSession session)
  {
    var deadline = LinkCallHelper.ComputeDeadline((DateTime?)null, options, time);
    using var budget = LinkCallBudget.Create(deadline, time, session.Token);
    while (true)
    {
      if (!session.IsOpen || !state.IsCurrentSession(member.ServerId, session.SessionId))
        return;
      try
      {
        var client = new LinkControl.LinkControlClient(GetInvoker(member, session));
        using var call = client.ProbeAsync(
          new LinkProbeRequest(),
          BuildCallOptions(null, member, session, deadline, budget.Token));
        var response = await call.ResponseAsync;
        if (!string.Equals(response.ServerId, member.ServerId, StringComparison.Ordinal) ||
            !string.Equals(response.SessionId, session.SessionId, StringComparison.Ordinal))
        {
          state.RecordReverse(
            member.ServerId, session, false,
            "reverse probe response did not match the session", "InvalidResponse");
          return;
        }
        state.RecordReverse(member.ServerId, session, true, null, "ok");
        return;
      }
      catch (RpcException ex) when (IsSessionNotReadyOnNode(ex) && !budget.Expired)
      {
        // The Node installs the session when it has processed the welcome; the probe can arrive
        // in the short window before that. Retry within the same bounded probe budget.
        try
        {
          await Task.Delay(TimeSpan.FromMilliseconds(25), time, budget.Token);
        }
        catch (OperationCanceledException)
        {
          RecordProbeTimeoutIfCurrent(member, session, budget);
          return;
        }
        continue;
      }
      catch (Exception ex)
      {
        if (!session.IsOpen || !state.IsCurrentSession(member.ServerId, session.SessionId))
          return;
        var outcome = LinkCallHelper.ClassifyOutcome(ex, budget.CallerToken, session, budget, probe: true);
        switch (outcome)
        {
          case LinkCallOutcome.Cancelled:
            return;
          case LinkCallOutcome.ApplicationStatus when ex is RpcException rpcApplication:
            state.RecordReverse(
              member.ServerId, session, true, null, rpcApplication.StatusCode.ToString());
            return;
          case LinkCallOutcome.TransportFailure when ex is RpcException rpcTransport:
            state.RecordReverse(
              member.ServerId, session, false, rpcTransport.Status.Detail, rpcTransport.StatusCode.ToString());
            return;
          case LinkCallOutcome.TransportFailure when budget.Expired:
            state.RecordReverse(member.ServerId, session, false, "reverse probe timed out", "DeadlineExceeded");
            return;
          default:
            state.RecordReverse(member.ServerId, session, false, "reverse probe failed", "Unavailable");
            if (ex is not RpcException and not OperationCanceledException)
              logger.LogWarning(ex, "SiteLink reverse probe to node '{ServerId}' failed", member.ServerId);
            return;
        }
      }
    }
  }

  private void RecordProbeTimeoutIfCurrent(LinkMember member, LinkSession session, LinkCallBudget budget)
  {
    if (!session.IsOpen || !state.IsCurrentSession(member.ServerId, session.SessionId))
      return;
    if (budget.Expired)
      state.RecordReverse(member.ServerId, session, false, "reverse probe timed out", "DeadlineExceeded");
  }

  private static bool IsSessionNotReadyOnNode(RpcException ex) =>
    ex.StatusCode is StatusCode.Unavailable or StatusCode.Aborted &&
    (ex.Status.Detail.Contains("node link control session is offline", StringComparison.OrdinalIgnoreCase) ||
     ex.Status.Detail.Contains("stale link session", StringComparison.OrdinalIgnoreCase));

  private void RecordCallOutcome(
    LinkMember member, LinkSession session, Exception ex, RpcException mapped, LinkCallBudget budget)
  {
    if (!state.IsCurrentSession(member.ServerId, session.SessionId))
      return;
    var outcome = LinkCallHelper.ClassifyOutcome(ex, budget.CallerToken, session, budget);
    switch (outcome)
    {
      case LinkCallOutcome.Cancelled:
      case LinkCallOutcome.ApplicationStatus:
        // An application status (for example NotFound from a reachable FS) proves the peer is
        // there but is not a readiness change; the probe and successful calls own reachability.
        return;
      case LinkCallOutcome.TransportFailure:
        state.RecordReverse(member.ServerId, session, false, mapped.Status.Detail, mapped.StatusCode.ToString());
        return;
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

  public override Task<ListDirectoriesResponse> ListDirectories(
    ListDirectoriesRequest request, ServerCallContext context) =>
    link.ListDirectoriesAsync(request, context);

  public override Task ReadArchiveTs(
    ReadArchiveTsRequest request,
    IServerStreamWriter<ReadArchiveTsChunk> responseStream,
    ServerCallContext context) =>
    link.ReadArchiveTsAsync(request, responseStream, context);
}
