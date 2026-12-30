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
  ILocalServiceResolver localServices,
  IServiceInvokerFactory invokers,
  NodeLinkAuthenticator authenticator,
  TimeProvider time,
  ILogger<NodeLinkService> logger)
{
  private sealed record AdmittedCall(LinkMember Member, LinkSession Session, string LocalAppId);

  private async Task<AdmittedCall> AdmitAsync(
    ServerCallContext context, string methodPath, CancellationToken token)
  {
    var route = LinkRoutes.RequireRoute(methodPath);
    var authenticated = await authenticator.AuthenticateAsync(context, token);
    var self = authenticated.Self;
    var session = authenticated.Session;

    if (!self.Services.TryGetValue(route.ServiceKind, out var configured) ||
        string.IsNullOrWhiteSpace(configured))
      throw new RpcException(new Status(
        StatusCode.FailedPrecondition,
        $"node membership does not declare a '{route.ServiceKind}' service"));
    string localAppId;
    try
    {
      localAppId = localServices.ResolveAppId(route.ServiceKind);
    }
    catch (InvalidOperationException ex)
    {
      throw new RpcException(new Status(StatusCode.FailedPrecondition, ex.Message));
    }
    if (!string.Equals(configured, localAppId, StringComparison.OrdinalIgnoreCase))
      throw new RpcException(new Status(
        StatusCode.FailedPrecondition, "local node pair does not match the membership service app id"));

    return new AdmittedCall(self, session, localAppId);
  }

  private static CallOptions BuildCallOptions(DateTime deadline, CancellationToken ct) =>
    new(
      headers: null,
      deadline: deadline,
      cancellationToken: ct);

  public async Task<GetFsActivityResponse> GetFsActivityAsync(
    GetFsActivityRequest request, ServerCallContext context)
  {
    var deadline = LinkCallHelper.ComputeDeadline(context, options, time);
    using var budget = LinkCallBudget.Create(deadline, time, context.CancellationToken);
    var admitted = await AdmitAsync(context, LinkRoutes.GetFsActivity, budget.Token);
    var filtered = LinkRoutes.FilterGetFsActivityRequest(request, admitted.Member.Scope);
    using var lease = admitted.Session.RegisterCall(budget.Token);
    var client = new FsService.FsServiceClient(invokers.Get(admitted.LocalAppId));
    try
    {
      using var call = client.GetFsActivityAsync(filtered, BuildCallOptions(deadline, lease.Token));
      var response = await call.ResponseAsync;
      var scoped = LinkRoutes.FilterGetFsActivityResponse(response, admitted.Member.Scope, filtered.Limit);
      LinkCallHelper.CopyAllowedTrailers(call.GetTrailers(), context.ResponseTrailers);
      return scoped;
    }
    catch (Exception ex)
    {
      if (ex is not RpcException and not OperationCanceledException)
        logger.LogWarning(ex, "NodeLink local call for '{ServerId}' failed", admitted.Member.ServerId);
      throw LinkCallHelper.MapFailure(ex, context.CancellationToken, lease, budget);
    }
  }

  public async Task<ListDirectoriesResponse> ListDirectoriesAsync(
    ListDirectoriesRequest request, ServerCallContext context)
  {
    var deadline = LinkCallHelper.ComputeDeadline(context, options, time);
    using var budget = LinkCallBudget.Create(deadline, time, context.CancellationToken);
    var admitted = await AdmitAsync(context, LinkRoutes.ListDirectories, budget.Token);
    var filtered = LinkRoutes.FilterListDirectoriesRequest(request);
    using var lease = admitted.Session.RegisterCall(budget.Token);
    var client = new FsService.FsServiceClient(invokers.Get(admitted.LocalAppId));
    try
    {
      using var call = client.ListDirectoriesAsync(filtered, BuildCallOptions(deadline, lease.Token));
      var response = await call.ResponseAsync;
      LinkCallHelper.CopyAllowedTrailers(call.GetTrailers(), context.ResponseTrailers);
      return response;
    }
    catch (Exception ex)
    {
      if (ex is not RpcException and not OperationCanceledException)
        logger.LogWarning(ex, "NodeLink directory listing for '{ServerId}' failed", admitted.Member.ServerId);
      throw LinkCallHelper.MapFailure(ex, context.CancellationToken, lease, budget);
    }
  }

  public async Task<GetRecordingByUidResponse> GetRecordingByUidAsync(
    GetRecordingByUidRequest request, ServerCallContext context)
  {
    var deadline = LinkCallHelper.ComputeDeadline(context, options, time);
    using var budget = LinkCallBudget.Create(deadline, time, context.CancellationToken);
    var admitted = await AdmitAsync(context, LinkRoutes.GetRecordingByUid, budget.Token);
    var filtered = LinkRoutes.FilterGetRecordingByUidRequest(request, admitted.Member.Scope);
    using var lease = admitted.Session.RegisterCall(budget.Token);
    var client = new FsService.FsServiceClient(invokers.Get(admitted.LocalAppId));
    try
    {
      using var call = client.GetRecordingByUidAsync(filtered, BuildCallOptions(deadline, lease.Token));
      var response = await call.ResponseAsync;
      LinkCallHelper.CopyAllowedTrailers(call.GetTrailers(), context.ResponseTrailers);
      return LinkRoutes.FilterGetRecordingByUidResponse(response, filtered.ClipUids, admitted.Member.Scope);
    }
    catch (Exception ex)
    {
      if (ex is not RpcException and not OperationCanceledException)
        logger.LogWarning(ex, "NodeLink local lookup for '{ServerId}' failed", admitted.Member.ServerId);
      throw LinkCallHelper.MapFailure(ex, context.CancellationToken, lease, budget);
    }
  }

  public async Task ReadArchiveTsAsync(
    ReadArchiveTsRequest request,
    IServerStreamWriter<ReadArchiveTsChunk> responseStream,
    ServerCallContext context)
  {
    var deadline = LinkCallHelper.ComputeDeadline(context, options, time);
    using var budget = LinkCallBudget.Create(deadline, time, context.CancellationToken);
    var admitted = await AdmitAsync(context, LinkRoutes.ReadArchiveTs, budget.Token);
    var filtered = LinkRoutes.FilterReadArchiveTsRequest(request, admitted.Member.Scope);
    using var lease = admitted.Session.RegisterCall(budget.Token);
    var client = new FsService.FsServiceClient(invokers.Get(admitted.LocalAppId));
    var limitBytes = filtered.Length == 0
      ? LinkRoutes.MaxArchiveTransferBytes
      : Math.Min(filtered.Length, LinkRoutes.MaxArchiveTransferBytes);
    AsyncServerStreamingCall<ReadArchiveTsChunk>? call = null;
    ulong transferred = 0;
    try
    {
      // Independently prove the clip's owner from this node's local FS index before the first
      // byte; a forged request cannot name a camera that is not in the indexed recording.
      using var lookupCall = client.GetRecordingByUidAsync(
        new GetRecordingByUidRequest { ClipUids = { filtered.ClipUid } },
        BuildCallOptions(deadline, lease.Token));
      var lookup = await lookupCall.ResponseAsync;
      LinkRoutes.RequireAllowedRecording(lookup.Recordings, filtered.ClipUid, admitted.Member.Scope);

      call = client.ReadArchiveTs(filtered, BuildCallOptions(deadline, lease.Token));
      while (await call.ResponseStream.MoveNext(lease.Token))
      {
        var chunk = call.ResponseStream.Current;
        transferred += (ulong)chunk.Data.Length;
        if (transferred > limitBytes)
          throw new RpcException(new Status(
            StatusCode.ResourceExhausted, "archive transfer exceeded the link limit"));
        await responseStream.WriteAsync(chunk, lease.Token);
      }
      LinkCallHelper.CopyAllowedTrailers(call.GetTrailers(), context.ResponseTrailers);
    }
    catch (Exception ex)
    {
      if (ex is not RpcException and not OperationCanceledException)
        logger.LogWarning(ex, "NodeLink local stream for '{ServerId}' failed", admitted.Member.ServerId);
      throw LinkCallHelper.MapFailure(ex, context.CancellationToken, lease, budget);
    }
    finally
    {
      call?.Dispose();
    }
  }
}

public sealed class NodeLinkFsGateway(NodeLinkService link) : FsService.FsServiceBase
{
  public override Task<GetFsActivityResponse> GetFsActivity(
    GetFsActivityRequest request, ServerCallContext context) =>
    link.GetFsActivityAsync(request, context);

  public override Task<ListDirectoriesResponse> ListDirectories(
    ListDirectoriesRequest request, ServerCallContext context) =>
    link.ListDirectoriesAsync(request, context);

  public override Task<GetRecordingByUidResponse> GetRecordingByUid(
    GetRecordingByUidRequest request, ServerCallContext context) =>
    link.GetRecordingByUidAsync(request, context);

  public override Task ReadArchiveTs(
    ReadArchiveTsRequest request,
    IServerStreamWriter<ReadArchiveTsChunk> responseStream,
    ServerCallContext context) =>
    link.ReadArchiveTsAsync(request, responseStream, context);
}
