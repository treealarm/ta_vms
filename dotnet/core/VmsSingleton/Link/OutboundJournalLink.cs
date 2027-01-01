using Google.Protobuf;
using Grpc.Core;
using Vms.Link;
using VmsJournal;
using VmsLog;
using ProtoJournal = Vms.Journal;

namespace VmsSingleton.Link;

/// <summary>
/// Site side of the outbound journal transfer (plan 47g §1): validates the authenticated member's
/// batch envelope, routes the stream to its single receiving owner and returns that owner's
/// durable acknowledgement. The delivery session is stamped from the authenticated control
/// session, never trusted from the payload.
/// </summary>
public sealed class SiteOutboundJournalGateway(
  IServiceInvokerFactory invokers,
  IReadOnlyDictionary<string, string> receiverAppIds,
  ILogger<SiteOutboundJournalGateway> logger)
{
  public async Task<byte[]> DeliverAsync(
    SiteAuthenticatedCall call, byte[] serializedBatch, DateTime deadline, CancellationToken ct)
  {
    ProtoJournal.OutboundJournalBatch proto;
    try
    {
      proto = ProtoJournal.OutboundJournalBatch.Parser.ParseFrom(serializedBatch);
    }
    catch (InvalidProtocolBufferException)
    {
      throw new RpcException(new Status(StatusCode.InvalidArgument, "malformed journal batch"));
    }

    var batch = JournalProto.FromProto(proto);
    if (!string.Equals(batch.Stream.MembershipId, call.Member.MembershipId, StringComparison.Ordinal))
      throw new RpcException(new Status(
        StatusCode.PermissionDenied, "batch membership does not match the active link membership"));
    if (!string.IsNullOrWhiteSpace(batch.Stream.TargetParent) &&
        !string.Equals(batch.Stream.TargetParent, call.Document.AuthorityId, StringComparison.Ordinal))
      throw new RpcException(new Status(
        StatusCode.PermissionDenied, "batch target parent does not match this Site"));
    if (!call.Member.Services.TryGetValue(LinkRoutes.ServiceKindFs, out var fsAppId) ||
        !string.Equals(batch.Stream.Producer, fsAppId, StringComparison.OrdinalIgnoreCase))
      throw new RpcException(new Status(
        StatusCode.PermissionDenied, "batch producer does not match the member's linked service"));
    if (!receiverAppIds.TryGetValue(batch.Stream.Receiver, out var receiverAppId) ||
        string.IsNullOrWhiteSpace(receiverAppId))
      throw new RpcException(new Status(
        StatusCode.FailedPrecondition,
        $"receiving owner '{batch.Stream.Receiver}' is not configured on this Site"));

    // The transport stamps the authenticated session; a replayed old-session batch cannot claim
    // the new session.
    proto.DeliverySessionNumber = call.Session.SessionNumber;
    var client = new ProtoJournal.OutboundJournalIngress.OutboundJournalIngressClient(
      invokers.Get(receiverAppId));
    try
    {
      var ack = await client.DeliverBatchAsync(
        proto,
        deadline: deadline,
        cancellationToken: ct);
      return ack.ToByteArray();
    }
    catch (RpcException ex)
    {
      logger.LogWarning(
        "Outbound journal receiver '{Receiver}' refused delivery for '{ServerId}': {Detail}",
        batch.Stream.Receiver, call.Member.ServerId, ex.Status.Detail);
      throw new RpcException(new Status(ex.StatusCode, ex.Status.Detail));
    }
    catch (Exception ex) when (ex is not OperationCanceledException)
    {
      logger.LogWarning(ex,
        "Outbound journal receiver '{Receiver}' delivery failed for '{ServerId}'",
        batch.Stream.Receiver, call.Member.ServerId);
      throw new RpcException(new Status(StatusCode.Unavailable, "receiving owner is unavailable"));
    }
  }

  public async Task<LinkOutboundStreamStateResponse> GetStreamStateAsync(
    SiteAuthenticatedCall call, LinkOutboundStreamRef streamRef, DateTime deadline, CancellationToken ct)
  {
    if (!string.Equals(streamRef.MembershipId, call.Member.MembershipId, StringComparison.Ordinal))
      throw new RpcException(new Status(
        StatusCode.PermissionDenied, "stream membership does not match the active link membership"));
    if (!receiverAppIds.TryGetValue(streamRef.Receiver, out var receiverAppId) ||
        string.IsNullOrWhiteSpace(receiverAppId))
      throw new RpcException(new Status(
        StatusCode.FailedPrecondition,
        $"receiving owner '{streamRef.Receiver}' is not configured on this Site"));
    var client = new ProtoJournal.OutboundJournalIngress.OutboundJournalIngressClient(
      invokers.Get(receiverAppId));
    var state = await client.GetStreamStateAsync(
      new ProtoJournal.GetJournalStreamStateRequest
      {
        Stream = new ProtoJournal.JournalStream
        {
          MembershipId = streamRef.MembershipId,
          Producer = streamRef.Producer,
          Receiver = streamRef.Receiver,
          Partition = streamRef.Partition,
        },
      },
      deadline: deadline,
      cancellationToken: ct);
    return new LinkOutboundStreamStateResponse
    {
      CheckpointSeq = state.CheckpointSeq,
      BarrierSession = state.BarrierSession,
      BarrierAllowed = state.BarrierAllowed,
      RecoveryRequired = state.RecoveryRequired,
      RecoveryDetail = state.RecoveryDetail,
      SchemaError = state.SchemaError,
      SchemaErrorDetail = state.SchemaErrorDetail,
    };
  }
}

/// <summary>
/// Installs the membership session barrier (membership_id, session, allowed) at every receiving
/// owner when a link session opens, replaces or closes (plan 47g §1). Each receiver is retried
/// independently in the background: a normal reconnect never waits for an unavailable archival
/// receiver before the working ones may flow.
/// </summary>
public sealed class SiteOutboundBarrierCoordinator(
  IServiceInvokerFactory invokers,
  IReadOnlyDictionary<string, string> receiverAppIds,
  TimeProvider time,
  ILogger<SiteOutboundBarrierCoordinator> logger) : IDisposable
{
  private readonly CancellationTokenSource _disposed = new();

  public void NotifyOpened(LinkSession session)
  {
    foreach (var (receiver, appId) in receiverAppIds)
      _ = Task.Run(() => InstallOpenedAsync(receiver, appId, session));
  }

  public void NotifyClosed(string membershipId, ulong sessionNumber)
  {
    foreach (var (receiver, appId) in receiverAppIds)
      _ = Task.Run(() => InstallClosedAsync(receiver, appId, membershipId, sessionNumber));
  }

  private async Task InstallOpenedAsync(string receiver, string appId, LinkSession session)
  {
    using var linked = CancellationTokenSource.CreateLinkedTokenSource(
      _disposed.Token, session.Token);
    var attempt = 0;
    while (!linked.IsCancellationRequested && session.IsOpen && !_disposed.IsCancellationRequested)
    {
      try
      {
        var result = await InstallBarrierAsync(
          appId, receiver, session.MembershipId, session.SessionNumber, allowed: true,
          linked.Token);
        if (result.Success)
        {
          logger.LogInformation(
            "Outbound barrier {Membership}/{Session} allowed at receiver '{Receiver}'",
            session.MembershipId, session.SessionNumber, receiver);
          return;
        }
        logger.LogWarning(
          "Outbound barrier {Membership}/{Session} refused at receiver '{Receiver}': {Detail}",
          session.MembershipId, session.SessionNumber, receiver, result.Detail);
      }
      catch (OperationCanceledException)
      {
        return;
      }
      catch (Exception ex)
      {
        logger.LogWarning(ex,
          "Outbound barrier install failed at receiver '{Receiver}' for '{ServerId}'",
          receiver, session.ServerId);
      }
      attempt++;
      try
      {
        await Task.Delay(
          JournalBackoff.Next(attempt, TimeSpan.FromMilliseconds(200), TimeSpan.FromSeconds(5), null),
          time, linked.Token);
      }
      catch (OperationCanceledException)
      {
        return;
      }
    }
  }

  private async Task InstallClosedAsync(
    string receiver, string appId, string membershipId, ulong sessionNumber)
  {
    var attempt = 0;
    while (!_disposed.IsCancellationRequested)
    {
      try
      {
        var result = await InstallBarrierAsync(
          appId, receiver, membershipId, sessionNumber, allowed: false, _disposed.Token);
        if (result.Success)
        {
          logger.LogInformation(
            "Outbound barrier {Membership}/{Session} disallowed at receiver '{Receiver}'",
            membershipId, sessionNumber, receiver);
          return;
        }
        if (result.Detail.Contains("older", StringComparison.OrdinalIgnoreCase))
          return;
        logger.LogWarning(
          "Outbound barrier close refused at receiver '{Receiver}': {Detail}",
          receiver, result.Detail);
      }
      catch (OperationCanceledException) when (_disposed.IsCancellationRequested)
      {
        return;
      }
      catch (Exception ex)
      {
        logger.LogWarning(ex,
          "Outbound barrier close failed at receiver '{Receiver}'", receiver);
      }
      attempt++;
      try
      {
        await Task.Delay(
          JournalBackoff.Next(attempt, TimeSpan.FromMilliseconds(200), TimeSpan.FromSeconds(10), null),
          time, _disposed.Token);
      }
      catch (OperationCanceledException)
      {
        return;
      }
    }
  }

  private async Task<ProtoJournal.JournalOperationStatus> InstallBarrierAsync(
    string appId, string receiver, string membershipId, ulong sessionNumber, bool allowed,
    CancellationToken ct)
  {
    var client = new ProtoJournal.OutboundJournalIngress.OutboundJournalIngressClient(
      invokers.Get(appId));
    return await client.InstallBarrierAsync(
      new ProtoJournal.InstallJournalBarrierRequest
      {
        MembershipId = membershipId,
        SessionNumber = sessionNumber,
        Allowed = allowed,
        Receiver = receiver,
      },
      cancellationToken: ct);
  }

  public void Dispose() => _disposed.Cancel();
}
