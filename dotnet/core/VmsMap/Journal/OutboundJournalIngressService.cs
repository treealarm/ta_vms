using Grpc.Core;
using VmsJournal;
using ProtoJournal = Vms.Journal;

namespace VmsMap.Journal;

/// <summary>
/// Receiver-side owner API of the outbound journal (plan 47g §1). The batch is validated against
/// the schema before any state is touched; a schema error stops this stream alone. The durable
/// inbox write, its contiguous checkpoint and the session barrier check share one transaction and
/// lock; an acknowledgement means durable reception, not completed projection.
/// </summary>
public sealed class OutboundJournalIngressService(
  OutboundInboxStore store,
  OutboundProjectionSignal signal,
  ILogger<OutboundJournalIngressService> logger) : ProtoJournal.OutboundJournalIngress.OutboundJournalIngressBase
{
  public override async Task<ProtoJournal.OutboundJournalAck> DeliverBatch(
    ProtoJournal.OutboundJournalBatch request, ServerCallContext context)
  {
    var ct = context.CancellationToken;
    JournalStreamKey stream;
    JournalBatch batch;
    try
    {
      var protoStream = request.Stream ?? new ProtoJournal.JournalStream();
      if (string.IsNullOrWhiteSpace(protoStream.MembershipId) ||
          string.IsNullOrWhiteSpace(protoStream.Producer) ||
          string.IsNullOrWhiteSpace(protoStream.Receiver) ||
          string.IsNullOrWhiteSpace(protoStream.Partition))
        throw new InvalidDataException("journal stream identity is incomplete");
      stream = JournalProto.ToStreamKey(protoStream);
      if (!string.Equals(stream.Receiver, JournalReceivers.Map, StringComparison.Ordinal))
        throw new InvalidDataException(
          $"stream receiver '{stream.Receiver}' is not owned by VmsMap");
      if (request.DeliverySessionNumber == 0)
        throw new InvalidDataException("delivery_session_number is required");
      batch = JournalProto.FromProto(request);

      // Validate the whole batch shape and every snapshot before writing anything: a schema error
      // must leave no partial prefix and must stop only this stream.
      JournalRules.ValidateBatch(batch);
      foreach (var entry in batch.Entries)
      {
        if (!JournalReceivers.AllowsFactKind(stream.Receiver, entry.FactKind))
          throw new InvalidDataException(
            $"fact kind '{entry.FactKind}' is not routed to receiver '{stream.Receiver}'");
        if (!string.Equals(entry.Epoch, stream.MembershipId, StringComparison.Ordinal))
          throw new InvalidDataException(
            "journal entry epoch does not match the stream membership epoch");
        if (entry.PartCount == 1)
        {
          JournalSnapshots.ValidateFact(
            entry.FactKind, entry.FactUuid, entry.FactRevision, entry.Payload);
        }
        if (string.Equals(entry.FactKind, JournalFactKinds.JournalGap, StringComparison.Ordinal) &&
            entry.PartCount != 1)
          throw new InvalidDataException("journal gap marker must be a single entry");
      }
    }
    catch (InvalidDataException ex)
    {
      var key = TryKey(request.Stream);
      if (key is null)
        throw new RpcException(new Status(StatusCode.InvalidArgument, ex.Message));
      await store.MarkSchemaErrorAsync(key, ex.Message, ct);
      logger.LogWarning(
        "Outbound journal schema error on stream {Stream}: {Detail}", key, ex.Message);
      var state = await store.GetStreamStateAsync(key, ct);
      return new ProtoJournal.OutboundJournalAck
      {
        Stream = request.Stream,
        AckSeq = state.CheckpointSeq,
        ExpectedSeq = state.CheckpointSeq + 1,
        SchemaError = true,
        Detail = ex.Message,
      };
    }

    InboxIngestResult result;
    try
    {
      result = await store.DeliverAsync(batch, ct);
    }
    catch (OperationCanceledException) when (ct.IsCancellationRequested)
    {
      throw;
    }
    catch (InvalidDataException ex)
    {
      // A multi-part fact only becomes decodable after assembly: a schema error there still stops
      // this stream without touching other streams.
      await store.MarkSchemaErrorAsync(stream, ex.Message, ct);
      logger.LogWarning(
        "Outbound journal schema error on stream {Stream} after assembly: {Detail}", stream, ex.Message);
      var state = await store.GetStreamStateAsync(stream, ct);
      return new ProtoJournal.OutboundJournalAck
      {
        Stream = request.Stream,
        AckSeq = state.CheckpointSeq,
        ExpectedSeq = state.CheckpointSeq + 1,
        SchemaError = true,
        Detail = ex.Message,
      };
    }
    catch (Exception ex)
    {
      logger.LogWarning(ex, "Outbound journal delivery failed on stream {Stream}", stream);
      throw new RpcException(new Status(StatusCode.Unavailable, "inbox write failed"));
    }

    if (result.Rejection is not null)
    {
      throw new RpcException(new Status(
        StatusCode.FailedPrecondition, result.Rejection));
    }
    if (result.Ack.Quarantined)
    {
      logger.LogWarning(
        "Outbound journal quarantined a batch on stream {Stream}: {Detail}",
        stream, result.Ack.Detail);
    }
    if (result.Ack.AckSeq > 0 || result.Ack.Quarantined)
      signal.Notify();
    return JournalProto.ToProto(result.Ack);
  }

  public override async Task<ProtoJournal.JournalOperationStatus> InstallBarrier(
    ProtoJournal.InstallJournalBarrierRequest request, ServerCallContext context)
  {
    if (!string.IsNullOrWhiteSpace(request.Receiver) &&
        !string.Equals(request.Receiver, JournalReceivers.Map, StringComparison.Ordinal))
      return new ProtoJournal.JournalOperationStatus
      {
        Success = false,
        Detail = $"receiver '{request.Receiver}' is not this service",
      };
    try
    {
      var result = await store.InstallBarrierAsync(
        request.MembershipId, request.SessionNumber, request.Allowed, context.CancellationToken);
      return new ProtoJournal.JournalOperationStatus
      {
        Success = result.Success,
        Detail = result.Detail,
      };
    }
    catch (OperationCanceledException) when (context.CancellationToken.IsCancellationRequested)
    {
      throw;
    }
    catch (Exception ex)
    {
      logger.LogWarning(ex, "Outbound barrier install failed for membership {Membership}",
        request.MembershipId);
      return new ProtoJournal.JournalOperationStatus
      {
        Success = false,
        Detail = "barrier storage is unavailable",
      };
    }
  }

  public override async Task<ProtoJournal.JournalStreamState> GetStreamState(
    ProtoJournal.GetJournalStreamStateRequest request, ServerCallContext context)
  {
    var key = TryKey(request.Stream);
    if (key is null)
      throw new RpcException(new Status(StatusCode.InvalidArgument, "journal stream identity is incomplete"));
    return await store.GetStreamStateAsync(key, context.CancellationToken);
  }

  public override async Task<ProtoJournal.JournalIngressStatus> GetIngressStatus(
    ProtoJournal.GetJournalIngressStatusRequest request, ServerCallContext context) =>
    await store.GetIngressStatusAsync(request.MembershipId, context.CancellationToken);

  public override async Task<ProtoJournal.JournalOperationStatus> ConfirmIncomplete(
    ProtoJournal.ConfirmJournalIncompleteRequest request, ServerCallContext context)
  {
    var key = TryKey(request.Stream);
    if (key is null)
      throw new RpcException(new Status(StatusCode.InvalidArgument, "journal stream identity is incomplete"));
    if (string.IsNullOrWhiteSpace(request.OperatorId))
      return new ProtoJournal.JournalOperationStatus
      {
        Success = false,
        Detail = "operator_id is required to confirm incompleteness",
      };
    return await store.ConfirmIncompleteAsync(key, request.OperatorId.Trim(), context.CancellationToken);
  }

  private static JournalStreamKey? TryKey(ProtoJournal.JournalStream? stream)
  {
    if (stream is null ||
        string.IsNullOrWhiteSpace(stream.MembershipId) ||
        string.IsNullOrWhiteSpace(stream.Producer) ||
        string.IsNullOrWhiteSpace(stream.Receiver) ||
        string.IsNullOrWhiteSpace(stream.Partition))
      return null;
    return JournalProto.ToStreamKey(stream);
  }
}
