using Grpc.Core;
using Npgsql;
using VmsJournal;
using VmsSingleton.Link;
using ProtoJournal = Vms.Journal;

namespace VmsSingleton.Reactions;

/// <summary>
/// Producer-side source of the Node's reactions outbox (plan 47g §1, plan 47e §3.3). The
/// reactions database belongs to the Node's VmsSingleton, so this source is served in-process to
/// the Node link rather than over the VmsFs source API. It follows the same barrier, dense
/// sequence and reconcile semantics as the FS source; there is no purge or storage budget here,
/// because reaction history is not volume-managed like clips.
/// </summary>
public sealed class ReactionsOutboundJournalSource(NpgsqlDataSource dataSource)
  : IOutboundJournalSource
{
  public string Producer => ReactionsOutbox.Producer;

  public async Task<ProtoJournal.JournalOperationStatus> InstallBarrierAsync(
    ProtoJournal.InstallJournalBarrierRequest request, DateTime deadline, CancellationToken ct)
  {
    if (string.IsNullOrWhiteSpace(request.MembershipId))
      return new ProtoJournal.JournalOperationStatus
        { Success = false, Detail = "membership_id is required" };
    if (!IsOwnProducer(request.Producer))
      return new ProtoJournal.JournalOperationStatus
        { Success = false, Detail = $"source serves producer '{Producer}'" };
    var membershipId = request.MembershipId.Trim();
    await using var conn = await dataSource.OpenConnectionAsync(ct);
    await using var tx = await conn.BeginTransactionAsync(ct);

    ulong currentSession = 0;
    var currentAllowed = false;
    var hasBarrier = false;
    await using (var find = new NpgsqlCommand("""
      SELECT session_number, allowed FROM outbound_barrier
      WHERE producer = $1 AND membership_id = $2
      FOR UPDATE;
      """, conn, tx))
    {
      find.Parameters.AddWithValue(Producer);
      find.Parameters.AddWithValue(membershipId);
      await using var reader = await find.ExecuteReaderAsync(ct);
      if (await reader.ReadAsync(ct))
      {
        hasBarrier = true;
        currentSession = (ulong)reader.GetInt64(0);
        currentAllowed = reader.GetBoolean(1);
      }
    }

    var decision = JournalBarrierRules.Evaluate(
      currentSession, currentAllowed, hasBarrier, request.SessionNumber, request.Allowed);
    if (decision is JournalBarrierDecision.RejectedStale or JournalBarrierDecision.RejectedReopen)
    {
      await tx.RollbackAsync(ct);
      return new ProtoJournal.JournalOperationStatus
      {
        Success = false,
        Detail = decision == JournalBarrierDecision.RejectedStale
          ? $"barrier session {request.SessionNumber} is older than {currentSession}"
          : $"session {request.SessionNumber} cannot be re-opened after it was disallowed",
      };
    }
    if (decision == JournalBarrierDecision.Applied)
    {
      await using var upsert = new NpgsqlCommand("""
        INSERT INTO outbound_barrier (producer, membership_id, session_number, allowed, updated_at)
        VALUES ($1, $2, $3, $4, now())
        ON CONFLICT (producer, membership_id) DO UPDATE
        SET session_number = EXCLUDED.session_number,
            allowed = EXCLUDED.allowed,
            updated_at = now();
        """, conn, tx);
      upsert.Parameters.AddWithValue(Producer);
      upsert.Parameters.AddWithValue(membershipId);
      upsert.Parameters.AddWithValue((long)request.SessionNumber);
      upsert.Parameters.AddWithValue(request.Allowed);
      await upsert.ExecuteNonQueryAsync(ct);
    }
    await tx.CommitAsync(ct);
    return new ProtoJournal.JournalOperationStatus { Success = true };
  }

  public async Task<ProtoJournal.ListOutboundStreamsResponse> ListStreamsAsync(
    ProtoJournal.ListOutboundStreamsRequest request, DateTime deadline, CancellationToken ct)
  {
    var response = new ProtoJournal.ListOutboundStreamsResponse();
    await using var conn = await dataSource.OpenConnectionAsync(ct);
    await using var cmd = new NpgsqlCommand("""
      SELECT membership_id, producer, receiver, partition, target_parent
      FROM outbound_stream
      WHERE ($1 = '' OR membership_id = $1)
        AND producer = $2
      ORDER BY membership_id, receiver, partition;
      """, conn);
    cmd.Parameters.AddWithValue((request.MembershipId ?? string.Empty).Trim());
    cmd.Parameters.AddWithValue(Producer);
    await using var reader = await cmd.ExecuteReaderAsync(ct);
    while (await reader.ReadAsync(ct))
    {
      response.Streams.Add(new ProtoJournal.JournalStream
      {
        MembershipId = reader.GetString(0),
        Producer = reader.GetString(1),
        Receiver = reader.GetString(2),
        Partition = reader.GetString(3),
        TargetParent = reader.GetString(4),
      });
    }
    return response;
  }

  public async Task<ProtoJournal.OutboundJournalBatch> PullBatchAsync(
    ProtoJournal.PullOutboundBatchRequest request, DateTime deadline, CancellationToken ct)
  {
    var stream = request.Stream ?? new ProtoJournal.JournalStream();
    ValidateStream(stream);
    if (request.DeliverySessionNumber == 0)
      throw Invalid("delivery_session_number is required");

    var maxFacts = JournalLimits.EffectiveMaxFacts(request.MaxFacts);
    var maxBytes = JournalLimits.EffectiveMaxBytes(request.MaxBytes);
    await using var conn = await dataSource.OpenConnectionAsync(ct);
    await using var tx = await conn.BeginTransactionAsync(ct);
    await RequireBarrierAsync(
      conn, tx, stream.Producer, stream.MembershipId, request.DeliverySessionNumber, ct);

    long nextSeq;
    long ackedSeq;
    var recoveryRequired = false;
    var recoveryDetail = string.Empty;
    var hasStream = false;
    await using (var find = new NpgsqlCommand("""
      SELECT next_seq, acked_seq, sent_through, recovery_required, recovery_detail
      FROM outbound_stream
      WHERE membership_id = $1 AND producer = $2 AND receiver = $3 AND partition = $4
      FOR UPDATE;
      """, conn, tx))
    {
      find.Parameters.AddWithValue(stream.MembershipId);
      find.Parameters.AddWithValue(stream.Producer);
      find.Parameters.AddWithValue(stream.Receiver);
      find.Parameters.AddWithValue(stream.Partition);
      await using var reader = await find.ExecuteReaderAsync(ct);
      if (await reader.ReadAsync(ct))
      {
        hasStream = true;
        nextSeq = reader.GetInt64(0);
        ackedSeq = reader.GetInt64(1);
        recoveryRequired = reader.GetBoolean(3);
        recoveryDetail = reader.GetString(4);
      }
      else
      {
        nextSeq = ackedSeq = 0;
      }
    }

    if (!hasStream)
    {
      await tx.CommitAsync(ct);
      return new ProtoJournal.OutboundJournalBatch
      {
        Stream = stream,
        DeliverySessionNumber = request.DeliverySessionNumber,
        FromSeq = request.AfterSeq,
        NextSeq = request.AfterSeq,
        HasMore = false,
      };
    }
    if (recoveryRequired)
      throw Recovery(recoveryDetail);
    if (request.AfterSeq < (ulong)ackedSeq)
    {
      throw await MarkRecoveryAsync(conn, tx, stream,
        $"receiver cursor {request.AfterSeq} is behind acknowledged watermark {ackedSeq}", ct);
    }
    if (request.AfterSeq > (ulong)nextSeq)
    {
      throw await MarkRecoveryAsync(conn, tx, stream,
        $"receiver cursor {request.AfterSeq} is ahead of allocated sequence {nextSeq}", ct);
    }

    var entries = new List<JournalEntry>();
    long bytes = 0;
    var hasMore = false;
    await using (var page = new NpgsqlCommand("""
      SELECT seq, change_uid, fact_kind, fact_uuid, fact_revision, part_index, part_count,
             payload, part_sha256, payload_sha256, total_length, occurred_at,
             source_session_number, assignment_revision, config_generation,
             target_parent, epoch, origin
      FROM outbound_change
      WHERE membership_id = $1 AND producer = $2 AND receiver = $3 AND partition = $4
        AND seq > $5
      ORDER BY seq
      LIMIT $6;
      """, conn, tx))
    {
      page.Parameters.AddWithValue(stream.MembershipId);
      page.Parameters.AddWithValue(stream.Producer);
      page.Parameters.AddWithValue(stream.Receiver);
      page.Parameters.AddWithValue(stream.Partition);
      page.Parameters.AddWithValue((long)request.AfterSeq);
      page.Parameters.AddWithValue(maxFacts + 1);
      await using var reader = await page.ExecuteReaderAsync(ct);
      while (await reader.ReadAsync(ct))
      {
        var payload = reader.GetFieldValue<byte[]>(7);
        var cost = payload.Length + JournalLimits.MaxEntryOverheadBytes;
        if (entries.Count >= maxFacts || (entries.Count > 0 && bytes + cost > maxBytes))
        {
          hasMore = true;
          break;
        }
        entries.Add(new JournalEntry(
          (ulong)reader.GetInt64(0),
          reader.GetGuid(1),
          reader.GetString(2),
          reader.GetGuid(3),
          reader.GetInt64(4),
          payload,
          reader.GetString(8),
          reader.GetString(9),
          (ulong)reader.GetInt64(10),
          (uint)reader.GetInt32(5),
          (uint)reader.GetInt32(6),
          DateTime.SpecifyKind(reader.GetDateTime(11), DateTimeKind.Utc),
          (ulong)reader.GetInt64(12),
          (ulong)reader.GetInt64(13),
          (ulong)reader.GetInt64(14),
          reader.GetString(15),
          reader.GetString(16),
          reader.GetString(17)));
        bytes += cost;
      }
    }

    var nextAfter = entries.Count > 0 ? entries[^1].Seq : request.AfterSeq;
    if (entries.Count > 0)
    {
      await using var sent = new NpgsqlCommand("""
        UPDATE outbound_stream
        SET sent_through = GREATEST(sent_through, $5), updated_at = now()
        WHERE membership_id = $1 AND producer = $2 AND receiver = $3 AND partition = $4;
        """, conn, tx);
      sent.Parameters.AddWithValue(stream.MembershipId);
      sent.Parameters.AddWithValue(stream.Producer);
      sent.Parameters.AddWithValue(stream.Receiver);
      sent.Parameters.AddWithValue(stream.Partition);
      sent.Parameters.AddWithValue((long)nextAfter);
      await sent.ExecuteNonQueryAsync(ct);
    }
    await tx.CommitAsync(ct);

    var batch = new ProtoJournal.OutboundJournalBatch
    {
      Stream = stream,
      DeliverySessionNumber = request.DeliverySessionNumber,
      FromSeq = request.AfterSeq,
      NextSeq = nextAfter,
      HasMore = hasMore,
    };
    foreach (var entry in entries)
      batch.Entries.Add(JournalProto.ToProto(entry));
    return batch;
  }

  public async Task<ProtoJournal.JournalOperationStatus> AckOutboundChangesAsync(
    ProtoJournal.AckOutboundChangesRequest request, DateTime deadline, CancellationToken ct)
  {
    var stream = request.Stream ?? new ProtoJournal.JournalStream();
    if (string.IsNullOrWhiteSpace(stream.MembershipId) ||
        string.IsNullOrWhiteSpace(stream.Producer) ||
        string.IsNullOrWhiteSpace(stream.Receiver) ||
        string.IsNullOrWhiteSpace(stream.Partition))
      return new ProtoJournal.JournalOperationStatus
        { Success = false, Detail = "journal stream identity is incomplete" };
    if (!IsOwnProducer(stream.Producer))
      return new ProtoJournal.JournalOperationStatus
        { Success = false, Detail = $"source serves producer '{Producer}'" };
    if (request.DeliverySessionNumber == 0)
      return new ProtoJournal.JournalOperationStatus
        { Success = false, Detail = "delivery_session_number is required" };

    await using var conn = await dataSource.OpenConnectionAsync(ct);
    await using var tx = await conn.BeginTransactionAsync(ct);
    await RequireBarrierAsync(
      conn, tx, stream.Producer, stream.MembershipId, request.DeliverySessionNumber, ct);

    long nextSeq;
    long ackedSeq;
    long sentThrough;
    var recoveryRequired = false;
    var recoveryDetail = string.Empty;
    await using (var find = new NpgsqlCommand("""
      SELECT next_seq, acked_seq, sent_through, recovery_required, recovery_detail
      FROM outbound_stream
      WHERE membership_id = $1 AND producer = $2 AND receiver = $3 AND partition = $4
      FOR UPDATE;
      """, conn, tx))
    {
      find.Parameters.AddWithValue(stream.MembershipId);
      find.Parameters.AddWithValue(stream.Producer);
      find.Parameters.AddWithValue(stream.Receiver);
      find.Parameters.AddWithValue(stream.Partition);
      await using var reader = await find.ExecuteReaderAsync(ct);
      if (!await reader.ReadAsync(ct))
      {
        await tx.CommitAsync(ct);
        return new ProtoJournal.JournalOperationStatus
          { Success = false, Detail = "unknown outbound stream" };
      }
      nextSeq = reader.GetInt64(0);
      ackedSeq = reader.GetInt64(1);
      sentThrough = reader.GetInt64(2);
      recoveryRequired = reader.GetBoolean(3);
      recoveryDetail = reader.GetString(4);
    }

    if (recoveryRequired)
    {
      await tx.CommitAsync(ct);
      return new ProtoJournal.JournalOperationStatus
      {
        Success = false,
        Detail = $"recovery_required: {recoveryDetail}",
        RecoveryRequired = true,
        Watermark = (ulong)ackedSeq,
      };
    }
    if ((long)request.AckSeq > nextSeq || (long)request.AckSeq > sentThrough)
    {
      if (request.Reconcile)
      {
        var detail = (long)request.AckSeq > nextSeq
          ? $"receiver checkpoint {request.AckSeq} exceeds allocated sequence {nextSeq}"
          : $"receiver checkpoint {request.AckSeq} exceeds sent position {sentThrough}";
        var recovery = await MarkRecoveryAsync(conn, tx, stream, detail, ct);
        return new ProtoJournal.JournalOperationStatus
        {
          Success = false,
          Detail = recovery.Status.Detail,
          RecoveryRequired = true,
          Watermark = (ulong)ackedSeq,
        };
      }
      await tx.RollbackAsync(ct);
      return new ProtoJournal.JournalOperationStatus
      {
        Success = false,
        Detail = $"ack {request.AckSeq} is above sent position {sentThrough}",
        Watermark = (ulong)ackedSeq,
      };
    }
    if (request.Reconcile && (long)request.AckSeq < ackedSeq)
    {
      var recovery = await MarkRecoveryAsync(conn, tx, stream,
        $"receiver cursor {request.AckSeq} is behind acknowledged watermark {ackedSeq}", ct);
      return new ProtoJournal.JournalOperationStatus
      {
        Success = false,
        Detail = recovery.Status.Detail,
        RecoveryRequired = true,
        Watermark = (ulong)ackedSeq,
      };
    }

    if ((long)request.AckSeq > ackedSeq)
    {
      ackedSeq = (long)request.AckSeq;
      await using var update = new NpgsqlCommand("""
        UPDATE outbound_stream
        SET acked_seq = GREATEST(acked_seq, $5), updated_at = now()
        WHERE membership_id = $1 AND producer = $2 AND receiver = $3 AND partition = $4;
        """, conn, tx);
      update.Parameters.AddWithValue(stream.MembershipId);
      update.Parameters.AddWithValue(stream.Producer);
      update.Parameters.AddWithValue(stream.Receiver);
      update.Parameters.AddWithValue(stream.Partition);
      update.Parameters.AddWithValue((long)request.AckSeq);
      await update.ExecuteNonQueryAsync(ct);
    }
    await using (var delete = new NpgsqlCommand("""
      DELETE FROM outbound_change
      WHERE membership_id = $1 AND producer = $2 AND receiver = $3 AND partition = $4
        AND seq <= $5;
      """, conn, tx))
    {
      delete.Parameters.AddWithValue(stream.MembershipId);
      delete.Parameters.AddWithValue(stream.Producer);
      delete.Parameters.AddWithValue(stream.Receiver);
      delete.Parameters.AddWithValue(stream.Partition);
      delete.Parameters.AddWithValue(ackedSeq);
      await delete.ExecuteNonQueryAsync(ct);
    }
    await tx.CommitAsync(ct);
    return new ProtoJournal.JournalOperationStatus { Success = true, Watermark = (ulong)ackedSeq };
  }

  private bool IsOwnProducer(string? requested) =>
    string.IsNullOrWhiteSpace(requested) ||
    string.Equals(requested.Trim(), Producer, StringComparison.Ordinal);

  private void ValidateStream(ProtoJournal.JournalStream stream)
  {
    if (string.IsNullOrWhiteSpace(stream.MembershipId) ||
        string.IsNullOrWhiteSpace(stream.Producer) ||
        string.IsNullOrWhiteSpace(stream.Receiver) ||
        string.IsNullOrWhiteSpace(stream.Partition))
      throw Invalid("journal stream identity is incomplete");
    if (!IsOwnProducer(stream.Producer))
      throw Invalid($"source serves producer '{Producer}'");
  }

  private static async Task RequireBarrierAsync(
    NpgsqlConnection conn, NpgsqlTransaction tx,
    string producer, string membershipId, ulong deliverySession, CancellationToken ct)
  {
    ulong session = 0;
    var allowed = false;
    var hasBarrier = false;
    await using (var find = new NpgsqlCommand("""
      SELECT session_number, allowed FROM outbound_barrier
      WHERE producer = $1 AND membership_id = $2
      FOR UPDATE;
      """, conn, tx))
    {
      find.Parameters.AddWithValue(producer);
      find.Parameters.AddWithValue(membershipId);
      await using var reader = await find.ExecuteReaderAsync(ct);
      if (await reader.ReadAsync(ct))
      {
        hasBarrier = true;
        session = (ulong)reader.GetInt64(0);
        allowed = reader.GetBoolean(1);
      }
    }
    if (!hasBarrier)
      throw new RpcException(new Status(StatusCode.FailedPrecondition,
        "session barrier is not installed for this stream"));
    if (!JournalBarrierRules.IsAllowed(session, allowed, deliverySession))
      throw new RpcException(new Status(StatusCode.FailedPrecondition,
        $"session barrier does not allow delivery session {deliverySession}"));
  }

  private static async Task<RpcException> MarkRecoveryAsync(
    NpgsqlConnection conn, NpgsqlTransaction tx,
    ProtoJournal.JournalStream stream, string detail, CancellationToken ct)
  {
    await using (var update = new NpgsqlCommand("""
      UPDATE outbound_stream
      SET recovery_required = true, recovery_detail = $5, updated_at = now()
      WHERE membership_id = $1 AND producer = $2 AND receiver = $3 AND partition = $4;
      """, conn, tx))
    {
      update.Parameters.AddWithValue(stream.MembershipId);
      update.Parameters.AddWithValue(stream.Producer);
      update.Parameters.AddWithValue(stream.Receiver);
      update.Parameters.AddWithValue(stream.Partition);
      update.Parameters.AddWithValue(detail);
      await update.ExecuteNonQueryAsync(ct);
    }
    await tx.CommitAsync(ct);
    return Recovery(detail);
  }

  private static RpcException Recovery(string detail) =>
    new(new Status(StatusCode.FailedPrecondition, $"recovery_required: {detail}"));

  private static RpcException Invalid(string detail) =>
    new(new Status(StatusCode.InvalidArgument, detail));
}
