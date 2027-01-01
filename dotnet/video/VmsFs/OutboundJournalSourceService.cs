using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using Npgsql;
using VmsJournal;
using ProtoJournal = Vms.Journal;

namespace VmsFs;

/// <summary>
/// Producer-side owner API of the outbound journal (plan 47g §1). NodeLink pages the immutable
/// outbox through this service and returns the receiver's acknowledgements; it never reads the
/// fs database directly. A pull advances the sent high-water mark, an acknowledgement releases only
/// the contiguous confirmed prefix after the receiver fixed it durably.
/// </summary>
public sealed class OutboundJournalSourceService(
  NpgsqlDataSource dataSource,
  string ownProducer,
  LocalDiskFailureSignal? failureSignal = null) : ProtoJournal.OutboundJournalSource.OutboundJournalSourceBase
{
  private string EffectiveProducer(string? requested) =>
    string.IsNullOrWhiteSpace(requested) ? ownProducer : requested.Trim();

  /// <summary>
  /// Runs journal reads through the local fault boundary: a PostgreSQL disk-full error is
  /// signalled outside the volume and surfaces as Unavailable so the transport neither advances
  /// its cursor nor acknowledges anything.
  /// </summary>
  private static RpcException LocalFailure(Exception ex) =>
    new(new Status(StatusCode.Unavailable, $"local_disk_failure: {ex.Message}"));

  private async Task ReconcileAfterFailureAsync(CancellationToken ct)
  {
    if (failureSignal is null || !failureSignal.IsActive)
      return;
    try
    {
      await using var conn = await dataSource.OpenConnectionAsync(ct);
      await using var cmd = new NpgsqlCommand("""
        SELECT (SELECT count(*) FROM outbound_stream),
               (SELECT COALESCE(sum(used_bytes), 0) FROM outbound_storage_budget),
               (SELECT count(*) FROM outbound_change);
        """, conn);
      await using var reader = await cmd.ExecuteReaderAsync(ct);
      if (await reader.ReadAsync(ct))
        failureSignal.MarkReconciled();
    }
    catch (OperationCanceledException) when (ct.IsCancellationRequested)
    {
      throw;
    }
    catch (Exception)
    {
      // Still failing: keep the local fault active and signalled.
    }
  }

  private async Task<T> GuardAsync<T>(string operation, Func<Task<T>> body)
  {
    await ReconcileAfterFailureAsync(CancellationToken.None);
    try
    {
      return await body();
    }
    catch (RpcException)
    {
      throw;
    }
    catch (OperationCanceledException)
    {
      throw;
    }
    catch (Exception ex) when (failureSignal is not null && failureSignal.Report(ex, operation))
    {
      throw LocalFailure(ex);
    }
  }

  public override async Task<ProtoJournal.ListOutboundStreamsResponse> ListStreams(
    ProtoJournal.ListOutboundStreamsRequest request, ServerCallContext context)
  {
    var response = new ProtoJournal.ListOutboundStreamsResponse();
    await using var conn = await dataSource.OpenConnectionAsync(context.CancellationToken);
    await using var cmd = new NpgsqlCommand("""
      SELECT membership_id, producer, receiver, partition, target_parent
      FROM outbound_stream
      WHERE ($1 = '' OR membership_id = $1)
        AND producer = $2
      ORDER BY membership_id, receiver, partition;
      """, conn);
    cmd.Parameters.AddWithValue((request.MembershipId ?? string.Empty).Trim());
    cmd.Parameters.AddWithValue(ownProducer);
    await using var reader = await cmd.ExecuteReaderAsync(context.CancellationToken);
    while (await reader.ReadAsync(context.CancellationToken))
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

  public override Task<ProtoJournal.JournalOperationStatus> InstallBarrier(
    ProtoJournal.InstallJournalBarrierRequest request, ServerCallContext context) =>
    GuardAsync("install_barrier", () => InstallBarrierCore(request, context));

  private async Task<ProtoJournal.JournalOperationStatus> InstallBarrierCore(
    ProtoJournal.InstallJournalBarrierRequest request, ServerCallContext context)
  {
    if (string.IsNullOrWhiteSpace(request.MembershipId))
      return new ProtoJournal.JournalOperationStatus { Success = false, Detail = "membership_id is required" };
    var producer = EffectiveProducer(request.Producer);
    var ct = context.CancellationToken;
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
      find.Parameters.AddWithValue(producer);
      find.Parameters.AddWithValue(request.MembershipId.Trim());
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
      upsert.Parameters.AddWithValue(producer);
      upsert.Parameters.AddWithValue(request.MembershipId.Trim());
      upsert.Parameters.AddWithValue((long)request.SessionNumber);
      upsert.Parameters.AddWithValue(request.Allowed);
      await upsert.ExecuteNonQueryAsync(ct);
    }
    // A new membership session opens addressing at the producer and freezes every earlier epoch
    // in the same transaction; its unconfirmed tail stays local for 47h reconciliation.
    if (request.Allowed)
      await OutboundJournal.ApplyAddressingAsync(
        conn, tx, producer, null, request.MembershipId.Trim(),
        "link_session_membership", ct);
    await tx.CommitAsync(ct);
    return new ProtoJournal.JournalOperationStatus { Success = true };
  }

  public override Task<ProtoJournal.OutboundJournalBatch> PullBatch(
    ProtoJournal.PullOutboundBatchRequest request, ServerCallContext context) =>
    GuardAsync("pull_batch", () => PullBatchCore(request, context));

  private async Task<ProtoJournal.OutboundJournalBatch> PullBatchCore(
    ProtoJournal.PullOutboundBatchRequest request, ServerCallContext context)
  {
    var stream = request.Stream ?? new ProtoJournal.JournalStream();
    if (string.IsNullOrWhiteSpace(stream.MembershipId) || string.IsNullOrWhiteSpace(stream.Producer) ||
        string.IsNullOrWhiteSpace(stream.Receiver) || string.IsNullOrWhiteSpace(stream.Partition))
      throw Invalid("journal stream identity is incomplete");
    if (request.DeliverySessionNumber == 0)
      throw Invalid("delivery_session_number is required");

    var maxFacts = JournalLimits.EffectiveMaxFacts(request.MaxFacts);
    var maxBytes = JournalLimits.EffectiveMaxBytes(request.MaxBytes);
    var ct = context.CancellationToken;
    await using var conn = await dataSource.OpenConnectionAsync(ct);
    await using var tx = await conn.BeginTransactionAsync(ct);

    await RequireBarrierAsync(conn, tx, stream.Producer, stream.MembershipId,
      request.DeliverySessionNumber, ct);

    long nextSeq;
    long ackedSeq;
    long sentThrough;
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
        sentThrough = reader.GetInt64(2);
        recoveryRequired = reader.GetBoolean(3);
        recoveryDetail = reader.GetString(4);
      }
      else
      {
        nextSeq = ackedSeq = sentThrough = 0;
      }
    }

    if (!hasStream)
    {
      await tx.CommitAsync(ct);
      var empty = new ProtoJournal.OutboundJournalBatch
      {
        Stream = stream,
        DeliverySessionNumber = request.DeliverySessionNumber,
        FromSeq = request.AfterSeq,
        NextSeq = request.AfterSeq,
        HasMore = false,
      };
      return empty;
    }

    if (recoveryRequired)
      throw Recovery(recoveryDetail);

    if (request.AfterSeq < (ulong)ackedSeq)
    {
      throw await MarkRecoveryAsync(conn, tx, stream, request.AfterSeq,
        $"receiver cursor {request.AfterSeq} is behind acknowledged watermark {ackedSeq}", ct);
    }
    if (request.AfterSeq > (ulong)nextSeq)
    {
      throw await MarkRecoveryAsync(conn, tx, stream, request.AfterSeq,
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
        if (entries.Count == 0 && cost > maxBytes)
        {
          // Never leave an untransmissible head: one entry is returned even when the caller asked
          // for a smaller byte budget; stored parts keep it under the batch ceiling.
          hasMore = false;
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

  public override Task<ProtoJournal.JournalOperationStatus> AckOutboundChanges(
    ProtoJournal.AckOutboundChangesRequest request, ServerCallContext context) =>
    GuardAsync("ack_changes", () => AckOutboundChangesCore(request, context));

  private async Task<ProtoJournal.JournalOperationStatus> AckOutboundChangesCore(
    ProtoJournal.AckOutboundChangesRequest request, ServerCallContext context)
  {
    var stream = request.Stream ?? new ProtoJournal.JournalStream();
    if (string.IsNullOrWhiteSpace(stream.MembershipId) || string.IsNullOrWhiteSpace(stream.Producer) ||
        string.IsNullOrWhiteSpace(stream.Receiver) || string.IsNullOrWhiteSpace(stream.Partition))
      return new ProtoJournal.JournalOperationStatus
        { Success = false, Detail = "journal stream identity is incomplete" };
    if (request.DeliverySessionNumber == 0)
      return new ProtoJournal.JournalOperationStatus
        { Success = false, Detail = "delivery_session_number is required" };

    var ct = context.CancellationToken;
    await using var conn = await dataSource.OpenConnectionAsync(ct);
    await using var tx = await conn.BeginTransactionAsync(ct);
    await RequireBarrierAsync(conn, tx, stream.Producer, stream.MembershipId,
      request.DeliverySessionNumber, ct);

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
      if (request.Reconcile && ((long)request.AckSeq > nextSeq || (long)request.AckSeq > sentThrough))
      {
        var detail = (long)request.AckSeq > nextSeq
          ? $"receiver checkpoint {request.AckSeq} exceeds allocated sequence {nextSeq}"
          : $"receiver checkpoint {request.AckSeq} exceeds sent position {sentThrough}";
        var recovery = await MarkRecoveryAsync(
          conn, tx, stream, request.AckSeq, detail, ct);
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
      var recovery = await MarkRecoveryAsync(
        conn, tx, stream, request.AckSeq,
        $"receiver cursor {request.AckSeq} is behind acknowledged watermark {ackedSeq}", ct);
      return new ProtoJournal.JournalOperationStatus
      {
        Success = false,
        Detail = recovery.Status.Detail,
        RecoveryRequired = true,
        Watermark = (ulong)ackedSeq,
      };
    }

    if (request.Reconcile)
    {
      await ResolvePendingPurgesAsync(conn, tx, stream, (long)request.AckSeq, sentThrough, ct);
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

  public override async Task<ProtoJournal.JournalSourceStatus> GetSourceStatus(
    ProtoJournal.GetJournalSourceStatusRequest request, ServerCallContext context)
  {
    var ct = context.CancellationToken;
    var response = new ProtoJournal.JournalSourceStatus();
    await using var conn = await dataSource.OpenConnectionAsync(ct);
    await using var cmd = new NpgsqlCommand("""
      SELECT s.membership_id, s.producer, s.receiver, s.partition, s.target_parent,
             s.next_seq, s.acked_seq, s.sent_through,
             (SELECT count(*) FROM outbound_change c
               WHERE c.membership_id = s.membership_id AND c.producer = s.producer
                 AND c.receiver = s.receiver AND c.partition = s.partition) AS pending,
             COALESCE(b.session_number, 0), COALESCE(b.allowed, false),
             s.recovery_required, s.recovery_detail,
             EXISTS (SELECT 1 FROM outbound_addressing_barrier f
                     WHERE f.producer = s.producer AND f.membership_id = s.membership_id),
             COALESCE((SELECT f.reason FROM outbound_addressing_barrier f
                       WHERE f.producer = s.producer AND f.membership_id = s.membership_id), ''),
             r.receiver_cursor, r.acked_seq, r.next_seq, r.gap_from, r.gap_to,
             r.reason, r.owner_rows, r.backup_rows, r.hint, r.created_at,
             COALESCE(l.active, false), COALESCE(l.first_local_change, 0),
             COALESCE(l.last_local_change, 0), COALESCE(l.loss_count, 0),
             COALESCE(l.reason, ''), l.first_at, l.last_at, COALESCE(l.gap_seq, 0)
      FROM outbound_stream s
      LEFT JOIN outbound_barrier b
        ON b.producer = s.producer AND b.membership_id = s.membership_id
      LEFT JOIN outbound_recovery_report r
        ON r.membership_id = s.membership_id AND r.producer = s.producer
       AND r.receiver = s.receiver AND r.partition = s.partition
      LEFT JOIN outbound_stream_loss l
        ON l.membership_id = s.membership_id AND l.producer = s.producer
       AND l.receiver = s.receiver AND l.partition = s.partition
      WHERE ($1 = '' OR s.membership_id = $1)
        AND s.producer = $2
      ORDER BY s.membership_id, s.receiver, s.partition;
      """, conn);
    cmd.Parameters.AddWithValue((request.MembershipId ?? string.Empty).Trim());
    cmd.Parameters.AddWithValue(ownProducer);
    {
    await using var reader = await cmd.ExecuteReaderAsync(ct);
    while (await reader.ReadAsync(ct))
    {
      var status = new ProtoJournal.JournalSourceStreamStatus
      {
        Stream = new ProtoJournal.JournalStream
        {
          MembershipId = reader.GetString(0),
          Producer = reader.GetString(1),
          Receiver = reader.GetString(2),
          Partition = reader.GetString(3),
          TargetParent = reader.GetString(4),
        },
        NextSeq = (ulong)reader.GetInt64(5),
        AckedSeq = (ulong)reader.GetInt64(6),
        SentThrough = (ulong)reader.GetInt64(7),
        PendingCount = (ulong)reader.GetInt64(8),
        BarrierSession = (ulong)reader.GetInt64(9),
        BarrierAllowed = reader.GetBoolean(10),
        RecoveryRequired = reader.GetBoolean(11),
        RecoveryDetail = reader.GetString(12),
        AddressingFrozen = reader.GetBoolean(13),
        AddressingDetail = reader.GetString(14),
      };
      if (!reader.IsDBNull(15))
      {
        status.Recovery = new ProtoJournal.JournalRecoveryReport
        {
          Stream = status.Stream.Clone(),
          Found = true,
          ReceiverCursor = (ulong)reader.GetInt64(15),
          AckedSeq = (ulong)reader.GetInt64(16),
          NextSeq = (ulong)reader.GetInt64(17),
          GapFrom = (ulong)reader.GetInt64(18),
          GapTo = (ulong)reader.GetInt64(19),
          Reason = reader.GetString(20),
          OwnerRows = (ulong)reader.GetInt64(21),
          BackupRows = (ulong)reader.GetInt64(22),
          Hint = reader.GetString(23),
          CreatedAt = Timestamp.FromDateTime(
            DateTime.SpecifyKind(reader.GetDateTime(24), DateTimeKind.Utc)),
        };
      }
      var loss = new ProtoJournal.JournalStreamLoss
      {
        Active = reader.GetBoolean(25),
        FirstLocalChange = (ulong)reader.GetInt64(26),
        LastLocalChange = (ulong)reader.GetInt64(27),
        Count = (ulong)reader.GetInt64(28),
        Reason = reader.GetString(29),
        GapSeq = (ulong)reader.GetInt64(32),
      };
      if (!reader.IsDBNull(30))
        loss.FirstAt = Timestamp.FromDateTime(
          DateTime.SpecifyKind(reader.GetDateTime(30), DateTimeKind.Utc));
      if (!reader.IsDBNull(31))
        loss.LastAt = Timestamp.FromDateTime(
          DateTime.SpecifyKind(reader.GetDateTime(31), DateTimeKind.Utc));
      status.Loss = loss;
      response.Streams.Add(status);
    }
    }
    await using (var budget = new NpgsqlCommand(
      "SELECT used_bytes, limit_bytes FROM outbound_storage_budget WHERE id = 1;", conn))
    await using (var budgetReader = await budget.ExecuteReaderAsync(ct))
    {
      if (await budgetReader.ReadAsync(ct))
      {
        var used = budgetReader.GetInt64(0);
        var limit = budgetReader.GetInt64(1);
        var status = OutboundStorageStatus.From(used, limit);
        response.StorageUsedBytes = (ulong)used;
        response.StorageLimitBytes = (ulong)limit;
        response.StorageWarning = status.Warning;
        response.StorageExhausted = status.Exhausted;
      }
    }
    return response;
  }

  public override async Task<ProtoJournal.JournalRecoveryReport> GetRecoveryReport(
    ProtoJournal.GetJournalRecoveryReportRequest request, ServerCallContext context)
  {
    var stream = request.Stream ?? new ProtoJournal.JournalStream();
    var report = new ProtoJournal.JournalRecoveryReport { Stream = stream, Found = false };
    if (string.IsNullOrWhiteSpace(stream.MembershipId) ||
        string.IsNullOrWhiteSpace(stream.Producer) ||
        string.IsNullOrWhiteSpace(stream.Receiver) ||
        string.IsNullOrWhiteSpace(stream.Partition))
      return report;
    await using var conn = await dataSource.OpenConnectionAsync(context.CancellationToken);
    await using var cmd = new NpgsqlCommand("""
      SELECT receiver_cursor, acked_seq, next_seq, gap_from, gap_to,
             reason, owner_rows, backup_rows, hint, created_at
      FROM outbound_recovery_report
      WHERE membership_id = $1 AND producer = $2 AND receiver = $3 AND partition = $4;
      """, conn);
    cmd.Parameters.AddWithValue(stream.MembershipId);
    cmd.Parameters.AddWithValue(stream.Producer);
    cmd.Parameters.AddWithValue(stream.Receiver);
    cmd.Parameters.AddWithValue(stream.Partition);
    await using var reader = await cmd.ExecuteReaderAsync(context.CancellationToken);
    if (!await reader.ReadAsync(context.CancellationToken))
      return report;
    report.Found = true;
    report.ReceiverCursor = (ulong)reader.GetInt64(0);
    report.AckedSeq = (ulong)reader.GetInt64(1);
    report.NextSeq = (ulong)reader.GetInt64(2);
    report.GapFrom = (ulong)reader.GetInt64(3);
    report.GapTo = (ulong)reader.GetInt64(4);
    report.Reason = reader.GetString(5);
    report.OwnerRows = (ulong)reader.GetInt64(6);
    report.BackupRows = (ulong)reader.GetInt64(7);
    report.Hint = reader.GetString(8);
    report.CreatedAt = Timestamp.FromDateTime(
      DateTime.SpecifyKind(reader.GetDateTime(9), DateTimeKind.Utc));
    return report;
  }

  private async Task ResolvePendingPurgesAsync(
    NpgsqlConnection conn, NpgsqlTransaction tx,
    ProtoJournal.JournalStream stream, long receiverCheckpoint, long sentThrough, CancellationToken ct)
  {
    var rows = new List<(long Seq, string Kind, Guid FactUuid, long Revision, string Result)>();
    await using (var find = new NpgsqlCommand("""
      SELECT seq, fact_kind, fact_uuid, fact_revision, purge_result
      FROM outbound_change
      WHERE membership_id = $1 AND producer = $2 AND receiver = $3 AND partition = $4
        AND purge_requested
      ORDER BY seq;
      """, conn, tx))
    {
      find.Parameters.AddWithValue(stream.MembershipId);
      find.Parameters.AddWithValue(stream.Producer);
      find.Parameters.AddWithValue(stream.Receiver);
      find.Parameters.AddWithValue(stream.Partition);
      await using var reader = await find.ExecuteReaderAsync(ct);
      while (await reader.ReadAsync(ct))
        rows.Add((reader.GetInt64(0), reader.GetString(1), reader.GetGuid(2),
          reader.GetInt64(3), reader.GetString(4)));
    }

    foreach (var row in rows)
    {
      // Accepted positions keep their bytes (the receiver already holds them); rows the receiver
      // confirmed it does not have become content-free delete markers at the same position.
      if (row.Seq <= receiverCheckpoint || row.Seq > sentThrough)
        continue;
      var tombstoneKind = row.Kind switch
      {
        JournalFactKinds.RetentionEpisode => JournalFactKinds.RetentionTombstone,
        JournalFactKinds.SourceOutage => JournalFactKinds.SourceOutageTombstone,
        _ => null,
      };
      if (tombstoneKind is null)
        continue;
      var payload = JournalSnapshots.SerializeTombstone(
        new JournalTombstoneSnapshot(row.Kind, row.FactUuid.ToString("D"),
          string.IsNullOrEmpty(row.Result) ? "purged" : row.Result));
      var hash = JournalSha256.Hex(payload);
      await using var replace = new NpgsqlCommand("""
        UPDATE outbound_change
        SET fact_kind = $6,
            fact_revision = $7,
            part_index = 0,
            part_count = 1,
            payload = $8,
            part_sha256 = $9,
            payload_sha256 = $9,
            total_length = $10,
            purge_requested = false,
            purge_result = ''
        WHERE membership_id = $1 AND producer = $2 AND receiver = $3 AND partition = $4
          AND seq = $5;
        """, conn, tx);
      replace.Parameters.AddWithValue(stream.MembershipId);
      replace.Parameters.AddWithValue(stream.Producer);
      replace.Parameters.AddWithValue(stream.Receiver);
      replace.Parameters.AddWithValue(stream.Partition);
      replace.Parameters.AddWithValue(row.Seq);
      replace.Parameters.AddWithValue(tombstoneKind);
      replace.Parameters.AddWithValue(row.Revision);
      replace.Parameters.AddWithValue(NpgsqlTypes.NpgsqlDbType.Bytea, payload);
      replace.Parameters.AddWithValue(hash);
      replace.Parameters.AddWithValue((long)payload.Length);
      await replace.ExecuteNonQueryAsync(ct);
    }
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

    string? frozenReason = null;
    await using (var frozen = new NpgsqlCommand("""
      SELECT reason FROM outbound_addressing_barrier
      WHERE producer = $1 AND membership_id = $2;
      """, conn, tx))
    {
      frozen.Parameters.AddWithValue(producer);
      frozen.Parameters.AddWithValue(membershipId);
      frozenReason = await frozen.ExecuteScalarAsync(ct) as string;
    }
    if (frozenReason is not null)
      throw new RpcException(new Status(StatusCode.FailedPrecondition,
        $"addressing barrier freezes membership '{membershipId}': {frozenReason}"));
  }

  private static async Task<RpcException> MarkRecoveryAsync(
    NpgsqlConnection conn, NpgsqlTransaction tx,
    ProtoJournal.JournalStream stream, ulong receiverCursor, string detail, CancellationToken ct)
  {
    long nextSeq = 0;
    long ackedSeq = 0;
    long sentThrough = 0;
    await using (var find = new NpgsqlCommand("""
      SELECT next_seq, acked_seq, sent_through FROM outbound_stream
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
        nextSeq = reader.GetInt64(0);
        ackedSeq = reader.GetInt64(1);
        sentThrough = reader.GetInt64(2);
      }
    }

    long gapFrom;
    long gapTo;
    if ((long)receiverCursor < ackedSeq)
    {
      gapFrom = (long)receiverCursor + 1;
      gapTo = ackedSeq;
    }
    else if ((long)receiverCursor > nextSeq)
    {
      gapFrom = nextSeq + 1;
      gapTo = (long)receiverCursor;
    }
    else if ((long)receiverCursor > sentThrough)
    {
      gapFrom = sentThrough + 1;
      gapTo = (long)receiverCursor;
    }
    else
    {
      gapFrom = 1;
      gapTo = 0;
    }

    long ownerRows = 0;
    long backupRows = 0;
    if (gapFrom <= gapTo)
    {
      await using (var owner = new NpgsqlCommand("""
        SELECT count(*) FROM outbound_change
        WHERE membership_id = $1 AND producer = $2 AND receiver = $3 AND partition = $4
          AND seq BETWEEN $5 AND $6;
        """, conn, tx))
      {
        owner.Parameters.AddWithValue(stream.MembershipId);
        owner.Parameters.AddWithValue(stream.Producer);
        owner.Parameters.AddWithValue(stream.Receiver);
        owner.Parameters.AddWithValue(stream.Partition);
        owner.Parameters.AddWithValue(gapFrom);
        owner.Parameters.AddWithValue(gapTo);
        ownerRows = Convert.ToInt64(await owner.ExecuteScalarAsync(ct) ?? 0L);
      }
      await using (var backup = new NpgsqlCommand("""
        SELECT count(DISTINCT (row_data->>'seq')::bigint)
        FROM node_backup_journal
        WHERE table_name = 'outbound_change' AND op = 'I'
          AND row_data->>'membership_id' = $1
          AND row_data->>'producer' = $2
          AND row_data->>'receiver' = $3
          AND row_data->>'partition' = $4
          AND (row_data->>'seq')::bigint BETWEEN $5 AND $6;
        """, conn, tx))
      {
        backup.Parameters.AddWithValue(stream.MembershipId);
        backup.Parameters.AddWithValue(stream.Producer);
        backup.Parameters.AddWithValue(stream.Receiver);
        backup.Parameters.AddWithValue(stream.Partition);
        backup.Parameters.AddWithValue(gapFrom);
        backup.Parameters.AddWithValue(gapTo);
        backupRows = Convert.ToInt64(await backup.ExecuteScalarAsync(ct) ?? 0L);
      }
    }
    var expected = gapFrom <= gapTo ? gapTo - gapFrom + 1 : 0;
    var hint = expected > 0 && ownerRows >= expected
      ? "owner_journal_candidates_found"
      : expected > 0 && backupRows >= expected
        ? "backup_journal_candidates_found"
        : ownerRows > 0 || backupRows > 0
          ? "partial_candidates_found"
          : "manual_reconciliation_required";

    await using (var mark = new NpgsqlCommand("""
      UPDATE outbound_stream
      SET recovery_required = true, recovery_detail = $5, updated_at = now()
      WHERE membership_id = $1 AND producer = $2 AND receiver = $3 AND partition = $4;
      """, conn, tx))
    {
      mark.Parameters.AddWithValue(stream.MembershipId);
      mark.Parameters.AddWithValue(stream.Producer);
      mark.Parameters.AddWithValue(stream.Receiver);
      mark.Parameters.AddWithValue(stream.Partition);
      mark.Parameters.AddWithValue(detail);
      await mark.ExecuteNonQueryAsync(ct);
    }
    await using (var report = new NpgsqlCommand("""
      INSERT INTO outbound_recovery_report
        (membership_id, producer, receiver, partition, receiver_cursor, acked_seq, next_seq,
         gap_from, gap_to, reason, owner_rows, backup_rows, hint, created_at)
      VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11, $12, $13, now())
      ON CONFLICT (membership_id, producer, receiver, partition) DO UPDATE
      SET receiver_cursor = EXCLUDED.receiver_cursor,
          acked_seq = EXCLUDED.acked_seq,
          next_seq = EXCLUDED.next_seq,
          gap_from = EXCLUDED.gap_from,
          gap_to = EXCLUDED.gap_to,
          reason = EXCLUDED.reason,
          owner_rows = EXCLUDED.owner_rows,
          backup_rows = EXCLUDED.backup_rows,
          hint = EXCLUDED.hint,
          created_at = now();
      """, conn, tx))
    {
      report.Parameters.AddWithValue(stream.MembershipId);
      report.Parameters.AddWithValue(stream.Producer);
      report.Parameters.AddWithValue(stream.Receiver);
      report.Parameters.AddWithValue(stream.Partition);
      report.Parameters.AddWithValue((long)receiverCursor);
      report.Parameters.AddWithValue(ackedSeq);
      report.Parameters.AddWithValue(nextSeq);
      report.Parameters.AddWithValue(gapFrom);
      report.Parameters.AddWithValue(gapTo);
      report.Parameters.AddWithValue(detail);
      report.Parameters.AddWithValue(ownerRows);
      report.Parameters.AddWithValue(backupRows);
      report.Parameters.AddWithValue(hint);
      await report.ExecuteNonQueryAsync(ct);
    }
    await tx.CommitAsync(ct);
    return new RpcException(new Status(StatusCode.FailedPrecondition,
      $"recovery_required: {detail}; gap {gapFrom}..{gapTo}, owner rows {ownerRows}, backup rows {backupRows}, {hint}"));
  }

  private static RpcException Recovery(string detail) =>
    new(new Status(StatusCode.FailedPrecondition, $"recovery_required: {detail}"));

  private static RpcException Invalid(string detail) =>
    new(new Status(StatusCode.InvalidArgument, detail));
}
