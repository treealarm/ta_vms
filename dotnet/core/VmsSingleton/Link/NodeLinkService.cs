using Grpc.Core;
using Vms.Control;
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

  public async Task<StatArchiveTsResponse> StatArchiveTsAsync(
    StatArchiveTsRequest request, ServerCallContext context)
  {
    var deadline = LinkCallHelper.ComputeDeadline(context, options, time);
    using var budget = LinkCallBudget.Create(deadline, time, context.CancellationToken);
    var admitted = await AdmitAsync(context, LinkRoutes.StatArchiveTs, budget.Token);
    var filtered = LinkRoutes.FilterStatArchiveTsRequest(request, admitted.Member.Scope);
    using var lease = admitted.Session.RegisterCall(budget.Token);
    var client = new FsService.FsServiceClient(invokers.Get(admitted.LocalAppId));
    try
    {
      var (_, recording) = await ProveClipOwnerAsync(
        client, filtered.ClipUid, admitted.Member.Scope, deadline, lease.Token);
      using var call = client.StatArchiveTsAsync(filtered, BuildCallOptions(deadline, lease.Token));
      var response = await call.ResponseAsync;
      LinkCallHelper.CopyAllowedTrailers(call.GetTrailers(), context.ResponseTrailers);
      return LinkRoutes.StripArchivePath(response);
    }
    catch (Exception ex)
    {
      if (ex is not RpcException and not OperationCanceledException)
        logger.LogWarning(ex, "NodeLink archive stat for '{ServerId}' failed", admitted.Member.ServerId);
      throw LinkCallHelper.MapFailure(ex, context.CancellationToken, lease, budget);
    }
  }

  private static async Task<(string CameraId, Recording Recording)> ProveClipOwnerAsync(
    FsService.FsServiceClient client, string clipUid, LinkMembershipScope scope,
    DateTime deadline, CancellationToken ct)
  {
    using var lookupCall = client.GetRecordingByUidAsync(
      new GetRecordingByUidRequest { ClipUids = { clipUid } }, BuildCallOptions(deadline, ct));
    var lookup = await lookupCall.ResponseAsync;
    var recording = LinkRoutes.RequireAllowedRecording(lookup.Recordings, clipUid, scope);
    return (recording.CameraId, recording);
  }

  public async Task<GetRecordingsResponse> GetRecordingsAroundAsync(
    GetRecordingsAroundRequest request, ServerCallContext context)
  {
    var deadline = LinkCallHelper.ComputeDeadline(context, options, time);
    using var budget = LinkCallBudget.Create(deadline, time, context.CancellationToken);
    var admitted = await AdmitAsync(context, LinkRoutes.GetRecordingsAround, budget.Token);
    var filtered = LinkRoutes.FilterGetRecordingsAroundRequest(request, admitted.Member.Scope);
    using var lease = admitted.Session.RegisterCall(budget.Token);
    var client = new FsService.FsServiceClient(invokers.Get(admitted.LocalAppId));
    try
    {
      using var call = client.GetRecordingsAroundAsync(filtered, BuildCallOptions(deadline, lease.Token));
      var response = await call.ResponseAsync;
      LinkCallHelper.CopyAllowedTrailers(call.GetTrailers(), context.ResponseTrailers);
      return LinkRoutes.FilterGetRecordingsResponse(response, admitted.Member.Scope);
    }
    catch (Exception ex)
    {
      if (ex is not RpcException and not OperationCanceledException)
        logger.LogWarning(ex, "NodeLink recordings around for '{ServerId}' failed", admitted.Member.ServerId);
      throw LinkCallHelper.MapFailure(ex, context.CancellationToken, lease, budget);
    }
  }

  public async Task<StatExportFileResponse> StatExportFileAsync(
    ExportFileRequest request, ServerCallContext context)
  {
    var deadline = LinkCallHelper.ComputeDeadline(context, options, time);
    using var budget = LinkCallBudget.Create(deadline, time, context.CancellationToken);
    var admitted = await AdmitAsync(context, LinkRoutes.StatExportFile, budget.Token);
    var filtered = LinkRoutes.FilterExportFileRequest(request, admitted.Member.Scope);
    using var lease = admitted.Session.RegisterCall(budget.Token);
    var client = new FsService.FsServiceClient(invokers.Get(admitted.LocalAppId));
    try
    {
      using var call = client.StatExportFileAsync(filtered, BuildCallOptions(deadline, lease.Token));
      var response = await call.ResponseAsync;
      LinkCallHelper.CopyAllowedTrailers(call.GetTrailers(), context.ResponseTrailers);
      return response;
    }
    catch (Exception ex)
    {
      if (ex is not RpcException and not OperationCanceledException)
        logger.LogWarning(ex, "NodeLink export stat for '{ServerId}' failed", admitted.Member.ServerId);
      throw LinkCallHelper.MapFailure(ex, context.CancellationToken, lease, budget);
    }
  }

  public async Task<ListExportFilesResponse> ListExportFilesAsync(
    ListExportFilesRequest request, ServerCallContext context)
  {
    var deadline = LinkCallHelper.ComputeDeadline(context, options, time);
    using var budget = LinkCallBudget.Create(deadline, time, context.CancellationToken);
    var admitted = await AdmitAsync(context, LinkRoutes.ListExportFiles, budget.Token);
    var filtered = LinkRoutes.FilterListExportFilesRequest(request, admitted.Member.Scope);
    using var lease = admitted.Session.RegisterCall(budget.Token);
    var client = new FsService.FsServiceClient(invokers.Get(admitted.LocalAppId));
    try
    {
      using var call = client.ListExportFilesAsync(filtered, BuildCallOptions(deadline, lease.Token));
      var response = await call.ResponseAsync;
      LinkCallHelper.CopyAllowedTrailers(call.GetTrailers(), context.ResponseTrailers);
      return LinkRoutes.FilterListExportFilesResponse(response, admitted.Member.Scope);
    }
    catch (Exception ex)
    {
      if (ex is not RpcException and not OperationCanceledException)
        logger.LogWarning(ex, "NodeLink export listing for '{ServerId}' failed", admitted.Member.ServerId);
      throw LinkCallHelper.MapFailure(ex, context.CancellationToken, lease, budget);
    }
  }

  public async Task ReadExportFileAsync(
    ReadExportFileRequest request,
    IServerStreamWriter<ReadArchiveTsChunk> responseStream,
    ServerCallContext context)
  {
    var deadline = LinkCallHelper.ComputeDeadline(context, options, time);
    using var budget = LinkCallBudget.Create(deadline, time, context.CancellationToken);
    var admitted = await AdmitAsync(context, LinkRoutes.ReadExportFile, budget.Token);
    var filtered = LinkRoutes.FilterReadExportFileRequest(request, admitted.Member.Scope);
    using var lease = admitted.Session.RegisterCall(budget.Token);
    var client = new FsService.FsServiceClient(invokers.Get(admitted.LocalAppId));
    var limitBytes = filtered.Length == 0
      ? LinkRoutes.MaxArchiveTransferBytes
      : Math.Min(filtered.Length, LinkRoutes.MaxArchiveTransferBytes);
    AsyncServerStreamingCall<ReadArchiveTsChunk>? call = null;
    ulong transferred = 0;
    try
    {
      call = client.ReadExportFile(filtered, BuildCallOptions(deadline, lease.Token));
      while (await call.ResponseStream.MoveNext(lease.Token))
      {
        var chunk = call.ResponseStream.Current;
        transferred += (ulong)chunk.Data.Length;
        if (transferred > limitBytes)
          throw new RpcException(new Status(
            StatusCode.ResourceExhausted, "export transfer exceeded the link limit"));
        await responseStream.WriteAsync(chunk, lease.Token);
      }
      LinkCallHelper.CopyAllowedTrailers(call.GetTrailers(), context.ResponseTrailers);
    }
    catch (Exception ex)
    {
      if (ex is not RpcException and not OperationCanceledException)
        logger.LogWarning(ex, "NodeLink export stream for '{ServerId}' failed", admitted.Member.ServerId);
      throw LinkCallHelper.MapFailure(ex, context.CancellationToken, lease, budget);
    }
    finally
    {
      call?.Dispose();
    }
  }

  public async Task<ArchiveFrameJpegResponse> GetArchiveFrameJpegAsync(
    ArchiveFrameJpegRequest request, ServerCallContext context)
  {
    var deadline = LinkCallHelper.ComputeDeadline(context, options, time);
    using var budget = LinkCallBudget.Create(deadline, time, context.CancellationToken);
    var admitted = await AdmitAsync(context, LinkRoutes.GetArchiveFrameJpeg, budget.Token);
    var filtered = LinkRoutes.FilterGetArchiveFrameJpegRequest(request, admitted.Member.Scope);
    using var lease = admitted.Session.RegisterCall(budget.Token);
    var fsAppId = localServices.ResolveAppId(LinkRoutes.ServiceKindFs);
    var fsClient = new FsService.FsServiceClient(invokers.Get(fsAppId));
    var mediaClient = new CameraControlService.CameraControlServiceClient(invokers.Get(admitted.LocalAppId));
    try
    {
      // The path never comes from the Site: prove the clip from this node's own FS index and
      // resolve its absolute path here.
      var (_, recording) = await ProveClipOwnerAsync(
        fsClient, filtered.ClipUid, admitted.Member.Scope, deadline, lease.Token);
      if (string.IsNullOrWhiteSpace(recording.ClipUid))
        throw new RpcException(new Status(StatusCode.NotFound, "clip not found"));
      using var statCall = fsClient.StatArchiveTsAsync(
        new StatArchiveTsRequest { ClipUid = recording.ClipUid }, BuildCallOptions(deadline, lease.Token));
      var stat = await statCall.ResponseAsync;
      if (!stat.Exists || string.IsNullOrWhiteSpace(stat.FilePath))
        throw new RpcException(new Status(
          StatusCode.NotFound,
          string.IsNullOrWhiteSpace(stat.Message) ? "clip file not found" : stat.Message));
      using var mediaCall = mediaClient.GetArchiveFrameJpegAsync(
        new ArchiveFrameJpegRequest { FilePath = stat.FilePath, OffsetMs = filtered.OffsetMs },
        BuildCallOptions(deadline, lease.Token));
      var response = await mediaCall.ResponseAsync;
      LinkCallHelper.CopyAllowedTrailers(mediaCall.GetTrailers(), context.ResponseTrailers);
      return LinkRoutes.FilterGetArchiveFrameJpegResponse(response);
    }
    catch (Exception ex)
    {
      if (ex is not RpcException and not OperationCanceledException)
        logger.LogWarning(ex, "NodeLink archive frame for '{ServerId}' failed", admitted.Member.ServerId);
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

  public override Task<StatArchiveTsResponse> StatArchiveTs(
    StatArchiveTsRequest request, ServerCallContext context) =>
    link.StatArchiveTsAsync(request, context);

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

public sealed class NodeLinkMediaGateway(NodeLinkService link) : CameraControlService.CameraControlServiceBase
{
  public override Task<ArchiveFrameJpegResponse> GetArchiveFrameJpeg(
    ArchiveFrameJpegRequest request, ServerCallContext context) =>
    link.GetArchiveFrameJpegAsync(request, context);
}
