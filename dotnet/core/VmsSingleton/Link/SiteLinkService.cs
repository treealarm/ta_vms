using System.Collections.Concurrent;
using Grpc.Core;
using Google.Protobuf;
using Grpc.Net.Client;
using Vms.Control;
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
    Metadata? callerHeaders, Metadata? responseTrailers, CancellationToken ct,
    string? targetServerId = null);

  Task<ListDirectoriesResponse> ListDirectoriesAsync(
    string targetAppId, ListDirectoriesRequest request, DateTime? deadline,
    Metadata? callerHeaders, Metadata? responseTrailers, CancellationToken ct,
    string? targetServerId = null);

  Task<GetRecordingByUidResponse> GetRecordingByUidAsync(
    string targetAppId, GetRecordingByUidRequest request, DateTime? deadline,
    Metadata? callerHeaders, Metadata? responseTrailers, CancellationToken ct,
    string? targetServerId = null);

  Task<StatArchiveTsResponse> StatArchiveTsAsync(
    string targetAppId, StatArchiveTsRequest request, DateTime? deadline,
    Metadata? callerHeaders, Metadata? responseTrailers, CancellationToken ct,
    string? targetServerId = null);

  Task<GetRecordingsResponse> GetRecordingsAroundAsync(
    string targetAppId, GetRecordingsAroundRequest request, DateTime? deadline,
    Metadata? callerHeaders, Metadata? responseTrailers, CancellationToken ct,
    string? targetServerId = null);

  Task<Vms.Fs.OperationStatus> RetainEventAsync(
    string targetAppId, RetainEventRequest request, DateTime? deadline,
    Metadata? callerHeaders, Metadata? responseTrailers, CancellationToken ct,
    string? targetServerId = null);

  Task<StatExportFileResponse> StatExportFileAsync(
    string targetAppId, ExportFileRequest request, DateTime? deadline,
    Metadata? callerHeaders, Metadata? responseTrailers, CancellationToken ct,
    string? targetServerId = null);

  Task<ListExportFilesResponse> ListExportFilesAsync(
    string targetAppId, ListExportFilesRequest request, DateTime? deadline,
    Metadata? callerHeaders, Metadata? responseTrailers, CancellationToken ct,
    string? targetServerId = null);

  Task ReadArchiveTsAsync(
    string targetAppId, ReadArchiveTsRequest request,
    IServerStreamWriter<ReadArchiveTsChunk> responseStream,
    DateTime? deadline, Metadata? callerHeaders, Metadata? responseTrailers, CancellationToken ct,
    string? targetServerId = null);

  Task ReadExportFileAsync(
    string targetAppId, ReadExportFileRequest request,
    IServerStreamWriter<ReadArchiveTsChunk> responseStream,
    DateTime? deadline, Metadata? callerHeaders, Metadata? responseTrailers, CancellationToken ct,
    string? targetServerId = null);

  Task<ArchiveFrameJpegResponse> GetArchiveFrameJpegAsync(
    string targetAppId, ArchiveFrameJpegRequest request, DateTime? deadline,
    Metadata? callerHeaders, Metadata? responseTrailers, CancellationToken ct,
    string? targetServerId = null);
}

/// <summary>Direct module calls from inside the Site's VmsSingleton; no local Dapr sidecar hop
/// and the same member/session resolution and scope checks as the gateway.</summary>
public interface ISiteLinkMethodClient
{
  Task<TResponse> ForwardMethodAsync<TRequest, TResponse>(
    string methodPath, string targetAppId, string? targetServerId, TRequest request,
    DateTime? deadline, Metadata? callerHeaders, Metadata? responseTrailers, CancellationToken ct)
    where TRequest : class where TResponse : class;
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
  ILogger<SiteLinkService> logger) : ISiteLinkFsClient, ISiteLinkMethodClient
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
    var targetServerId = LinkInvocation.GetSingle(requestHeaders, LinkInvocation.TargetServerIdHeader);
    return await ResolveTargetAsync(route, targetAppId, targetServerId, ct);
  }

  public async Task<(LinkMembershipDocument Document, LinkMember Member)> ResolveTargetAsync(
    LinkRoute route, string targetAppId, CancellationToken ct) =>
    await ResolveTargetAsync(route, targetAppId, targetServerId: null, ct);

  public async Task<(LinkMembershipDocument Document, LinkMember Member)> ResolveTargetAsync(
    LinkRoute route, string targetAppId, string? targetServerId, CancellationToken ct)
  {
    if (string.IsNullOrWhiteSpace(targetAppId))
      throw new RpcException(new Status(StatusCode.InvalidArgument, "target app id is required"));
    var document = await membership.LoadAsync(ct);
    LinkMember member;
    if (string.IsNullOrWhiteSpace(targetServerId))
    {
      if (route.ServiceKind == ServiceKinds.Integration)
        throw new RpcException(new Status(
          StatusCode.PermissionDenied,
          $"a linked '{ServiceKinds.Integration}' target requires a pinned member server id"));
      member = LinkRoutes.ResolveTargetMember(document, route.ServiceKind, targetAppId);
    }
    else
    {
      member = document.FindByServerId(targetServerId)
        ?? throw new RpcException(new Status(
          StatusCode.NotFound, $"target member '{targetServerId}' is not in the membership"));
      if (!member.Active)
        throw new RpcException(new Status(StatusCode.PermissionDenied, "link membership is not active"));
      if (!member.Services.TryGetValue(route.ServiceKind, out var configured) ||
          string.IsNullOrWhiteSpace(configured))
        throw new RpcException(new Status(
          StatusCode.PermissionDenied,
          $"member '{targetServerId}' does not declare the '{route.ServiceKind}' service"));
      var wildcard = route.ServiceKind == ServiceKinds.Integration &&
                     string.Equals(configured.Trim(), "*", StringComparison.Ordinal);
      if (!wildcard &&
          !string.Equals(configured?.Trim(), targetAppId.Trim(), StringComparison.OrdinalIgnoreCase))
        throw new RpcException(new Status(
          StatusCode.PermissionDenied,
          $"target '{targetAppId}' is not a linked '{route.ServiceKind}' service of member '{targetServerId}'"));
    }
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
    Metadata? callerHeaders, LinkMember member, LinkSession session, DateTime deadline, CancellationToken ct,
    string? integrationAppId = null)
  {
    var headers = LinkInvocation.BuildCrossContourMetadata(
      callerHeaders, member.ServerId, session.SessionId);
    if (!string.IsNullOrWhiteSpace(integrationAppId))
      headers.Add(LinkInvocation.TargetIntegrationAppIdHeader, integrationAppId);
    return new(headers: headers, deadline: deadline, cancellationToken: ct);
  }

  public Task<GetFsActivityResponse> GetFsActivityAsync(
    GetFsActivityRequest request, ServerCallContext context) =>
    GetFsActivityAsync(
      LinkRoutes.RequireRoute(LinkRoutes.GetFsActivity),
      RequireTargetHeader(context.RequestHeaders),
      LinkInvocation.GetSingle(context.RequestHeaders, LinkInvocation.TargetServerIdHeader),
      request,
      context.Deadline == DateTime.MaxValue ? null : context.Deadline,
      context.RequestHeaders,
      context.ResponseTrailers,
      context.CancellationToken);

  public Task<GetFsActivityResponse> GetFsActivityAsync(
    string targetAppId, GetFsActivityRequest request, DateTime? deadline,
    Metadata? callerHeaders, Metadata? responseTrailers, CancellationToken ct,
    string? targetServerId = null) =>
    GetFsActivityAsync(
      LinkRoutes.RequireRoute(LinkRoutes.GetFsActivity),
      targetAppId, targetServerId, request, deadline, callerHeaders, responseTrailers, ct);

  private async Task<GetFsActivityResponse> GetFsActivityAsync(
    LinkRoute route, string targetAppId, string? targetServerId, GetFsActivityRequest request, DateTime? deadline,
    Metadata? callerHeaders, Metadata? responseTrailers, CancellationToken ct)
  {
    var callDeadline = LinkCallHelper.ComputeDeadline(deadline, options, time);
    using var budget = LinkCallBudget.Create(callDeadline, time, ct);
    LinkMembershipDocument document;
    LinkMember member;
    try
    {
      (document, member) = await ResolveTargetAsync(route, targetAppId, targetServerId, budget.Token);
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
      LinkInvocation.GetSingle(context.RequestHeaders, LinkInvocation.TargetServerIdHeader),
      request,
      context.Deadline == DateTime.MaxValue ? null : context.Deadline,
      context.RequestHeaders,
      context.ResponseTrailers,
      context.CancellationToken);

  public Task<ListDirectoriesResponse> ListDirectoriesAsync(
    string targetAppId, ListDirectoriesRequest request, DateTime? deadline,
    Metadata? callerHeaders, Metadata? responseTrailers, CancellationToken ct,
    string? targetServerId = null) =>
    ListDirectoriesAsync(
      LinkRoutes.RequireRoute(LinkRoutes.ListDirectories),
      targetAppId, targetServerId, request, deadline, callerHeaders, responseTrailers, ct);

  private async Task<ListDirectoriesResponse> ListDirectoriesAsync(
    LinkRoute route, string targetAppId, string? targetServerId, ListDirectoriesRequest request, DateTime? deadline,
    Metadata? callerHeaders, Metadata? responseTrailers, CancellationToken ct)
  {
    var callDeadline = LinkCallHelper.ComputeDeadline(deadline, options, time);
    using var budget = LinkCallBudget.Create(callDeadline, time, ct);
    LinkMembershipDocument document;
    LinkMember member;
    try
    {
      (document, member) = await ResolveTargetAsync(route, targetAppId, targetServerId, budget.Token);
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
      LinkInvocation.GetSingle(context.RequestHeaders, LinkInvocation.TargetServerIdHeader),
      request,
      responseStream,
      context.Deadline == DateTime.MaxValue ? null : context.Deadline,
      context.RequestHeaders,
      context.ResponseTrailers,
      context.CancellationToken);

  public Task ReadArchiveTsAsync(
    string targetAppId, ReadArchiveTsRequest request,
    IServerStreamWriter<ReadArchiveTsChunk> responseStream,
    DateTime? deadline, Metadata? callerHeaders, Metadata? responseTrailers, CancellationToken ct,
    string? targetServerId = null) =>
    ReadArchiveTsAsync(
      LinkRoutes.RequireRoute(LinkRoutes.ReadArchiveTs),
      targetAppId, targetServerId, request, responseStream, deadline, callerHeaders, responseTrailers, ct);

  private async Task ReadArchiveTsAsync(
    LinkRoute route, string targetAppId, string? targetServerId, ReadArchiveTsRequest request,
    IServerStreamWriter<ReadArchiveTsChunk> responseStream,
    DateTime? deadline, Metadata? callerHeaders, Metadata? responseTrailers, CancellationToken ct)
  {
    var callDeadline = LinkCallHelper.ComputeDeadline(deadline, options, time);
    using var budget = LinkCallBudget.Create(callDeadline, time, ct);
    LinkMembershipDocument document;
    LinkMember member;
    try
    {
      (document, member) = await ResolveTargetAsync(route, targetAppId, targetServerId, budget.Token);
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

  private async Task<TResponse> ForwardUnaryAsync<TRequest, TResponse>(
    string methodPath, string targetAppId, string? targetServerId, TRequest request,
    Func<LinkMember, TRequest> filterRequest,
    Func<LinkMember, TRequest, TResponse, TResponse> filterResponse,
    Func<CallInvoker, TRequest, CallOptions, AsyncUnaryCall<TResponse>> call,
    DateTime? deadline, Metadata? callerHeaders, Metadata? responseTrailers, CancellationToken ct,
    string operation) where TRequest : class
  {
    var route = LinkRoutes.RequireRoute(methodPath);
    var callDeadline = LinkCallHelper.ComputeDeadline(deadline, options, time);
    using var budget = LinkCallBudget.Create(callDeadline, time, ct);
    LinkMembershipDocument document;
    LinkMember member;
    try
    {
      (document, member) = await ResolveTargetAsync(route, targetAppId, targetServerId, budget.Token);
    }
    catch (OperationCanceledException) when (budget.Expired)
    {
      throw new RpcException(new Status(StatusCode.DeadlineExceeded, "link call deadline exceeded"));
    }
    catch (OperationCanceledException) when (ct.IsCancellationRequested)
    {
      throw new RpcException(new Status(StatusCode.Cancelled, "call cancelled"));
    }
    var filtered = filterRequest(member);
    var session = RequireSession(member, document);
    using var lease = session.RegisterCall(budget.Token);
    try
    {
      using var callHandle = call(
        GetInvoker(member, session), filtered,
        BuildCallOptions(callerHeaders, member, session, callDeadline, lease.Token));
      var response = await callHandle.ResponseAsync;
      var scoped = filterResponse(member, filtered, response);
      state.RecordReverse(member.ServerId, session, true, null, "ok");
      LinkCallHelper.CopyAllowedTrailers(callHandle.GetTrailers(), responseTrailers);
      return scoped;
    }
    catch (Exception ex)
    {
      var mapped = LinkCallHelper.MapFailure(ex, ct, lease, budget);
      RecordCallOutcome(member, session, ex, mapped, budget);
      if (ex is not RpcException and not OperationCanceledException)
        logger.LogWarning(ex, "SiteLink {Operation} call to node '{ServerId}' failed", operation, member.ServerId);
      throw mapped;
    }
  }

  public Task<GetRecordingByUidResponse> GetRecordingByUidAsync(
    GetRecordingByUidRequest request, ServerCallContext context) =>
    GetRecordingByUidInternalAsync(
      RequireTargetHeader(context.RequestHeaders),
      LinkInvocation.GetSingle(context.RequestHeaders, LinkInvocation.TargetServerIdHeader),
      request,
      context.Deadline == DateTime.MaxValue ? null : context.Deadline,
      context.RequestHeaders, context.ResponseTrailers, context.CancellationToken);

  public Task<GetRecordingByUidResponse> GetRecordingByUidAsync(
    string targetAppId, GetRecordingByUidRequest request, DateTime? deadline,
    Metadata? callerHeaders, Metadata? responseTrailers, CancellationToken ct,
    string? targetServerId = null) =>
    GetRecordingByUidInternalAsync(
      targetAppId, targetServerId, request, deadline, callerHeaders, responseTrailers, ct);

  private Task<GetRecordingByUidResponse> GetRecordingByUidInternalAsync(
    string targetAppId, string? targetServerId, GetRecordingByUidRequest request,
    DateTime? deadline, Metadata? callerHeaders, Metadata? responseTrailers, CancellationToken ct) =>
    ForwardUnaryAsync(
      LinkRoutes.GetRecordingByUid, targetAppId, targetServerId, request,
      member => LinkRoutes.FilterGetRecordingByUidRequest(request, member.Scope),
      (member, filtered, response) =>
        LinkRoutes.FilterGetRecordingByUidResponse(response, filtered.ClipUids, member.Scope),
      (invoker, filtered, callOptions) =>
        new FsService.FsServiceClient(invoker).GetRecordingByUidAsync(filtered, callOptions),
      deadline, callerHeaders, responseTrailers, ct, "recording lookup");

  public Task<StatArchiveTsResponse> StatArchiveTsAsync(
    StatArchiveTsRequest request, ServerCallContext context) =>
    StatArchiveTsInternalAsync(
      RequireTargetHeader(context.RequestHeaders),
      LinkInvocation.GetSingle(context.RequestHeaders, LinkInvocation.TargetServerIdHeader),
      request,
      context.Deadline == DateTime.MaxValue ? null : context.Deadline,
      context.RequestHeaders, context.ResponseTrailers, context.CancellationToken);

  public Task<StatArchiveTsResponse> StatArchiveTsAsync(
    string targetAppId, StatArchiveTsRequest request, DateTime? deadline,
    Metadata? callerHeaders, Metadata? responseTrailers, CancellationToken ct,
    string? targetServerId = null) =>
    StatArchiveTsInternalAsync(
      targetAppId, targetServerId, request, deadline, callerHeaders, responseTrailers, ct);

  private Task<StatArchiveTsResponse> StatArchiveTsInternalAsync(
    string targetAppId, string? targetServerId, StatArchiveTsRequest request,
    DateTime? deadline, Metadata? callerHeaders, Metadata? responseTrailers, CancellationToken ct) =>
    ForwardUnaryAsync(
      LinkRoutes.StatArchiveTs, targetAppId, targetServerId, request,
      member => LinkRoutes.FilterStatArchiveTsRequest(request, member.Scope),
      (member, filtered, response) => LinkRoutes.StripArchivePath(response),
      (invoker, filtered, callOptions) =>
        new FsService.FsServiceClient(invoker).StatArchiveTsAsync(filtered, callOptions),
      deadline, callerHeaders, responseTrailers, ct, "archive stat");

  public Task<GetRecordingsResponse> GetRecordingsAroundAsync(
    GetRecordingsAroundRequest request, ServerCallContext context) =>
    GetRecordingsAroundInternalAsync(
      RequireTargetHeader(context.RequestHeaders),
      LinkInvocation.GetSingle(context.RequestHeaders, LinkInvocation.TargetServerIdHeader),
      request,
      context.Deadline == DateTime.MaxValue ? null : context.Deadline,
      context.RequestHeaders, context.ResponseTrailers, context.CancellationToken);

  public Task<GetRecordingsResponse> GetRecordingsAroundAsync(
    string targetAppId, GetRecordingsAroundRequest request, DateTime? deadline,
    Metadata? callerHeaders, Metadata? responseTrailers, CancellationToken ct,
    string? targetServerId = null) =>
    GetRecordingsAroundInternalAsync(
      targetAppId, targetServerId, request, deadline, callerHeaders, responseTrailers, ct);

  private Task<GetRecordingsResponse> GetRecordingsAroundInternalAsync(
    string targetAppId, string? targetServerId, GetRecordingsAroundRequest request,
    DateTime? deadline, Metadata? callerHeaders, Metadata? responseTrailers, CancellationToken ct) =>
    ForwardUnaryAsync(
      LinkRoutes.GetRecordingsAround, targetAppId, targetServerId, request,
      member => LinkRoutes.FilterGetRecordingsAroundRequest(request, member.Scope),
      (member, filtered, response) => LinkRoutes.FilterGetRecordingsResponse(response, member.Scope),
      (invoker, filtered, callOptions) =>
        new FsService.FsServiceClient(invoker).GetRecordingsAroundAsync(filtered, callOptions),
      deadline, callerHeaders, responseTrailers, ct, "recordings around");

  public Task<Vms.Fs.OperationStatus> RetainEventAsync(
    RetainEventRequest request, ServerCallContext context) =>
    RetainEventInternalAsync(
      RequireTargetHeader(context.RequestHeaders),
      LinkInvocation.GetSingle(context.RequestHeaders, LinkInvocation.TargetServerIdHeader),
      request,
      context.Deadline == DateTime.MaxValue ? null : context.Deadline,
      context.RequestHeaders, context.ResponseTrailers, context.CancellationToken);

  public Task<Vms.Fs.OperationStatus> RetainEventAsync(
    string targetAppId, RetainEventRequest request, DateTime? deadline,
    Metadata? callerHeaders, Metadata? responseTrailers, CancellationToken ct,
    string? targetServerId = null) =>
    RetainEventInternalAsync(
      targetAppId, targetServerId, request, deadline, callerHeaders, responseTrailers, ct);

  private Task<Vms.Fs.OperationStatus> RetainEventInternalAsync(
    string targetAppId, string? targetServerId, RetainEventRequest request,
    DateTime? deadline, Metadata? callerHeaders, Metadata? responseTrailers, CancellationToken ct) =>
    ForwardUnaryAsync(
      LinkRoutes.RetainEvent, targetAppId, targetServerId, request,
      member => LinkRoutes.FilterRetainEventRequest(request, member.Scope),
      (member, filtered, response) => response,
      (invoker, filtered, callOptions) =>
        new FsService.FsServiceClient(invoker).RetainEventAsync(filtered, callOptions),
      deadline, callerHeaders, responseTrailers, ct, "retain event");

  public Task<StatExportFileResponse> StatExportFileAsync(
    ExportFileRequest request, ServerCallContext context) =>
    StatExportFileInternalAsync(
      RequireTargetHeader(context.RequestHeaders),
      LinkInvocation.GetSingle(context.RequestHeaders, LinkInvocation.TargetServerIdHeader),
      request,
      context.Deadline == DateTime.MaxValue ? null : context.Deadline,
      context.RequestHeaders, context.ResponseTrailers, context.CancellationToken);

  public Task<StatExportFileResponse> StatExportFileAsync(
    string targetAppId, ExportFileRequest request, DateTime? deadline,
    Metadata? callerHeaders, Metadata? responseTrailers, CancellationToken ct,
    string? targetServerId = null) =>
    StatExportFileInternalAsync(
      targetAppId, targetServerId, request, deadline, callerHeaders, responseTrailers, ct);

  private Task<StatExportFileResponse> StatExportFileInternalAsync(
    string targetAppId, string? targetServerId, ExportFileRequest request,
    DateTime? deadline, Metadata? callerHeaders, Metadata? responseTrailers, CancellationToken ct) =>
    ForwardUnaryAsync(
      LinkRoutes.StatExportFile, targetAppId, targetServerId, request,
      member => LinkRoutes.FilterExportFileRequest(request, member.Scope),
      (member, filtered, response) => response,
      (invoker, filtered, callOptions) =>
        new FsService.FsServiceClient(invoker).StatExportFileAsync(filtered, callOptions),
      deadline, callerHeaders, responseTrailers, ct, "export stat");

  public Task<ListExportFilesResponse> ListExportFilesAsync(
    ListExportFilesRequest request, ServerCallContext context) =>
    ListExportFilesInternalAsync(
      RequireTargetHeader(context.RequestHeaders),
      LinkInvocation.GetSingle(context.RequestHeaders, LinkInvocation.TargetServerIdHeader),
      request,
      context.Deadline == DateTime.MaxValue ? null : context.Deadline,
      context.RequestHeaders, context.ResponseTrailers, context.CancellationToken);

  public Task<ListExportFilesResponse> ListExportFilesAsync(
    string targetAppId, ListExportFilesRequest request, DateTime? deadline,
    Metadata? callerHeaders, Metadata? responseTrailers, CancellationToken ct,
    string? targetServerId = null) =>
    ListExportFilesInternalAsync(
      targetAppId, targetServerId, request, deadline, callerHeaders, responseTrailers, ct);

  private Task<ListExportFilesResponse> ListExportFilesInternalAsync(
    string targetAppId, string? targetServerId, ListExportFilesRequest request,
    DateTime? deadline, Metadata? callerHeaders, Metadata? responseTrailers, CancellationToken ct) =>
    ForwardUnaryAsync(
      LinkRoutes.ListExportFiles, targetAppId, targetServerId, request,
      member => LinkRoutes.FilterListExportFilesRequest(request, member.Scope),
      (member, filtered, response) => LinkRoutes.FilterListExportFilesResponse(response, member.Scope),
      (invoker, filtered, callOptions) =>
        new FsService.FsServiceClient(invoker).ListExportFilesAsync(filtered, callOptions),
      deadline, callerHeaders, responseTrailers, ct, "export listing");

  public Task<ArchiveFrameJpegResponse> GetArchiveFrameJpegAsync(
    ArchiveFrameJpegRequest request, ServerCallContext context) =>
    GetArchiveFrameJpegInternalAsync(
      RequireTargetHeader(context.RequestHeaders),
      LinkInvocation.GetSingle(context.RequestHeaders, LinkInvocation.TargetServerIdHeader),
      request,
      context.Deadline == DateTime.MaxValue ? null : context.Deadline,
      context.RequestHeaders, context.ResponseTrailers, context.CancellationToken);

  public Task<ArchiveFrameJpegResponse> GetArchiveFrameJpegAsync(
    string targetAppId, ArchiveFrameJpegRequest request, DateTime? deadline,
    Metadata? callerHeaders, Metadata? responseTrailers, CancellationToken ct,
    string? targetServerId = null) =>
    GetArchiveFrameJpegInternalAsync(
      targetAppId, targetServerId, request, deadline, callerHeaders, responseTrailers, ct);

  private Task<ArchiveFrameJpegResponse> GetArchiveFrameJpegInternalAsync(
    string targetAppId, string? targetServerId, ArchiveFrameJpegRequest request,
    DateTime? deadline, Metadata? callerHeaders, Metadata? responseTrailers, CancellationToken ct) =>
    ForwardUnaryAsync(
      LinkRoutes.GetArchiveFrameJpeg, targetAppId, targetServerId, request,
      member => LinkRoutes.FilterGetArchiveFrameJpegRequest(request, member.Scope),
      (member, filtered, response) => LinkRoutes.FilterGetArchiveFrameJpegResponse(response),
      (invoker, filtered, callOptions) =>
        new CameraControlService.CameraControlServiceClient(invoker)
          .GetArchiveFrameJpegAsync(filtered, callOptions),
      deadline, callerHeaders, responseTrailers, ct, "archive frame");

  public Task ReadExportFileAsync(
    ReadExportFileRequest request,
    IServerStreamWriter<ReadArchiveTsChunk> responseStream,
    ServerCallContext context) =>
    ReadExportFileInternalAsync(
      RequireTargetHeader(context.RequestHeaders),
      LinkInvocation.GetSingle(context.RequestHeaders, LinkInvocation.TargetServerIdHeader),
      request, responseStream,
      context.Deadline == DateTime.MaxValue ? null : context.Deadline,
      context.RequestHeaders, context.ResponseTrailers, context.CancellationToken);

  public Task ReadExportFileAsync(
    string targetAppId, ReadExportFileRequest request,
    IServerStreamWriter<ReadArchiveTsChunk> responseStream,
    DateTime? deadline, Metadata? callerHeaders, Metadata? responseTrailers, CancellationToken ct,
    string? targetServerId = null) =>
    ReadExportFileInternalAsync(
      targetAppId, targetServerId, request, responseStream, deadline,
      callerHeaders, responseTrailers, ct);

  private async Task ReadExportFileInternalAsync(
    string targetAppId, string? targetServerId, ReadExportFileRequest request,
    IServerStreamWriter<ReadArchiveTsChunk> responseStream,
    DateTime? deadline, Metadata? callerHeaders, Metadata? responseTrailers, CancellationToken ct)
  {
    var route = LinkRoutes.RequireRoute(LinkRoutes.ReadExportFile);
    var callDeadline = LinkCallHelper.ComputeDeadline(deadline, options, time);
    using var budget = LinkCallBudget.Create(callDeadline, time, ct);
    LinkMembershipDocument document;
    LinkMember member;
    try
    {
      (document, member) = await ResolveTargetAsync(route, targetAppId, targetServerId, budget.Token);
    }
    catch (OperationCanceledException) when (budget.Expired)
    {
      throw new RpcException(new Status(StatusCode.DeadlineExceeded, "link call deadline exceeded"));
    }
    catch (OperationCanceledException) when (ct.IsCancellationRequested)
    {
      throw new RpcException(new Status(StatusCode.Cancelled, "call cancelled"));
    }
    var filtered = LinkRoutes.FilterReadExportFileRequest(request, member.Scope);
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
      call = client.ReadExportFile(
        filtered, BuildCallOptions(callerHeaders, member, session, callDeadline, lease.Token));
      while (await call.ResponseStream.MoveNext(lease.Token))
      {
        var chunk = call.ResponseStream.Current;
        transferred += (ulong)chunk.Data.Length;
        if (transferred > limitBytes)
          throw new RpcException(new Status(
            StatusCode.ResourceExhausted, "export transfer exceeded the link limit"));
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
        logger.LogWarning(ex, "SiteLink export stream to node '{ServerId}' failed", member.ServerId);
      throw mapped;
    }
    finally
    {
      call?.Dispose();
    }
  }

  public Task<TResponse> ForwardGenericUnaryAsync<TRequest, TResponse>(
    LinkMethodSpec spec, TRequest request, ServerCallContext context)
    where TRequest : class where TResponse : class
  {
    DateTime? deadline = context.Deadline == DateTime.MaxValue ? null : context.Deadline;
    return ForwardGenericUnaryCoreAsync<TRequest, TResponse>(
      spec, RequireTargetHeader(context.RequestHeaders),
      LinkInvocation.GetSingle(context.RequestHeaders, LinkInvocation.TargetServerIdHeader),
      request, deadline, context.RequestHeaders, context.ResponseTrailers, context.CancellationToken);
  }

  private async Task<TResponse> ForwardGenericUnaryCoreAsync<TRequest, TResponse>(
    LinkMethodSpec spec, string targetAppId, string? targetServerId, TRequest request,
    DateTime? deadline, Metadata? callerHeaders, Metadata? responseTrailers, CancellationToken ct)
    where TRequest : class where TResponse : class
  {
    var route = LinkRoutes.RequireRoute(spec.Path);
    var callDeadline = LinkCallHelper.ComputeDeadline(deadline, options, time);
    using var budget = LinkCallBudget.Create(callDeadline, time, ct);
    LinkMembershipDocument document;
    LinkMember member;
    try
    {
      (document, member) = await ResolveTargetAsync(route, targetAppId, targetServerId, budget.Token);
    }
    catch (OperationCanceledException) when (budget.Expired)
    {
      throw new RpcException(new Status(StatusCode.DeadlineExceeded, "link call deadline exceeded"));
    }
    catch (OperationCanceledException) when (ct.IsCancellationRequested)
    {
      throw new RpcException(new Status(StatusCode.Cancelled, "call cancelled"));
    }
    if (request is IMessage requestMessage)
      LinkScopeFilter.ValidateRequest(requestMessage, member.Scope);
    var session = RequireSession(member, document);
    using var lease = session.RegisterCall(budget.Token);
    try
    {
      var method = (Method<TRequest, TResponse>)spec.Method;
      using var call = GetInvoker(member, session).AsyncUnaryCall(
        method, null,
        BuildCallOptions(
          callerHeaders, member, session, callDeadline, lease.Token,
          route.ServiceKind == ServiceKinds.Integration ? targetAppId : null),
        request);
      var response = await call.ResponseAsync;
      if (response is IMessage responseMessage)
        LinkScopeFilter.FilterResponse(responseMessage, member.Scope);
      state.RecordReverse(member.ServerId, session, true, null, "ok");
      LinkCallHelper.CopyAllowedTrailers(call.GetTrailers(), responseTrailers);
      return response;
    }
    catch (Exception ex)
    {
      var mapped = LinkCallHelper.MapFailure(ex, ct, lease, budget);
      RecordCallOutcome(member, session, ex, mapped, budget);
      if (ex is not RpcException and not OperationCanceledException)
        logger.LogWarning(ex, "SiteLink method {Path} to node '{ServerId}' failed", spec.Path, member.ServerId);
      throw mapped;
    }
  }

  public async Task ForwardGenericServerStreamAsync<TRequest, TResponse>(
    LinkMethodSpec spec, TRequest request, IServerStreamWriter<TResponse> responseStream,
    ServerCallContext context)
    where TRequest : class where TResponse : class
  {
    var route = LinkRoutes.RequireRoute(spec.Path);
    var targetAppId = RequireTargetHeader(context.RequestHeaders);
    var targetServerId = LinkInvocation.GetSingle(context.RequestHeaders, LinkInvocation.TargetServerIdHeader);
    DateTime? deadline = context.Deadline == DateTime.MaxValue ? null : context.Deadline;
    var callDeadline = LinkCallHelper.ComputeDeadline(deadline, options, time);
    using var budget = LinkCallBudget.Create(callDeadline, time, context.CancellationToken);
    LinkMembershipDocument document;
    LinkMember member;
    try
    {
      (document, member) = await ResolveTargetAsync(route, targetAppId, targetServerId, budget.Token);
    }
    catch (OperationCanceledException) when (budget.Expired)
    {
      throw new RpcException(new Status(StatusCode.DeadlineExceeded, "link call deadline exceeded"));
    }
    catch (OperationCanceledException) when (context.CancellationToken.IsCancellationRequested)
    {
      throw new RpcException(new Status(StatusCode.Cancelled, "call cancelled"));
    }
    if (request is IMessage requestMessage)
      LinkScopeFilter.ValidateRequest(requestMessage, member.Scope);
    var session = RequireSession(member, document);
    using var lease = session.RegisterCall(budget.Token);
    AsyncServerStreamingCall<TResponse>? call = null;
    try
    {
      var method = (Method<TRequest, TResponse>)spec.Method;
      call = GetInvoker(member, session).AsyncServerStreamingCall(
        method, null,
        BuildCallOptions(context.RequestHeaders, member, session, callDeadline, lease.Token),
        request);
      while (await call.ResponseStream.MoveNext(lease.Token))
      {
        var item = call.ResponseStream.Current;
        if (item is IMessage row && !LinkScopeFilter.IsAllowedStreamRow(row, member.Scope))
          continue;
        await responseStream.WriteAsync(item, lease.Token);
      }
      state.RecordReverse(member.ServerId, session, true, null, "ok");
      LinkCallHelper.CopyAllowedTrailers(call.GetTrailers(), context.ResponseTrailers);
    }
    catch (Exception ex)
    {
      var mapped = LinkCallHelper.MapFailure(ex, context.CancellationToken, lease, budget);
      RecordCallOutcome(member, session, ex, mapped, budget);
      if (ex is not RpcException and not OperationCanceledException)
        logger.LogWarning(ex, "SiteLink stream {Path} to node '{ServerId}' failed", spec.Path, member.ServerId);
      throw mapped;
    }
    finally
    {
      call?.Dispose();
    }
  }

  public async Task<TResponse> ForwardMethodAsync<TRequest, TResponse>(
    string methodPath, string targetAppId, string? targetServerId, TRequest request,
    DateTime? deadline, Metadata? callerHeaders, Metadata? responseTrailers, CancellationToken ct)
    where TRequest : class where TResponse : class
  {
    if (LinkMethodCatalog.TryGet(methodPath, out var spec))
      return await ForwardGenericUnaryCoreAsync<TRequest, TResponse>(
        spec, targetAppId, targetServerId, request, deadline, callerHeaders, responseTrailers, ct);
    throw new RpcException(new Status(
      StatusCode.PermissionDenied, $"link method '{methodPath}' is not allowed"));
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
  public override Task<GetRecordingsResponse> GetRecordings(
    GetRecordingsFromToRequest request, ServerCallContext context) =>
    link.ForwardGenericUnaryAsync<GetRecordingsFromToRequest, GetRecordingsResponse>(
      LinkMethodCatalog.RequireSpec("/vms.fs.FsService/GetRecordings"), request, context);

  public override Task<GetRecordingRangesResponse> GetRecordingRanges(
    GetRecordingRangesRequest request, ServerCallContext context) =>
    link.ForwardGenericUnaryAsync<GetRecordingRangesRequest, GetRecordingRangesResponse>(
      LinkMethodCatalog.RequireSpec("/vms.fs.FsService/GetRecordingRanges"), request, context);

  public override Task<GetRecordingCoverageResponse> GetRecordingCoverage(
    GetRecordingCoverageRequest request, ServerCallContext context) =>
    link.ForwardGenericUnaryAsync<GetRecordingCoverageRequest, GetRecordingCoverageResponse>(
      LinkMethodCatalog.RequireSpec("/vms.fs.FsService/GetRecordingCoverage"), request, context);

  public override Task<GetRecordingTimelineResponse> GetRecordingTimeline(
    GetRecordingTimelineRequest request, ServerCallContext context) =>
    link.ForwardGenericUnaryAsync<GetRecordingTimelineRequest, GetRecordingTimelineResponse>(
      LinkMethodCatalog.RequireSpec("/vms.fs.FsService/GetRecordingTimeline"), request, context);

  public override Task<GetRecordingsResponse> GetClipsFrom(
    GetClipsFromRequest request, ServerCallContext context) =>
    link.ForwardGenericUnaryAsync<GetClipsFromRequest, GetRecordingsResponse>(
      LinkMethodCatalog.RequireSpec("/vms.fs.FsService/GetClipsFrom"), request, context);

  public override Task<GetCameraRetentionStatusResponse> GetCameraRetentionStatus(
    GetCameraRetentionStatusRequest request, ServerCallContext context) =>
    link.ForwardGenericUnaryAsync<GetCameraRetentionStatusRequest, GetCameraRetentionStatusResponse>(
      LinkMethodCatalog.RequireSpec("/vms.fs.FsService/GetCameraRetentionStatus"), request, context);

  public override Task<ListRetentionEventsResponse> ListRetentionEvents(
    ListRetentionEventsRequest request, ServerCallContext context) =>
    link.ForwardGenericUnaryAsync<ListRetentionEventsRequest, ListRetentionEventsResponse>(
      LinkMethodCatalog.RequireSpec("/vms.fs.FsService/ListRetentionEvents"), request, context);

  public override Task<ListSourceOutagesResponse> ListSourceOutages(
    ListSourceOutagesRequest request, ServerCallContext context) =>
    link.ForwardGenericUnaryAsync<ListSourceOutagesRequest, ListSourceOutagesResponse>(
      LinkMethodCatalog.RequireSpec("/vms.fs.FsService/ListSourceOutages"), request, context);

  public override Task<ListSourceStatesResponse> ListSourceStates(
    ListSourceStatesRequest request, ServerCallContext context) =>
    link.ForwardGenericUnaryAsync<ListSourceStatesRequest, ListSourceStatesResponse>(
      LinkMethodCatalog.RequireSpec("/vms.fs.FsService/ListSourceStates"), request, context);

  public override Task<GetRecordingsResponse> GetClipsForEvent(
    GetClipsForEventRequest request, ServerCallContext context) =>
    link.ForwardGenericUnaryAsync<GetClipsForEventRequest, GetRecordingsResponse>(
      LinkMethodCatalog.RequireSpec("/vms.fs.FsService/GetClipsForEvent"), request, context);

  public override Task<GetClipIndexesResponse> GetClipIndexes(
    GetClipIndexesRequest request, ServerCallContext context) =>
    link.ForwardGenericUnaryAsync<GetClipIndexesRequest, GetClipIndexesResponse>(
      LinkMethodCatalog.RequireSpec("/vms.fs.FsService/GetClipIndexes"), request, context);

  public override Task<GetMetadataSamplesResponse> GetMetadataSamples(
    GetMetadataSamplesRequest request, ServerCallContext context) =>
    link.ForwardGenericUnaryAsync<GetMetadataSamplesRequest, GetMetadataSamplesResponse>(
      LinkMethodCatalog.RequireSpec("/vms.fs.FsService/GetMetadataSamples"), request, context);

  public override Task<GetMetadataCoverageResponse> GetMetadataCoverage(
    GetMetadataCoverageRequest request, ServerCallContext context) =>
    link.ForwardGenericUnaryAsync<GetMetadataCoverageRequest, GetMetadataCoverageResponse>(
      LinkMethodCatalog.RequireSpec("/vms.fs.FsService/GetMetadataCoverage"), request, context);

  public override Task<RecordingReadiness> CheckRecordingReadiness(
    RecordingReadinessRequest request, ServerCallContext context) =>
    link.ForwardGenericUnaryAsync<RecordingReadinessRequest, RecordingReadiness>(
      LinkMethodCatalog.RequireSpec("/vms.fs.FsService/CheckRecordingReadiness"), request, context);

  public override Task<GetCameraStorageResponse> GetCameraStorage(
    GetCameraStorageRequest request, ServerCallContext context) =>
    link.ForwardGenericUnaryAsync<GetCameraStorageRequest, GetCameraStorageResponse>(
      LinkMethodCatalog.RequireSpec("/vms.fs.FsService/GetCameraStorage"), request, context);

  public override Task<GetFsActivityResponse> GetFsActivity(
    GetFsActivityRequest request, ServerCallContext context) =>
    link.GetFsActivityAsync(request, context);

  public override Task<ListDirectoriesResponse> ListDirectories(
    ListDirectoriesRequest request, ServerCallContext context) =>
    link.ListDirectoriesAsync(request, context);

  public override Task<GetRecordingByUidResponse> GetRecordingByUid(
    GetRecordingByUidRequest request, ServerCallContext context) =>
    link.GetRecordingByUidAsync(request, context);

  public override Task<StatArchiveTsResponse> StatArchiveTs(
    StatArchiveTsRequest request, ServerCallContext context) =>
    link.StatArchiveTsAsync(request, context);

  public override Task<Vms.Fs.OperationStatus> RetainEvent(
    RetainEventRequest request, ServerCallContext context) =>
    link.RetainEventAsync(request, context);

  public override Task<GetRecordingsResponse> GetRecordingsAround(
    GetRecordingsAroundRequest request, ServerCallContext context) =>
    link.GetRecordingsAroundAsync(request, context);

  public override Task<StatExportFileResponse> StatExportFile(
    ExportFileRequest request, ServerCallContext context) =>
    link.StatExportFileAsync(request, context);

  public override Task<ListExportFilesResponse> ListExportFiles(
    ListExportFilesRequest request, ServerCallContext context) =>
    link.ListExportFilesAsync(request, context);

  public override Task ReadArchiveTs(
    ReadArchiveTsRequest request,
    IServerStreamWriter<ReadArchiveTsChunk> responseStream,
    ServerCallContext context) =>
    link.ReadArchiveTsAsync(request, responseStream, context);

  public override Task ReadExportFile(
    ReadExportFileRequest request,
    IServerStreamWriter<ReadArchiveTsChunk> responseStream,
    ServerCallContext context) =>
    link.ReadExportFileAsync(request, responseStream, context);
}

public sealed class SiteLinkLiveGateway(SiteLinkService link) : Vms.Live.LiveSessionService.LiveSessionServiceBase
{
  public override Task<Vms.Live.LiveOpenResponse> OpenSession(
    Vms.Live.LiveOpenRequest request, ServerCallContext context) =>
    link.ForwardGenericUnaryAsync<Vms.Live.LiveOpenRequest, Vms.Live.LiveOpenResponse>(
      LinkMethodCatalog.RequireSpec(LinkRoutes.LiveOpenSession), request, context);

  public override Task<Vms.Live.LiveSessionStatus> RenewSession(
    Vms.Live.LiveSessionRef request, ServerCallContext context) =>
    link.ForwardGenericUnaryAsync<Vms.Live.LiveSessionRef, Vms.Live.LiveSessionStatus>(
      LinkMethodCatalog.RequireSpec(LinkRoutes.LiveRenewSession), request, context);

  public override Task<Vms.Live.LiveSessionStatus> CloseSession(
    Vms.Live.LiveSessionRef request, ServerCallContext context) =>
    link.ForwardGenericUnaryAsync<Vms.Live.LiveSessionRef, Vms.Live.LiveSessionStatus>(
      LinkMethodCatalog.RequireSpec(LinkRoutes.LiveCloseSession), request, context);
}

public sealed class SiteLinkMediaGateway(SiteLinkService link) : CameraControlService.CameraControlServiceBase
{
  public override Task<Vms.Control.OperationStatus> RemoveCamera(
    SourceRequest request, ServerCallContext context) =>
    link.ForwardGenericUnaryAsync<SourceRequest, Vms.Control.OperationStatus>(
      LinkMethodCatalog.RequireSpec("/vms.control.CameraControlService/RemoveCamera"), request, context);

  public override Task<Vms.Control.OperationStatus> SetCameraState(
    CameraState request, ServerCallContext context) =>
    link.ForwardGenericUnaryAsync<CameraState, Vms.Control.OperationStatus>(
      LinkMethodCatalog.RequireSpec("/vms.control.CameraControlService/SetCameraState"), request, context);

  public override Task<Vms.Control.OperationStatus> EnsureWebRtcStreaming(
    EnsureWebRtcStreamingRequest request, ServerCallContext context) =>
    link.ForwardGenericUnaryAsync<EnsureWebRtcStreamingRequest, Vms.Control.OperationStatus>(
      LinkMethodCatalog.RequireSpec("/vms.control.CameraControlService/EnsureWebRtcStreaming"), request, context);

  public override Task<Vms.Control.OperationStatus> EnsureAnalyticsPush(
    EnsureAnalyticsPushRequest request, ServerCallContext context) =>
    link.ForwardGenericUnaryAsync<EnsureAnalyticsPushRequest, Vms.Control.OperationStatus>(
      LinkMethodCatalog.RequireSpec("/vms.control.CameraControlService/EnsureAnalyticsPush"), request, context);

  public override Task<Vms.Control.OperationStatus> StopAnalyticsPush(
    AnalyticsPushKey request, ServerCallContext context) =>
    link.ForwardGenericUnaryAsync<AnalyticsPushKey, Vms.Control.OperationStatus>(
      LinkMethodCatalog.RequireSpec("/vms.control.CameraControlService/StopAnalyticsPush"), request, context);

  public override Task<EdgeImportJob> StartEdgeImport(
    EdgeImportRequest request, ServerCallContext context) =>
    link.ForwardGenericUnaryAsync<EdgeImportRequest, EdgeImportJob>(
      LinkMethodCatalog.RequireSpec("/vms.control.CameraControlService/StartEdgeImport"), request, context);

  public override Task<EdgeImportJob> GetEdgeImportJob(
    EdgeImportJobKey request, ServerCallContext context) =>
    link.ForwardGenericUnaryAsync<EdgeImportJobKey, EdgeImportJob>(
      LinkMethodCatalog.RequireSpec("/vms.control.CameraControlService/GetEdgeImportJob"), request, context);

  public override Task<Vms.Control.OperationStatus> CancelEdgeImport(
    EdgeImportJobKey request, ServerCallContext context) =>
    link.ForwardGenericUnaryAsync<EdgeImportJobKey, Vms.Control.OperationStatus>(
      LinkMethodCatalog.RequireSpec("/vms.control.CameraControlService/CancelEdgeImport"), request, context);

  public override Task<ListEdgeImportJobsResponse> ListEdgeImportJobs(
    ListEdgeImportJobsRequest request, ServerCallContext context) =>
    link.ForwardGenericUnaryAsync<ListEdgeImportJobsRequest, ListEdgeImportJobsResponse>(
      LinkMethodCatalog.RequireSpec("/vms.control.CameraControlService/ListEdgeImportJobs"), request, context);

  public override Task<ArchiveFrameJpegResponse> GetArchiveFrameJpeg(
    ArchiveFrameJpegRequest request, ServerCallContext context) =>
    link.GetArchiveFrameJpegAsync(request, context);
}
