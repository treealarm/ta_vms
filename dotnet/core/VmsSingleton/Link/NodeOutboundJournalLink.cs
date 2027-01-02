using Google.Protobuf;
using Grpc.Core;
using Vms.Cfg;
using Vms.Link;
using VmsJournal;
using VmsLog;
using ProtoJournal = Vms.Journal;

namespace VmsSingleton.Link;

/// <summary>Node runtime marker of the link session currently admitted (plan 47g source stamps).</summary>
public interface ILinkSessionLiveRecorder
{
  Task MarkLiveAsync(
    string memberId, string membershipId, ulong sessionNumber, CancellationToken ct);

  Task ClearLiveAsync(
    string memberId, string membershipId, ulong sessionNumber, CancellationToken ct);
}

public sealed class CfgLinkSessionLiveRecorder(CfgService.CfgServiceClient cfg)
  : ILinkSessionLiveRecorder
{
  public async Task MarkLiveAsync(
    string memberId, string membershipId, ulong sessionNumber, CancellationToken ct)
  {
    var response = await cfg.MarkLinkSessionLiveAsync(
      new Vms.Cfg.MarkLinkSessionLiveRequest
      {
        MemberId = memberId,
        MembershipId = membershipId,
        SessionNumber = sessionNumber,
      }, cancellationToken: ct);
    if (!response.Success)
      throw new InvalidOperationException($"marking link session live failed: {response.Message}");
  }

  public async Task ClearLiveAsync(
    string memberId, string membershipId, ulong sessionNumber, CancellationToken ct)
  {
    await cfg.ClearLinkSessionLiveAsync(
      new Vms.Cfg.ClearLinkSessionLiveRequest
      {
        MemberId = memberId,
        MembershipId = membershipId,
        SessionNumber = sessionNumber,
      }, cancellationToken: ct);
  }
}

/// <summary>
/// Node side of the outbound journal exchange (plan 47g §1). After the control session is
/// accepted it installs the producer barrier at the local owner, pages each stream through the
/// owner's API, delivers batches to the SiteLink gateway and returns the durable acknowledgement.
/// Every stream runs independently, so a blocked receiver or a schema error on one stream does not
/// stop the others; nothing here touches the owner's tables.
/// </summary>
public sealed class NodeOutboundJournalLink(
  LinkOptions options,
  IServiceInvokerFactory invokers,
  ILocalServiceResolver localServices,
  TimeProvider time,
  ILogger<NodeOutboundJournalLink> logger,
  IOutboundJournalSource? reactionsSource = null)
{
  public async Task RunAsync(
    LinkControl.LinkControlClient siteClient,
    LinkMember self,
    string authorityId,
    LinkSession session,
    CancellationToken ct)
  {
    string fsAppId;
    try
    {
      fsAppId = localServices.ResolveAppId(LinkRoutes.ServiceKindFs);
    }
    catch (Exception ex)
    {
      logger.LogWarning(ex, "Outbound journal: local fs service is not resolved");
      return;
    }

    var fsSource = new GrpcOutboundJournalSource(
      new ProtoJournal.OutboundJournalSource.OutboundJournalSourceClient(invokers.Get(fsAppId)),
      fsAppId);
    var candidates = new List<IOutboundJournalSource> { fsSource };
    if (reactionsSource is not null)
      candidates.Add(reactionsSource);

    using var sessionCts = CancellationTokenSource.CreateLinkedTokenSource(ct, session.Token);
    var token = sessionCts.Token;

    // The producer barrier must be confirmed before any batch is pulled; a stale session can
    // never pull or acknowledge afterwards. The FS source is required; the reactions source is
    // served by this process and failing its barrier must not stop clip outbox delivery.
    var sources = new List<IOutboundJournalSource>();
    foreach (var source in candidates)
    {
      if (await InstallProducerBarrierAsync(source, self, session, allowed: true, token))
      {
        sources.Add(source);
      }
      else if (ReferenceEquals(source, fsSource))
      {
        return;
      }
      else
      {
        logger.LogWarning(
          "Outbound journal: producer barrier for '{Producer}' on '{ServerId}' was not installed; its streams stay local",
          source.Producer, self.ServerId);
      }
    }
    if (sources.Count == 0)
      return;

    try
    {
      var streams = new Dictionary<string, Task>(StringComparer.Ordinal);
      using var deliveryGate = new SemaphoreSlim(Math.Max(1, options.OutboundMaxInFlight));
      var attempt = 0;
      while (!token.IsCancellationRequested && session.IsOpen)
      {
        var listed = new List<(IOutboundJournalSource Source, ProtoJournal.JournalStream Stream)>();
        var anyListed = false;
        foreach (var source in sources)
        {
          try
          {
            var response = await source.ListStreamsAsync(
              new ProtoJournal.ListOutboundStreamsRequest { MembershipId = self.MembershipId },
              deadline: LinkCallHelper.ComputeDeadline((DateTime?)null, options, time),
              token);
            anyListed = true;
            foreach (var stream in response.Streams)
              listed.Add((source, stream));
          }
          catch (OperationCanceledException) when (token.IsCancellationRequested)
          {
            anyListed = false;
            break;
          }
          catch (Exception ex)
          {
            logger.LogWarning(ex,
              "Outbound journal: listing streams of '{Producer}' on '{ServerId}' failed",
              source.Producer, self.ServerId);
          }
        }
        if (token.IsCancellationRequested)
          break;
        if (!anyListed)
        {
          attempt++;
          logger.LogWarning(
            "Outbound journal: listing streams on '{ServerId}' failed", self.ServerId);
          try
          {
            await Task.Delay(
              JournalBackoff.Next(attempt, options.ReconnectMin, options.ReconnectMax, null),
              time, token);
          }
          catch (OperationCanceledException)
          {
            break;
          }
          continue;
        }
        attempt = 0;

        foreach (var (source, stream) in listed)
        {
          var key = $"{stream.MembershipId}\n{stream.Producer}\n{stream.Receiver}\n{stream.Partition}";
          if (streams.ContainsKey(key))
            continue;
          var copy = stream.Clone();
          streams[key] = Task.Run(() => RunStreamAsync(
            siteClient, source, self, authorityId, session, copy, fsAppId, deliveryGate, token), token);
        }

        try
        {
          await Task.Delay(options.OutboundPollInterval, time, token);
        }
        catch (OperationCanceledException)
        {
          break;
        }
      }

      await AwaitStreamsAsync(streams.Values);
    }
    finally
    {
      foreach (var source in sources)
      {
        await InstallProducerBarrierAsync(
          source, self, session, allowed: false, CancellationToken.None);
      }
    }
  }

  private async Task<bool> InstallProducerBarrierAsync(
    IOutboundJournalSource source,
    LinkMember self, LinkSession session, bool allowed, CancellationToken ct)
  {
    var attempt = 0;
    while (!ct.IsCancellationRequested)
    {
      try
      {
        var result = await source.InstallBarrierAsync(
          new ProtoJournal.InstallJournalBarrierRequest
          {
            MembershipId = self.MembershipId,
            Producer = source.Producer,
            SessionNumber = session.SessionNumber,
            Allowed = allowed,
          },
          deadline: allowed
            ? LinkCallHelper.ComputeDeadline((DateTime?)null, options, time)
            : time.GetUtcNow().UtcDateTime + TimeSpan.FromSeconds(2),
          ct);
        if (result.Success)
          return true;
        if (result.Detail.Contains("older", StringComparison.OrdinalIgnoreCase))
          return false;
        logger.LogWarning(
          "Outbound journal producer barrier {Membership}/{Session} refused: {Detail}",
          self.MembershipId, session.SessionNumber, result.Detail);
      }
      catch (OperationCanceledException) when (ct.IsCancellationRequested || session.IsClosed)
      {
        return false;
      }
      catch (Exception ex)
      {
        if (!allowed)
          return false;
        logger.LogWarning(ex,
          "Outbound journal producer barrier install on '{ServerId}' failed", self.ServerId);
      }
      if (!allowed)
        return false;
      attempt++;
      try
      {
        await Task.Delay(
          JournalBackoff.Next(attempt, TimeSpan.FromMilliseconds(100), TimeSpan.FromSeconds(2), null),
          time, ct);
      }
      catch (OperationCanceledException)
      {
        return false;
      }
    }
    return false;
  }

  private async Task RunStreamAsync(
    LinkControl.LinkControlClient siteClient,
    IOutboundJournalSource source,
    LinkMember self, string authorityId, LinkSession session, ProtoJournal.JournalStream stream,
    string fsAppId, SemaphoreSlim deliveryGate, CancellationToken ct)
  {
    var streamRef = new LinkOutboundStreamRef
    {
      MembershipId = stream.MembershipId,
      Producer = stream.Producer,
      Receiver = stream.Receiver,
      Partition = stream.Partition,
    };
    var headers = LinkInvocation.BuildCrossContourMetadata(
      null, self.ServerId, session.SessionId);
    var identifier = $"{stream.Receiver}/{stream.Partition}";
    ulong checkpoint = 0;
    var attempt = 0;

    while (!ct.IsCancellationRequested && session.IsOpen)
    {
      try
      {
        var deadline = LinkCallHelper.ComputeDeadline((DateTime?)null, options, time);
        using var stateBudget = LinkCallBudget.Create(deadline, time, ct);
        var state = await siteClient.GetOutboundStreamStateAsync(
          new LinkOutboundStreamStateRequest { Stream = streamRef },
          headers, deadline, stateBudget.Token);
        if (state.SchemaError)
        {
          logger.LogWarning(
            "Outbound journal stream {Stream} on '{ServerId}' stopped by a schema error: {Detail}",
            identifier, self.ServerId, state.SchemaErrorDetail);
          return;
        }
        if (state.RecoveryRequired)
        {
          logger.LogWarning(
            "Outbound journal stream {Stream} on '{ServerId}' requires recovery: {Detail}",
            identifier, self.ServerId, state.RecoveryDetail);
          return;
        }
        if (!state.BarrierAllowed || state.BarrierSession != session.SessionNumber)
        {
          attempt++;
          await DelayAsync(attempt, ct);
          continue;
        }

        checkpoint = state.CheckpointSeq;
        var reconciled = await source.AckOutboundChangesAsync(
          new ProtoJournal.AckOutboundChangesRequest
          {
            Stream = stream,
            DeliverySessionNumber = session.SessionNumber,
            AckSeq = checkpoint,
            Reconcile = true,
          },
          LinkCallHelper.ComputeDeadline((DateTime?)null, options, time), ct);
        if (!reconciled.Success)
        {
          if (reconciled.RecoveryRequired ||
              reconciled.Detail.Contains("recovery_required", StringComparison.OrdinalIgnoreCase))
          {
            logger.LogWarning(
              "Outbound journal stream {Stream} on '{ServerId}' requires recovery: {Detail}",
              identifier, self.ServerId, reconciled.Detail);
            return;
          }
          attempt++;
          await DelayAsync(attempt, ct);
          continue;
        }

        // Inner delivery loop until the stream is empty or has more data. Every batch takes one
        // slot of the session's in-flight packet budget; streams take turns and heartbeats use the
        // separate control stream, so a slow export cannot starve control traffic.
        while (!ct.IsCancellationRequested && session.IsOpen)
        {
          await deliveryGate.WaitAsync(ct);
          try
          {
          var pull = await source.PullBatchAsync(
            new ProtoJournal.PullOutboundBatchRequest
            {
              Stream = stream,
              DeliverySessionNumber = session.SessionNumber,
              AfterSeq = checkpoint,
              MaxFacts = JournalLimits.MaxBatchFacts,
              MaxBytes = JournalLimits.MaxBatchBytes,
            },
            LinkCallHelper.ComputeDeadline((DateTime?)null, options, time), ct);
          if (pull.Entries.Count == 0)
            break;

          pull.DeliverySessionNumber = session.SessionNumber;
          var deliverDeadline = LinkCallHelper.ComputeDeadline((DateTime?)null, options, time);
          using var deliverBudget = LinkCallBudget.Create(deliverDeadline, time, ct);
          var response = await siteClient.DeliverOutboundBatchAsync(
            new LinkOutboundBatchRequest { Batch = ByteString.CopyFrom(pull.ToByteArray()) },
            headers, deliverDeadline, deliverBudget.Token);
          var ack = ProtoJournal.OutboundJournalAck.Parser.ParseFrom(response.Ack);
          if (ack.SchemaError)
          {
            logger.LogWarning(
              "Outbound journal stream {Stream} on '{ServerId}' stopped by a schema error: {Detail}",
              identifier, self.ServerId, ack.Detail);
            return;
          }
          if (ack.Quarantined)
          {
            logger.LogWarning(
              "Outbound journal stream {Stream} on '{ServerId}' quarantined a batch: {Detail}",
              identifier, self.ServerId, ack.Detail);
            return;
          }

          var acked = await source.AckOutboundChangesAsync(
            new ProtoJournal.AckOutboundChangesRequest
            {
              Stream = stream,
              DeliverySessionNumber = session.SessionNumber,
              AckSeq = ack.AckSeq,
            },
            LinkCallHelper.ComputeDeadline((DateTime?)null, options, time), ct);
          if (!acked.Success)
          {
            if (acked.RecoveryRequired ||
                acked.Detail.Contains("recovery_required", StringComparison.OrdinalIgnoreCase))
            {
              logger.LogWarning(
                "Outbound journal stream {Stream} on '{ServerId}' requires recovery: {Detail}",
                identifier, self.ServerId, acked.Detail);
              return;
            }
            logger.LogWarning(
              "Outbound journal ack for {Stream} on '{ServerId}' failed: {Detail}",
              identifier, self.ServerId, acked.Detail);
          }
          var previous = checkpoint;
          checkpoint = ack.AckSeq;
          if (ack.Gap || (previous == checkpoint && !pull.HasMore))
            break;
          if (!pull.HasMore && checkpoint == previous)
            break;
          if (!pull.HasMore)
            break;
          }
          finally
          {
            deliveryGate.Release();
          }
        }

        attempt = 0;
        await Task.Delay(options.OutboundPollInterval, time, ct);
      }
      catch (OperationCanceledException) when (ct.IsCancellationRequested || session.IsClosed)
      {
        return;
      }
      catch (RpcException ex)
      {
        if (ex.StatusCode == StatusCode.Cancelled && (ct.IsCancellationRequested || session.IsClosed))
          return;
        if (ex.Status.Detail.Contains("recovery_required", StringComparison.OrdinalIgnoreCase))
        {
          logger.LogWarning(
            "Outbound journal stream {Stream} on '{ServerId}' requires recovery: {Detail}",
            identifier, self.ServerId, ex.Status.Detail);
          return;
        }
        attempt++;
        logger.LogWarning(
          "Outbound journal stream {Stream} on '{ServerId}' failed ({Code}): {Detail}",
          identifier, self.ServerId, ex.StatusCode, ex.Status.Detail);
        await DelayAsync(attempt, ct);
      }
      catch (Exception ex)
      {
        attempt++;
        logger.LogWarning(ex,
          "Outbound journal stream {Stream} on '{ServerId}' failed", identifier, self.ServerId);
        await DelayAsync(attempt, ct);
      }
    }
  }

  private async Task DelayAsync(int attempt, CancellationToken ct)
  {
    try
    {
      await Task.Delay(
        JournalBackoff.Next(attempt, TimeSpan.FromMilliseconds(100), TimeSpan.FromSeconds(5), null),
        time, ct);
    }
    catch (OperationCanceledException)
    {
    }
  }

  private static async Task AwaitStreamsAsync(IEnumerable<Task> tasks)
  {
    try
    {
      await Task.WhenAll(tasks);
    }
    catch (Exception)
    {
      // Stream failures are logged where they happen; the session keeps its control stream.
    }
  }
}
