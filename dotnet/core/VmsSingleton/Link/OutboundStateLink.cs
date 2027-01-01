using Google.Protobuf;
using Grpc.Core;
using Vms.Link;
using VmsLog;
using VmsJournal;
using ProtoState = Vms.State;

namespace VmsSingleton.Link;

/// <summary>
/// Site side of the replaceable state channel (plan 47g §2): validates the authenticated member's
/// transfer, stamps the delivery session and routes it to the Site's single state receiver
/// (VmsCfg). The receiver owns the projection; the transport never reads another service's table.
/// </summary>
public sealed class SiteStateGateway(
  IServiceInvokerFactory invokers,
  IReadOnlyDictionary<string, string> receiverAppIds,
  ILogger<SiteStateGateway> logger)
{
  public async Task<byte[]> DeliverAsync(
    SiteAuthenticatedCall call, byte[] serializedTransfer, DateTime deadline, CancellationToken ct)
  {
    ProtoState.StateTransfer transfer;
    try
    {
      transfer = ProtoState.StateTransfer.Parser.ParseFrom(serializedTransfer);
    }
    catch (InvalidProtocolBufferException)
    {
      throw new RpcException(new Status(StatusCode.InvalidArgument, "malformed state transfer"));
    }
    if (!receiverAppIds.TryGetValue(JournalReceivers.Cfg, out var receiverAppId) ||
        string.IsNullOrWhiteSpace(receiverAppId))
      throw new RpcException(new Status(
        StatusCode.FailedPrecondition, "state projection receiver is not configured on this Site"));
    var client = new ProtoState.OutboundStateIngress.OutboundStateIngressClient(
      invokers.Get(receiverAppId));
    try
    {
      ProtoState.StateOperationStatus status;
      switch (transfer.BodyCase)
      {
        case ProtoState.StateTransfer.BodyOneofCase.Changes:
        {
          var batch = transfer.Changes.Clone();
          ValidateIdentity(call, batch.MembershipId, batch.SourceId, "state change batch");
          batch.DeliverySessionNumber = call.Session.SessionNumber;
          status = await client.DeliverStateChangesAsync(
            batch, deadline: deadline, cancellationToken: ct);
          break;
        }
        case ProtoState.StateTransfer.BodyOneofCase.SnapshotPage:
        {
          var page = transfer.SnapshotPage.Clone();
          ValidateIdentity(call, page.MembershipId, page.SourceId, "state snapshot page");
          page.DeliverySessionNumber = call.Session.SessionNumber;
          status = await client.DeliverStateSnapshotPageAsync(
            page, deadline: deadline, cancellationToken: ct);
          break;
        }
        default:
          throw new RpcException(new Status(StatusCode.InvalidArgument, "state transfer body is empty"));
      }
      return status.ToByteArray();
    }
    catch (RpcException ex)
    {
      logger.LogWarning(
        "State receiver '{Receiver}' refused delivery for '{ServerId}': {Detail}",
        JournalReceivers.Cfg, call.Member.ServerId, ex.Status.Detail);
      throw new RpcException(new Status(ex.StatusCode, ex.Status.Detail));
    }
    catch (Exception ex) when (ex is not OperationCanceledException)
    {
      logger.LogWarning(ex,
        "State receiver '{Receiver}' delivery failed for '{ServerId}'",
        JournalReceivers.Cfg, call.Member.ServerId);
      throw new RpcException(new Status(StatusCode.Unavailable, "state receiver is unavailable"));
    }
  }

  private static void ValidateIdentity(
    SiteAuthenticatedCall call, string membershipId, string sourceId, string what)
  {
    if (!string.Equals(membershipId, call.Member.MembershipId, StringComparison.Ordinal))
      throw new RpcException(new Status(
        StatusCode.PermissionDenied, $"{what} membership does not match the active link membership"));
    if (!string.Equals(sourceId, call.Member.ServerId, StringComparison.Ordinal))
      throw new RpcException(new Status(
        StatusCode.PermissionDenied, $"{what} source does not match the authenticated node"));
  }
}

/// <summary>
/// Node side of the replaceable state channel (plan 47g §2). Runs independently after the
/// handshake: immediately takes a paginated snapshot with a boundary, then streams deltas after
/// that boundary and periodically takes a fresh snapshot to repair anything missed between
/// reconnects. Any missed state is replaced by the next snapshot; it is never mixed with history.
/// </summary>
public sealed class NodeOutboundStateLink(
  LinkOptions options,
  IServiceInvokerFactory invokers,
  string localCfgAppId,
  TimeProvider time,
  ILogger<NodeOutboundStateLink> logger)
{
  public async Task RunAsync(
    LinkControl.LinkControlClient siteClient,
    LinkMember self,
    string authorityId,
    LinkSession session,
    CancellationToken ct)
  {
    ProtoState.OutboundStateSource.OutboundStateSourceClient source;
    try
    {
      source = new ProtoState.OutboundStateSource.OutboundStateSourceClient(
        invokers.Get(localCfgAppId));
    }
    catch (Exception ex)
    {
      logger.LogWarning(ex, "Node state: local VmsCfg app id '{AppId}' is not resolved", localCfgAppId);
      return;
    }
    var headers = LinkInvocation.BuildCrossContourMetadata(
      null, self.ServerId, session.SessionId);
    using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, session.Token);
    var token = linked.Token;
    var attempt = 0;

    while (!token.IsCancellationRequested && session.IsOpen)
    {
      try
      {
        var descriptor = await source.BeginStateSnapshotAsync(
          new ProtoState.BeginStateSnapshotRequest
          {
            MembershipId = self.MembershipId,
            SourceId = self.ServerId,
          },
          deadline: LinkCallHelper.ComputeDeadline((DateTime?)null, options, time),
          cancellationToken: token);
        var snapshotTick = time.GetTimestamp();
        for (uint pageIndex = 0; pageIndex < descriptor.TotalPages; pageIndex++)
        {
          var page = await source.PullStateSnapshotPageAsync(
            new ProtoState.PullStateSnapshotPageRequest
            {
              SnapshotId = descriptor.SnapshotId,
              PageIndex = pageIndex,
            },
            deadline: LinkCallHelper.ComputeDeadline((DateTime?)null, options, time),
            cancellationToken: token);
          var status = await DeliverAsync(
            siteClient, headers, self, session,
            new ProtoState.StateTransfer { SnapshotPage = page }, token);
          if (!status.Success)
          {
            logger.LogWarning(
              "Node state snapshot page {Page}/{Total} for '{ServerId}' was refused: {Detail}",
              pageIndex + 1, descriptor.TotalPages, self.ServerId, status.Detail);
            throw new InvalidOperationException(
              $"state snapshot page was refused: {status.Detail}");
          }
        }
        var cursor = descriptor.BoundarySeq;
        attempt = 0;
        logger.LogInformation(
          "Node state snapshot {Snapshot} delivered for '{ServerId}' at boundary {Boundary} ({Entries} entries, {Pages} pages)",
          descriptor.SnapshotId, self.ServerId, descriptor.BoundarySeq,
          descriptor.TotalEntries, descriptor.TotalPages);

        while (!token.IsCancellationRequested && session.IsOpen &&
               time.GetElapsedTime(snapshotTick) < options.StateReconcileInterval)
        {
          var batch = await source.PullStateChangesAsync(
            new ProtoState.PullStateChangesRequest
            {
              MembershipId = self.MembershipId,
              SourceId = self.ServerId,
              AfterSeq = cursor,
              MaxRecords = StateLimits.MaxBatchRecords,
              MaxBytes = StateLimits.MaxBatchBytes,
            },
            deadline: LinkCallHelper.ComputeDeadline((DateTime?)null, options, time),
            cancellationToken: token);
          if (batch.Records.Count > 0)
          {
            var status = await DeliverAsync(
              siteClient, headers, self, session,
              new ProtoState.StateTransfer { Changes = batch }, token);
            if (!status.Success)
            {
              logger.LogWarning(
                "Node state delta batch for '{ServerId}' was refused: {Detail}",
                self.ServerId, status.Detail);
              throw new InvalidOperationException($"state delta batch was refused: {status.Detail}");
            }
            cursor = batch.NextSeq;
            if (batch.HasMore)
              continue;
          }
          var remaining = options.StateReconcileInterval - time.GetElapsedTime(snapshotTick);
          if (remaining <= TimeSpan.Zero)
            break;
          var wait = options.OutboundPollInterval < remaining
            ? options.OutboundPollInterval
            : remaining;
          await Task.Delay(wait, time, token);
        }
      }
      catch (OperationCanceledException) when (token.IsCancellationRequested || session.IsClosed)
      {
        return;
      }
      catch (RpcException ex) when (ex.StatusCode == StatusCode.Unimplemented)
      {
        logger.LogInformation(
          "State sync is not implemented on this path for '{ServerId}'; state channel stays idle",
          self.ServerId);
        return;
      }
      catch (Exception ex)
      {
        attempt++;
        logger.LogWarning(ex,
          "Node state sync for '{ServerId}' failed; retrying", self.ServerId);
        try
        {
          await Task.Delay(
            JournalBackoff.Next(attempt, TimeSpan.FromMilliseconds(100), TimeSpan.FromSeconds(5), null),
            time, token);
        }
        catch (OperationCanceledException)
        {
          return;
        }
      }
    }
  }

  private async Task<ProtoState.StateOperationStatus> DeliverAsync(
    LinkControl.LinkControlClient siteClient,
    Metadata headers,
    LinkMember self,
    LinkSession session,
    ProtoState.StateTransfer transfer,
    CancellationToken ct)
  {
    var deadline = LinkCallHelper.ComputeDeadline((DateTime?)null, options, time);
    using var budget = LinkCallBudget.Create(deadline, time, ct);
    var response = await siteClient.DeliverStateAsync(
      new LinkStateRequest { Transfer = ByteString.CopyFrom(transfer.ToByteArray()) },
      headers, deadline, budget.Token);
    return ProtoState.StateOperationStatus.Parser.ParseFrom(response.Status);
  }
}
