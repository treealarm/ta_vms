using Npgsql;
using NpgsqlTypes;
using VmsJournal;

namespace VmsMap.Journal;

public sealed record BarrierInstallResult(bool Success, string Detail);

public sealed record InboxIngestResult(JournalAck Ack, string? Rejection = null);

public sealed record PendingFact(
  string Origin, string FactKind, Guid FactUuid, long FactRevision,
  string MembershipId, string Producer, string Receiver, string Partition);

/// <summary>
/// Raw-SQL repository for the Site's receiving inbox: the transaction that fixes a batch and its
/// contiguous checkpoint, the membership session barrier and the inbox diagnostics. Complex
/// locking/upsert SQL is isolated here; projections use EF Core.
/// </summary>
public sealed class OutboundInboxStore(NpgsqlDataSource dataSource)
{
  public async Task<BarrierInstallResult> InstallBarrierAsync(
    string membershipId, ulong sessionNumber, bool allowed, CancellationToken ct)
  {
    if (string.IsNullOrWhiteSpace(membershipId))
      return new BarrierInstallResult(false, "membership_id is required");
    await using var conn = await dataSource.OpenConnectionAsync(ct);
    await using var tx = await conn.BeginTransactionAsync(ct);

    ulong currentSession = 0;
    var currentAllowed = false;
    var hasBarrier = false;
    await using (var find = new NpgsqlCommand("""
      SELECT session_number, allowed FROM outbound_barrier
      WHERE membership_id = $1
      FOR UPDATE;
      """, conn, tx))
    {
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
      currentSession, currentAllowed, hasBarrier, sessionNumber, allowed);
    if (decision is JournalBarrierDecision.RejectedStale or JournalBarrierDecision.RejectedReopen)
    {
      await tx.RollbackAsync(ct);
      return new BarrierInstallResult(false, decision == JournalBarrierDecision.RejectedStale
        ? $"barrier session {sessionNumber} is older than {currentSession}"
        : $"session {sessionNumber} cannot be re-opened after it was disallowed");
    }
    if (decision == JournalBarrierDecision.Applied)
    {
      await using var upsert = new NpgsqlCommand("""
        INSERT INTO outbound_barrier (membership_id, session_number, allowed, updated_at)
        VALUES ($1, $2, $3, now())
        ON CONFLICT (membership_id) DO UPDATE
        SET session_number = EXCLUDED.session_number,
            allowed = EXCLUDED.allowed,
            updated_at = now();
        """, conn, tx);
      upsert.Parameters.AddWithValue(membershipId);
      upsert.Parameters.AddWithValue((long)sessionNumber);
      upsert.Parameters.AddWithValue(allowed);
      await upsert.ExecuteNonQueryAsync(ct);
    }
    await tx.CommitAsync(ct);
    return new BarrierInstallResult(true, "");
  }

  public async Task MarkSchemaErrorAsync(JournalStreamKey stream, string detail, CancellationToken ct)
  {
    await using var conn = await dataSource.OpenConnectionAsync(ct);
    await using var command = new NpgsqlCommand("""
      INSERT INTO outbound_stream_inbox
        (membership_id, producer, receiver, partition, schema_error, schema_error_detail)
      VALUES ($1, $2, $3, $4, true, $5)
      ON CONFLICT (membership_id, producer, receiver, partition) DO UPDATE
      SET schema_error = true,
          schema_error_detail = EXCLUDED.schema_error_detail,
          updated_at = now();
      """, conn);
    command.Parameters.AddWithValue(stream.MembershipId);
    command.Parameters.AddWithValue(stream.Producer);
    command.Parameters.AddWithValue(stream.Receiver);
    command.Parameters.AddWithValue(stream.Partition);
    command.Parameters.AddWithValue(detail ?? string.Empty);
    await command.ExecuteNonQueryAsync(ct);
  }

  private enum EntryChange
  {
    New,
    Duplicate,
    Quarantine,
  }

  public async Task<InboxIngestResult> DeliverAsync(JournalBatch batch, CancellationToken ct)
  {
    var stream = batch.Stream;
    await using var conn = await dataSource.OpenConnectionAsync(ct);
    await using var tx = await conn.BeginTransactionAsync(ct);

    // The envelope is compared with the barrier under the same locks that write the inbox: an old
    // session number cannot reopen a stream.
    ulong barrierSession = 0;
    var barrierAllowed = false;
    var hasBarrier = false;
    await using (var barrier = new NpgsqlCommand("""
      SELECT session_number, allowed FROM outbound_barrier
      WHERE membership_id = $1
      FOR UPDATE;
      """, conn, tx))
    {
      barrier.Parameters.AddWithValue(stream.MembershipId);
      await using var reader = await barrier.ExecuteReaderAsync(ct);
      if (await reader.ReadAsync(ct))
      {
        hasBarrier = true;
        barrierSession = (ulong)reader.GetInt64(0);
        barrierAllowed = reader.GetBoolean(1);
      }
    }
    if (!hasBarrier)
    {
      await tx.CommitAsync(ct);
      return new InboxIngestResult(
        new JournalAck(stream, 0, 1), "session barrier is not installed for this membership");
    }
    if (!JournalBarrierRules.IsAllowed(barrierSession, barrierAllowed, batch.DeliverySessionNumber))
    {
      await tx.CommitAsync(ct);
      return new InboxIngestResult(
        new JournalAck(stream, 0, 1),
        $"session barrier does not allow delivery session {batch.DeliverySessionNumber}");
    }

    await using (var ensure = new NpgsqlCommand("""
      INSERT INTO outbound_stream_inbox (membership_id, producer, receiver, partition)
      VALUES ($1, $2, $3, $4)
      ON CONFLICT (membership_id, producer, receiver, partition) DO NOTHING;
      """, conn, tx))
    {
      ensure.Parameters.AddWithValue(stream.MembershipId);
      ensure.Parameters.AddWithValue(stream.Producer);
      ensure.Parameters.AddWithValue(stream.Receiver);
      ensure.Parameters.AddWithValue(stream.Partition);
      await ensure.ExecuteNonQueryAsync(ct);
    }

    long checkpoint;
    var schemaError = false;
    var schemaDetail = string.Empty;
    var recoveryRequired = false;
    var recoveryDetail = string.Empty;
    await using (var state = new NpgsqlCommand("""
      SELECT checkpoint_seq, schema_error, schema_error_detail, recovery_required, recovery_detail
      FROM outbound_stream_inbox
      WHERE membership_id = $1 AND producer = $2 AND receiver = $3 AND partition = $4
      FOR UPDATE;
      """, conn, tx))
    {
      state.Parameters.AddWithValue(stream.MembershipId);
      state.Parameters.AddWithValue(stream.Producer);
      state.Parameters.AddWithValue(stream.Receiver);
      state.Parameters.AddWithValue(stream.Partition);
      await using var reader = await state.ExecuteReaderAsync(ct);
      await reader.ReadAsync(ct);
      checkpoint = reader.GetInt64(0);
      schemaError = reader.GetBoolean(1);
      schemaDetail = reader.GetString(2);
      recoveryRequired = reader.GetBoolean(3);
      recoveryDetail = reader.GetString(4);
    }

    if (schemaError)
    {
      await tx.CommitAsync(ct);
      return new InboxIngestResult(new JournalAck(
        stream, (ulong)checkpoint, (ulong)(checkpoint + 1),
        SchemaError: true, Detail: schemaDetail));
    }
    if (recoveryRequired)
    {
      await tx.CommitAsync(ct);
      return new InboxIngestResult(
        new JournalAck(stream, (ulong)checkpoint, (ulong)(checkpoint + 1),
          RecoveryRequired: true, RecoveryDetail: recoveryDetail),
        $"recovery_required: {recoveryDetail}");
    }

    var advanced = checkpoint;
    var expected = (ulong)checkpoint + 1;
    var gap = false;
    var quarantined = false;
    var detail = string.Empty;

    foreach (var entry in batch.Entries)
    {
      if (entry.Seq < expected)
      {
        var duplicate = await CompareAcceptedPositionAsync(conn, tx, stream, entry, ct);
        if (duplicate == PositionMatch.Missing)
        {
          quarantined = true;
          detail = $"accepted position {entry.Seq} is missing from the inbox";
          await RecordQuarantineAsync(conn, tx, stream, entry, "missing_position", detail, ct);
          break;
        }
        if (duplicate == PositionMatch.Different)
        {
          quarantined = true;
          detail = $"content substitution at accepted position {entry.Seq}";
          await RecordQuarantineAsync(conn, tx, stream, entry, "content_substitution", detail, ct);
          break;
        }
        continue;
      }
      if (entry.Seq > expected)
      {
        gap = true;
        detail = $"gap: expected position {expected}, received {entry.Seq}";
        break;
      }

      var change = await ApplyEntryAsync(conn, tx, stream, entry, batch.DeliverySessionNumber, ct);
      if (change == EntryChange.Quarantine)
      {
        quarantined = true;
        detail = $"content substitution for fact {entry.FactKind} {entry.FactUuid:D} revision {entry.FactRevision}";
        await RecordQuarantineAsync(conn, tx, stream, entry, "content_substitution", detail, ct);
        break;
      }

      await InsertInboxRowAsync(conn, tx, stream, entry, batch.DeliverySessionNumber, ct);
      advanced = (long)entry.Seq;
      expected = entry.Seq + 1;
    }

    if (advanced != checkpoint)
    {
      await using var advance = new NpgsqlCommand("""
        UPDATE outbound_stream_inbox
        SET checkpoint_seq = $5, updated_at = now()
        WHERE membership_id = $1 AND producer = $2 AND receiver = $3 AND partition = $4;
        """, conn, tx);
      advance.Parameters.AddWithValue(stream.MembershipId);
      advance.Parameters.AddWithValue(stream.Producer);
      advance.Parameters.AddWithValue(stream.Receiver);
      advance.Parameters.AddWithValue(stream.Partition);
      advance.Parameters.AddWithValue(advanced);
      await advance.ExecuteNonQueryAsync(ct);
    }
    await tx.CommitAsync(ct);

    return new InboxIngestResult(new JournalAck(
      stream, (ulong)advanced, expected, gap, quarantined, detail));
  }

  private enum PositionMatch
  {
    Same,
    Different,
    Missing,
  }

  private static async Task<PositionMatch> CompareAcceptedPositionAsync(
    NpgsqlConnection conn, NpgsqlTransaction tx,
    JournalStreamKey stream, JournalEntry entry, CancellationToken ct)
  {
    await using var cmd = new NpgsqlCommand("""
      SELECT change_uid, part_sha256, payload_sha256, fact_kind, fact_uuid, fact_revision,
             part_index, part_count
      FROM outbound_inbox
      WHERE membership_id = $1 AND producer = $2 AND receiver = $3 AND partition = $4
        AND seq = $5;
      """, conn, tx);
    cmd.Parameters.AddWithValue(stream.MembershipId);
    cmd.Parameters.AddWithValue(stream.Producer);
    cmd.Parameters.AddWithValue(stream.Receiver);
    cmd.Parameters.AddWithValue(stream.Partition);
    cmd.Parameters.AddWithValue((long)entry.Seq);
    await using var reader = await cmd.ExecuteReaderAsync(ct);
    if (!await reader.ReadAsync(ct))
      return PositionMatch.Missing;
    var same = reader.GetGuid(0) == entry.ChangeUid &&
               string.Equals(reader.GetString(1), entry.PartSha256, StringComparison.Ordinal) &&
               string.Equals(reader.GetString(2), entry.PayloadSha256, StringComparison.Ordinal) &&
               string.Equals(reader.GetString(3), entry.FactKind, StringComparison.Ordinal) &&
               reader.GetGuid(4) == entry.FactUuid &&
               reader.GetInt64(5) == entry.FactRevision &&
               reader.GetInt32(6) == (int)entry.PartIndex &&
               reader.GetInt32(7) == (int)entry.PartCount;
    return same ? PositionMatch.Same : PositionMatch.Different;
  }

  private static async Task RecordQuarantineAsync(
    NpgsqlConnection conn, NpgsqlTransaction tx,
    JournalStreamKey stream, JournalEntry entry, string reason, string detail, CancellationToken ct)
  {
    await using var cmd = new NpgsqlCommand("""
      INSERT INTO outbound_quarantine
        (membership_id, producer, receiver, partition, seq, change_uid, fact_kind, fact_uuid,
         reason, detail)
      VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10);
      """, conn, tx);
    cmd.Parameters.AddWithValue(stream.MembershipId);
    cmd.Parameters.AddWithValue(stream.Producer);
    cmd.Parameters.AddWithValue(stream.Receiver);
    cmd.Parameters.AddWithValue(stream.Partition);
    cmd.Parameters.AddWithValue((long)entry.Seq);
    cmd.Parameters.AddWithValue(entry.ChangeUid);
    cmd.Parameters.AddWithValue(entry.FactKind);
    cmd.Parameters.AddWithValue(entry.FactUuid);
    cmd.Parameters.AddWithValue(reason);
    cmd.Parameters.AddWithValue(detail);
    await cmd.ExecuteNonQueryAsync(ct);
  }

  private static async Task RecordIncompleteAsync(
    NpgsqlConnection conn, NpgsqlTransaction tx,
    JournalStreamKey stream, JournalEntry entry, JournalGapSnapshot gap, CancellationToken ct)
  {
    await using var cmd = new NpgsqlCommand("""
      INSERT INTO outbound_incomplete
        (origin, gap_uuid, membership_id, producer, receiver, partition, gap_seq,
         first_local_change, last_local_change, loss_count, reason, first_at, last_at)
      VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11, $12, $13)
      ON CONFLICT (origin, gap_uuid) DO NOTHING;
      """, conn, tx);
    cmd.Parameters.AddWithValue(entry.Origin);
    cmd.Parameters.AddWithValue(entry.FactUuid);
    cmd.Parameters.AddWithValue(stream.MembershipId);
    cmd.Parameters.AddWithValue(stream.Producer);
    cmd.Parameters.AddWithValue(stream.Receiver);
    cmd.Parameters.AddWithValue(stream.Partition);
    cmd.Parameters.AddWithValue((long)entry.Seq);
    cmd.Parameters.AddWithValue(gap.FirstLocalChange);
    cmd.Parameters.AddWithValue(gap.LastLocalChange);
    cmd.Parameters.AddWithValue(gap.Count);
    cmd.Parameters.AddWithValue(gap.Reason);
    cmd.Parameters.AddWithValue(JournalSnapshots.NormalizeUtc(gap.FirstAtUtc));
    cmd.Parameters.AddWithValue(JournalSnapshots.NormalizeUtc(gap.LastAtUtc));
    await cmd.ExecuteNonQueryAsync(ct);
  }

  private static async Task InsertInboxRowAsync(
    NpgsqlConnection conn, NpgsqlTransaction tx,
    JournalStreamKey stream, JournalEntry entry, ulong deliverySession, CancellationToken ct)
  {
    await using var cmd = new NpgsqlCommand("""
      INSERT INTO outbound_inbox
        (membership_id, producer, receiver, partition, seq, change_uid,
         fact_kind, fact_uuid, fact_revision, part_index, part_count,
         payload, part_sha256, payload_sha256, total_length, occurred_at,
         source_session_number, delivery_session_number, assignment_revision,
         config_generation, target_parent, epoch, origin)
      VALUES
        ($1, $2, $3, $4, $5, $6,
         $7, $8, $9, $10, $11,
         $12, $13, $14, $15, $16,
         $17, $18, $19,
         $20, $21, $22, $23);
      """, conn, tx);
    cmd.Parameters.AddWithValue(stream.MembershipId);
    cmd.Parameters.AddWithValue(stream.Producer);
    cmd.Parameters.AddWithValue(stream.Receiver);
    cmd.Parameters.AddWithValue(stream.Partition);
    cmd.Parameters.AddWithValue((long)entry.Seq);
    cmd.Parameters.AddWithValue(entry.ChangeUid);
    cmd.Parameters.AddWithValue(entry.FactKind);
    cmd.Parameters.AddWithValue(entry.FactUuid);
    cmd.Parameters.AddWithValue(entry.FactRevision);
    cmd.Parameters.AddWithValue((int)entry.PartIndex);
    cmd.Parameters.AddWithValue((int)entry.PartCount);
    cmd.Parameters.AddWithValue(NpgsqlDbType.Bytea, entry.Payload);
    cmd.Parameters.AddWithValue(entry.PartSha256);
    cmd.Parameters.AddWithValue(entry.PayloadSha256);
    cmd.Parameters.AddWithValue((long)entry.TotalLength);
    cmd.Parameters.AddWithValue(entry.OccurredAtUtc);
    cmd.Parameters.AddWithValue((long)entry.SourceSessionNumber);
    cmd.Parameters.AddWithValue((long)deliverySession);
    cmd.Parameters.AddWithValue((long)entry.AssignmentRevision);
    cmd.Parameters.AddWithValue((long)entry.ConfigGeneration);
    cmd.Parameters.AddWithValue(entry.TargetParent);
    cmd.Parameters.AddWithValue(entry.Epoch);
    cmd.Parameters.AddWithValue(entry.Origin);
    await cmd.ExecuteNonQueryAsync(ct);
  }

  private static async Task<EntryChange> ApplyEntryAsync(
    NpgsqlConnection conn, NpgsqlTransaction tx,
    JournalStreamKey stream, JournalEntry entry, ulong deliverySession, CancellationToken ct)
  {
    if (string.Equals(entry.FactKind, JournalFactKinds.JournalGap, StringComparison.Ordinal))
    {
      if (entry.PartCount != 1)
        throw new InvalidDataException("journal gap marker must be a single entry");
      var gap = JournalSnapshots.DeserializeGap(entry.Payload);
      if (!string.Equals(gap.MembershipId, stream.MembershipId, StringComparison.Ordinal) ||
          !string.Equals(gap.Producer, stream.Producer, StringComparison.Ordinal) ||
          !string.Equals(gap.Receiver, stream.Receiver, StringComparison.Ordinal) ||
          !string.Equals(gap.Partition, stream.Partition, StringComparison.Ordinal))
        throw new InvalidDataException("gap snapshot stream identity does not match the envelope");
      await RecordIncompleteAsync(conn, tx, stream, entry, gap, ct);
      return EntryChange.New;
    }
    if (entry.PartCount == 1)
    {
      var existing = await ExistingAcceptedHashAsync(conn, tx, entry, ct);
      if (existing is not null)
      {
        return string.Equals(existing, entry.PayloadSha256, StringComparison.Ordinal)
          ? EntryChange.Duplicate
          : EntryChange.Quarantine;
      }
      await InsertAcceptedFactAsync(
        conn, tx, entry, entry.Payload, entry.PayloadSha256,
        (long)entry.Seq, (long)entry.Seq, stream, deliverySession, ct);
      return EntryChange.New;
    }

    var existingFact = await ExistingAcceptedHashAsync(conn, tx, entry, ct);
    if (existingFact is not null)
    {
      var same = string.Equals(existingFact, entry.PayloadSha256, StringComparison.Ordinal);
      return same ? EntryChange.Duplicate : EntryChange.Quarantine;
    }

    var partMatch = await ExistingPartMatchAsync(conn, tx, entry, ct);
    if (partMatch == PartState.Different)
      return EntryChange.Quarantine;
    if (partMatch == PartState.Same)
      return EntryChange.Duplicate;

    var consistent = await PartsAreConsistentAsync(conn, tx, entry, ct);
    if (!consistent)
      return EntryChange.Quarantine;

    await using (var insertPart = new NpgsqlCommand("""
      INSERT INTO outbound_fact_part
        (origin, fact_kind, fact_uuid, fact_revision, part_index, part_count,
         payload, part_sha256, payload_sha256, total_length, first_seq, occurred_at,
         source_session_number, delivery_session_number, assignment_revision,
         config_generation, membership_id, producer, receiver, partition)
      VALUES
        ($1, $2, $3, $4, $5, $6,
         $7, $8, $9, $10, $11, $12,
         $13, $14, $15,
         $16, $17, $18, $19, $20);
      """, conn, tx))
    {
      insertPart.Parameters.AddWithValue(entry.Origin);
      insertPart.Parameters.AddWithValue(entry.FactKind);
      insertPart.Parameters.AddWithValue(entry.FactUuid);
      insertPart.Parameters.AddWithValue(entry.FactRevision);
      insertPart.Parameters.AddWithValue((int)entry.PartIndex);
      insertPart.Parameters.AddWithValue((int)entry.PartCount);
      insertPart.Parameters.AddWithValue(NpgsqlDbType.Bytea, entry.Payload);
      insertPart.Parameters.AddWithValue(entry.PartSha256);
      insertPart.Parameters.AddWithValue(entry.PayloadSha256);
      insertPart.Parameters.AddWithValue((long)entry.TotalLength);
      insertPart.Parameters.AddWithValue((long)entry.Seq);
      insertPart.Parameters.AddWithValue(entry.OccurredAtUtc);
      insertPart.Parameters.AddWithValue((long)entry.SourceSessionNumber);
      insertPart.Parameters.AddWithValue((long)deliverySession);
      insertPart.Parameters.AddWithValue((long)entry.AssignmentRevision);
      insertPart.Parameters.AddWithValue((long)entry.ConfigGeneration);
      insertPart.Parameters.AddWithValue(stream.MembershipId);
      insertPart.Parameters.AddWithValue(stream.Producer);
      insertPart.Parameters.AddWithValue(stream.Receiver);
      insertPart.Parameters.AddWithValue(stream.Partition);
      await insertPart.ExecuteNonQueryAsync(ct);
    }

    var parts = new List<(int Index, long Seq, byte[] Payload, string PartSha)>();
    await using (var readParts = new NpgsqlCommand("""
      SELECT part_index, first_seq, payload, part_sha256
      FROM outbound_fact_part
      WHERE origin = $1 AND fact_kind = $2 AND fact_uuid = $3 AND fact_revision = $4
      ORDER BY part_index;
      """, conn, tx))
    {
      readParts.Parameters.AddWithValue(entry.Origin);
      readParts.Parameters.AddWithValue(entry.FactKind);
      readParts.Parameters.AddWithValue(entry.FactUuid);
      readParts.Parameters.AddWithValue(entry.FactRevision);
      await using var reader = await readParts.ExecuteReaderAsync(ct);
      while (await reader.ReadAsync(ct))
        parts.Add((reader.GetInt32(0), reader.GetInt64(1),
          reader.GetFieldValue<byte[]>(2), reader.GetString(3)));
    }
    if (parts.Count < (int)entry.PartCount)
      return EntryChange.New;

    var total = new byte[checked((int)entry.TotalLength)];
    var offset = 0;
    foreach (var part in parts)
    {
      if (part.Index < 0 || part.Index >= (int)entry.PartCount ||
          !string.Equals(JournalSha256.Hex(part.Payload), part.PartSha, StringComparison.Ordinal))
        return EntryChange.Quarantine;
      if (part.Payload.Length > total.Length - offset)
        return EntryChange.Quarantine;
      part.Payload.CopyTo(total, offset);
      offset += part.Payload.Length;
    }
    if (offset != total.Length ||
        !string.Equals(JournalSha256.Hex(total), entry.PayloadSha256, StringComparison.Ordinal))
      return EntryChange.Quarantine;

    JournalSnapshots.ValidateFact(entry.FactKind, entry.FactUuid, entry.FactRevision, total);
    var firstSeq = parts.Min(p => p.Seq);
    await InsertAcceptedFactAsync(
      conn, tx, entry, total, entry.PayloadSha256, firstSeq, (long)entry.Seq, stream, deliverySession, ct);
    return EntryChange.New;
  }

  private enum PartState
  {
    Missing,
    Same,
    Different,
  }

  private static async Task<PartState> ExistingPartMatchAsync(
    NpgsqlConnection conn, NpgsqlTransaction tx, JournalEntry entry, CancellationToken ct)
  {
    await using var cmd = new NpgsqlCommand("""
      SELECT part_sha256, payload_sha256, total_length, part_count
      FROM outbound_fact_part
      WHERE origin = $1 AND fact_kind = $2 AND fact_uuid = $3 AND fact_revision = $4
        AND part_index = $5;
      """, conn, tx);
    cmd.Parameters.AddWithValue(entry.Origin);
    cmd.Parameters.AddWithValue(entry.FactKind);
    cmd.Parameters.AddWithValue(entry.FactUuid);
    cmd.Parameters.AddWithValue(entry.FactRevision);
    cmd.Parameters.AddWithValue((int)entry.PartIndex);
    await using var reader = await cmd.ExecuteReaderAsync(ct);
    if (!await reader.ReadAsync(ct))
      return PartState.Missing;
    var same = string.Equals(reader.GetString(0), entry.PartSha256, StringComparison.Ordinal) &&
               string.Equals(reader.GetString(1), entry.PayloadSha256, StringComparison.Ordinal) &&
               reader.GetInt64(2) == (long)entry.TotalLength &&
               reader.GetInt32(3) == (int)entry.PartCount;
    return same ? PartState.Same : PartState.Different;
  }

  private static async Task<bool> PartsAreConsistentAsync(
    NpgsqlConnection conn, NpgsqlTransaction tx, JournalEntry entry, CancellationToken ct)
  {
    await using var cmd = new NpgsqlCommand("""
      SELECT payload_sha256, total_length, part_count
      FROM outbound_fact_part
      WHERE origin = $1 AND fact_kind = $2 AND fact_uuid = $3 AND fact_revision = $4
      LIMIT 1;
      """, conn, tx);
    cmd.Parameters.AddWithValue(entry.Origin);
    cmd.Parameters.AddWithValue(entry.FactKind);
    cmd.Parameters.AddWithValue(entry.FactUuid);
    cmd.Parameters.AddWithValue(entry.FactRevision);
    await using var reader = await cmd.ExecuteReaderAsync(ct);
    if (!await reader.ReadAsync(ct))
      return true;
    return string.Equals(reader.GetString(0), entry.PayloadSha256, StringComparison.Ordinal) &&
           reader.GetInt64(1) == (long)entry.TotalLength &&
           reader.GetInt32(2) == (int)entry.PartCount;
  }

  private static async Task<string?> ExistingAcceptedHashAsync(
    NpgsqlConnection conn, NpgsqlTransaction tx, JournalEntry entry, CancellationToken ct)
  {
    await using var cmd = new NpgsqlCommand("""
      SELECT payload_sha256 FROM accepted_fact
      WHERE origin = $1 AND fact_kind = $2 AND fact_uuid = $3 AND fact_revision = $4;
      """, conn, tx);
    cmd.Parameters.AddWithValue(entry.Origin);
    cmd.Parameters.AddWithValue(entry.FactKind);
    cmd.Parameters.AddWithValue(entry.FactUuid);
    cmd.Parameters.AddWithValue(entry.FactRevision);
    var value = await cmd.ExecuteScalarAsync(ct);
    return value as string;
  }

  private static async Task InsertAcceptedFactAsync(
    NpgsqlConnection conn, NpgsqlTransaction tx,
    JournalEntry entry, byte[] payload, string payloadHash, long firstSeq, long lastSeq,
    JournalStreamKey stream, ulong deliverySession, CancellationToken ct)
  {
    await using var cmd = new NpgsqlCommand("""
      INSERT INTO accepted_fact
        (origin, fact_kind, fact_uuid, fact_revision, payload, payload_sha256,
         first_seq, last_seq, stream_membership_id, stream_producer, stream_receiver,
         stream_partition, occurred_at, source_session_number, delivery_session_number,
         assignment_revision, config_generation)
      VALUES
        ($1, $2, $3, $4, $5, $6,
         $7, $8, $9, $10, $11,
         $12, $13, $14, $15,
         $16, $17)
      ON CONFLICT (origin, fact_kind, fact_uuid, fact_revision) DO NOTHING;
      """, conn, tx);
    cmd.Parameters.AddWithValue(entry.Origin);
    cmd.Parameters.AddWithValue(entry.FactKind);
    cmd.Parameters.AddWithValue(entry.FactUuid);
    cmd.Parameters.AddWithValue(entry.FactRevision);
    cmd.Parameters.AddWithValue(NpgsqlDbType.Bytea, payload);
    cmd.Parameters.AddWithValue(payloadHash);
    cmd.Parameters.AddWithValue(firstSeq);
    cmd.Parameters.AddWithValue(lastSeq);
    cmd.Parameters.AddWithValue(stream.MembershipId);
    cmd.Parameters.AddWithValue(stream.Producer);
    cmd.Parameters.AddWithValue(stream.Receiver);
    cmd.Parameters.AddWithValue(stream.Partition);
    cmd.Parameters.AddWithValue(entry.OccurredAtUtc);
    cmd.Parameters.AddWithValue((long)entry.SourceSessionNumber);
    cmd.Parameters.AddWithValue((long)deliverySession);
    cmd.Parameters.AddWithValue((long)entry.AssignmentRevision);
    cmd.Parameters.AddWithValue((long)entry.ConfigGeneration);
    await cmd.ExecuteNonQueryAsync(ct);
  }

  public async Task<Vms.Journal.JournalStreamState> GetStreamStateAsync(
    JournalStreamKey stream, CancellationToken ct)
  {
    await using var conn = await dataSource.OpenConnectionAsync(ct);
    var state = new Vms.Journal.JournalStreamState
    {
      Stream = JournalProto.ToProto(stream),
    };
    await using (var barrier = new NpgsqlCommand(
      "SELECT session_number, allowed FROM outbound_barrier WHERE membership_id = $1;", conn))
    {
      barrier.Parameters.AddWithValue(stream.MembershipId);
      await using var reader = await barrier.ExecuteReaderAsync(ct);
      if (await reader.ReadAsync(ct))
      {
        state.BarrierSession = (ulong)reader.GetInt64(0);
        state.BarrierAllowed = reader.GetBoolean(1);
      }
    }
    await using (var inbox = new NpgsqlCommand("""
      SELECT checkpoint_seq, schema_error, schema_error_detail, recovery_required, recovery_detail
      FROM outbound_stream_inbox
      WHERE membership_id = $1 AND producer = $2 AND receiver = $3 AND partition = $4;
      """, conn))
    {
      inbox.Parameters.AddWithValue(stream.MembershipId);
      inbox.Parameters.AddWithValue(stream.Producer);
      inbox.Parameters.AddWithValue(stream.Receiver);
      inbox.Parameters.AddWithValue(stream.Partition);
      await using var reader = await inbox.ExecuteReaderAsync(ct);
      if (await reader.ReadAsync(ct))
      {
        state.CheckpointSeq = (ulong)reader.GetInt64(0);
        state.SchemaError = reader.GetBoolean(1);
        state.SchemaErrorDetail = reader.GetString(2);
        state.RecoveryRequired = reader.GetBoolean(3);
        state.RecoveryDetail = reader.GetString(4);
      }
    }
    await FillPendingAsync(conn, ct, [state]);
    return state;
  }

  public async Task<Vms.Journal.JournalIngressStatus> GetIngressStatusAsync(
    string membershipId, CancellationToken ct)
  {
    var response = new Vms.Journal.JournalIngressStatus();
    await using var conn = await dataSource.OpenConnectionAsync(ct);
    var states = new List<Vms.Journal.JournalStreamState>();
    await using (var cmd = new NpgsqlCommand("""
      SELECT s.membership_id, s.producer, s.receiver, s.partition,
             s.checkpoint_seq, s.schema_error, s.schema_error_detail,
             s.recovery_required, s.recovery_detail,
             COALESCE(b.session_number, 0), COALESCE(b.allowed, false)
      FROM outbound_stream_inbox s
      LEFT JOIN outbound_barrier b ON b.membership_id = s.membership_id
      WHERE ($1 = '' OR s.membership_id = $1)
      ORDER BY s.membership_id, s.producer, s.receiver, s.partition;
      """, conn))
    {
      cmd.Parameters.AddWithValue((membershipId ?? string.Empty).Trim());
      await using var reader = await cmd.ExecuteReaderAsync(ct);
      while (await reader.ReadAsync(ct))
      {
        states.Add(new Vms.Journal.JournalStreamState
        {
          Stream = new Vms.Journal.JournalStream
          {
            MembershipId = reader.GetString(0),
            Producer = reader.GetString(1),
            Receiver = reader.GetString(2),
            Partition = reader.GetString(3),
          },
          CheckpointSeq = (ulong)reader.GetInt64(4),
          SchemaError = reader.GetBoolean(5),
          SchemaErrorDetail = reader.GetString(6),
          RecoveryRequired = reader.GetBoolean(7),
          RecoveryDetail = reader.GetString(8),
          BarrierSession = (ulong)reader.GetInt64(9),
          BarrierAllowed = reader.GetBoolean(10),
        });
      }
    }
    await FillPendingAsync(conn, ct, states);
    response.Streams.AddRange(states);
    return response;
  }

  private static async Task FillPendingAsync(
    NpgsqlConnection conn, CancellationToken ct, IReadOnlyList<Vms.Journal.JournalStreamState> states)
  {
    foreach (var state in states)
    {
      await using (var cmd = new NpgsqlCommand("""
        SELECT count(*), COALESCE(max(last_seq), 0)
        FROM accepted_fact
        WHERE processed_at IS NULL
          AND stream_membership_id = $1 AND stream_producer = $2
          AND stream_receiver = $3 AND stream_partition = $4;
        """, conn))
      {
        cmd.Parameters.AddWithValue(state.Stream.MembershipId);
        cmd.Parameters.AddWithValue(state.Stream.Producer);
        cmd.Parameters.AddWithValue(state.Stream.Receiver);
        cmd.Parameters.AddWithValue(state.Stream.Partition);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (await reader.ReadAsync(ct))
        {
          state.UnprocessedCount = (ulong)reader.GetInt64(0);
          state.UnprocessedTailSeq = (ulong)reader.GetInt64(1);
        }
      }
      await using (var gap = new NpgsqlCommand("""
        SELECT gap_seq, first_local_change, last_local_change, loss_count, reason
        FROM outbound_incomplete
        WHERE membership_id = $1 AND producer = $2 AND receiver = $3 AND partition = $4
          AND confirmed_at IS NULL
        ORDER BY accepted_at DESC, gap_uuid
        LIMIT 1;
        """, conn))
      {
        gap.Parameters.AddWithValue(state.Stream.MembershipId);
        gap.Parameters.AddWithValue(state.Stream.Producer);
        gap.Parameters.AddWithValue(state.Stream.Receiver);
        gap.Parameters.AddWithValue(state.Stream.Partition);
        await using var reader = await gap.ExecuteReaderAsync(ct);
        if (await reader.ReadAsync(ct))
        {
          var gapSeq = (ulong)reader.GetInt64(0);
          var first = (ulong)reader.GetInt64(1);
          var last = (ulong)reader.GetInt64(2);
          var count = (ulong)reader.GetInt64(3);
          var reason = reader.GetString(4);
          state.Incomplete = true;
          state.IncompleteGapSeq = gapSeq;
          state.IncompleteFirstLocalChange = first;
          state.IncompleteLastLocalChange = last;
          state.IncompleteCount = count;
          state.IncompleteReason = reason;
          state.IncompleteDetail =
            $"gap at seq {gapSeq}: local changes {first}..{last} ({count}) dropped: {reason}";
        }
      }
    }
  }

  public async Task<Vms.Journal.JournalOperationStatus> ConfirmIncompleteAsync(
    JournalStreamKey stream, string operatorId, CancellationToken ct)
  {
    await using var conn = await dataSource.OpenConnectionAsync(ct);
    await using var cmd = new NpgsqlCommand("""
      UPDATE outbound_incomplete
      SET confirmed_at = now(), confirmed_by = $5
      WHERE membership_id = $1 AND producer = $2 AND receiver = $3 AND partition = $4
        AND confirmed_at IS NULL;
      """, conn);
    cmd.Parameters.AddWithValue(stream.MembershipId);
    cmd.Parameters.AddWithValue(stream.Producer);
    cmd.Parameters.AddWithValue(stream.Receiver);
    cmd.Parameters.AddWithValue(stream.Partition);
    cmd.Parameters.AddWithValue(operatorId ?? string.Empty);
    var rows = await cmd.ExecuteNonQueryAsync(ct);
    return new Vms.Journal.JournalOperationStatus
    {
      Success = true,
      Detail = rows > 0 ? "confirmed" : "no unconfirmed gap",
    };
  }

  /// <summary>Pending accepted facts in the order their first transport position arrived.</summary>
  public async Task<List<PendingFact>> ListPendingAsync(int limit, CancellationToken ct)
  {
    await using var conn = await dataSource.OpenConnectionAsync(ct);
    await using var cmd = new NpgsqlCommand("""
      SELECT origin, fact_kind, fact_uuid, fact_revision,
             stream_membership_id, stream_producer, stream_receiver, stream_partition
      FROM accepted_fact
      WHERE processed_at IS NULL
      ORDER BY received_at, first_seq, fact_uuid, fact_revision
      LIMIT $1;
      """, conn);
    cmd.Parameters.AddWithValue(limit <= 0 ? 100 : limit);
    var result = new List<PendingFact>();
    await using var reader = await cmd.ExecuteReaderAsync(ct);
    while (await reader.ReadAsync(ct))
    {
      result.Add(new PendingFact(
        reader.GetString(0), reader.GetString(1), reader.GetGuid(2), reader.GetInt64(3),
        reader.GetString(4), reader.GetString(5), reader.GetString(6), reader.GetString(7)));
    }
    return result;
  }

  /// <summary>Whether the delivery session is still the admitted live session for the membership.</summary>
  public async Task<bool> IsSessionLiveAsync(
    string membershipId, ulong deliverySession, CancellationToken ct)
  {
    await using var conn = await dataSource.OpenConnectionAsync(ct);
    await using var cmd = new NpgsqlCommand("""
      SELECT session_number, allowed FROM outbound_barrier WHERE membership_id = $1;
      """, conn);
    cmd.Parameters.AddWithValue(membershipId);
    await using var reader = await cmd.ExecuteReaderAsync(ct);
    if (!await reader.ReadAsync(ct))
      return false;
    return reader.GetBoolean(1) && (ulong)reader.GetInt64(0) == deliverySession;
  }

  /// <summary>Records a schema error for the stream owning a pending fact and stops its flow.</summary>
  public Task MarkStreamSchemaErrorAsync(PendingFact fact, string detail, CancellationToken ct) =>
    MarkSchemaErrorAsync(
      new JournalStreamKey(fact.MembershipId, fact.Producer, fact.Receiver, fact.Partition),
      detail, ct);
}
