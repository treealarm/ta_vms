using ProtoJournal = Vms.Journal;

namespace VmsSingleton.Link;

/// <summary>
/// One local producer source the Node link pages through (plan 47g §1). VmsFs serves the FS
/// outbox over its gRPC source API; the Node's own reactions outbox is served in-process from
/// the reactions database, since that database belongs to this process, not to the transport.
/// </summary>
public interface IOutboundJournalSource
{
  string Producer { get; }

  Task<ProtoJournal.JournalOperationStatus> InstallBarrierAsync(
    ProtoJournal.InstallJournalBarrierRequest request, DateTime deadline, CancellationToken ct);

  Task<ProtoJournal.ListOutboundStreamsResponse> ListStreamsAsync(
    ProtoJournal.ListOutboundStreamsRequest request, DateTime deadline, CancellationToken ct);

  Task<ProtoJournal.OutboundJournalBatch> PullBatchAsync(
    ProtoJournal.PullOutboundBatchRequest request, DateTime deadline, CancellationToken ct);

  Task<ProtoJournal.JournalOperationStatus> AckOutboundChangesAsync(
    ProtoJournal.AckOutboundChangesRequest request, DateTime deadline, CancellationToken ct);
}

/// <summary>The gRPC source served by VmsFs, adapted to the link's source interface.</summary>
internal sealed class GrpcOutboundJournalSource(
  ProtoJournal.OutboundJournalSource.OutboundJournalSourceClient client,
  string producer) : IOutboundJournalSource
{
  public string Producer => producer;

  public Task<ProtoJournal.JournalOperationStatus> InstallBarrierAsync(
    ProtoJournal.InstallJournalBarrierRequest request, DateTime deadline, CancellationToken ct) =>
    client.InstallBarrierAsync(request, deadline: deadline, cancellationToken: ct).ResponseAsync;

  public Task<ProtoJournal.ListOutboundStreamsResponse> ListStreamsAsync(
    ProtoJournal.ListOutboundStreamsRequest request, DateTime deadline, CancellationToken ct) =>
    client.ListStreamsAsync(request, deadline: deadline, cancellationToken: ct).ResponseAsync;

  public Task<ProtoJournal.OutboundJournalBatch> PullBatchAsync(
    ProtoJournal.PullOutboundBatchRequest request, DateTime deadline, CancellationToken ct) =>
    client.PullBatchAsync(request, deadline: deadline, cancellationToken: ct).ResponseAsync;

  public Task<ProtoJournal.JournalOperationStatus> AckOutboundChangesAsync(
    ProtoJournal.AckOutboundChangesRequest request, DateTime deadline, CancellationToken ct) =>
    client.AckOutboundChangesAsync(request, deadline: deadline, cancellationToken: ct).ResponseAsync;
}
