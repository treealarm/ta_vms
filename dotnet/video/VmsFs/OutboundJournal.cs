using Npgsql;
using VmsJournal;

namespace VmsFs;

/// <summary>Thrown when RetainEvent repeats a delivery key past the repeat window.</summary>
public sealed class StaleRetainEventException(string message) : Exception(message);

/// <summary>
/// The source-side stamp of one fact: the membership epoch, the live link session at occurrence
/// (0 when no link is connected), the node identity and the copy generation it was produced under.
/// </summary>
public sealed record OutboundSourceContext(
  string MembershipId,
  string Producer,
  string ServerId,
  string AuthorityId,
  string LinkId,
  ulong LiveSessionNumber,
  ulong ConfigGeneration,
  ulong AssignmentRevision);

public interface IOutboundSourceContextProvider
{
  Task<OutboundSourceContext?> GetAsync(string cameraId, CancellationToken ct);
}

/// <summary>
/// Durable outbound journal of store facts (plan 47g §1). The owner writes a fact and its journal
/// row in one transaction; the dense seq is allocated under the stream counter row lock, never by
/// nextval or time. The journal stores immutable canonical snapshots and verified parts of large
/// facts; a multi-part fact shares the fact UUID and revision across its parts.
/// </summary>
public sealed class OutboundJournal(
  IOutboundSourceContextProvider? contextProvider,
  TimeProvider time,
  ILogger<OutboundJournal> logger,
  string ownProducer = "vmsfs",
  long storageBudgetBytes = OutboundStorageDefaults.DefaultBudgetBytes,
  NpgsqlDataSource? dataSource = null)
{
  /// <summary>Fixed per-row estimate on top of the payload bytes (matches the SQL trigger).</summary>
  public const long EntryStorageOverheadBytes = 2048;

  public string OwnProducer => ownProducer;

  public long StorageBudgetBytes => storageBudgetBytes;

  public static long StorageCost(int payloadLength) => payloadLength + EntryStorageOverheadBytes;

  /// <summary>
  /// Reads the outbound queue budget status from the owner database. Warning is 80% of the
  /// configured budget; exhaustion is the ceiling, where new positions are replaced by the
  /// stream's loss record and the next gap marker.
  /// </summary>
  public async Task<OutboundStorageStatus?> GetStorageStatusAsync(CancellationToken ct)
  {
    if (dataSource is null)
      return null;
    await using var conn = await dataSource.OpenConnectionAsync(ct);
    await using var cmd = new NpgsqlCommand(
      "SELECT used_bytes, limit_bytes FROM outbound_storage_budget WHERE id = 1;", conn);
    await using var reader = await cmd.ExecuteReaderAsync(ct);
    if (!await reader.ReadAsync(ct))
      return null;
    return OutboundStorageStatus.From(reader.GetInt64(0), reader.GetInt64(1));
  }

  public Task<bool> IsStorageWarningAsync(CancellationToken ct) =>
    IsStoragePressureAsync(OutboundStoragePressure.Warning, ct);

  public async Task<bool> IsStoragePressureAsync(
    OutboundStoragePressure minimum, CancellationToken ct)
  {
    if (dataSource is null)
      return false;
    var status = await GetStorageStatusAsync(ct);
    return status is not null && status.Pressure >= minimum;
  }

  public bool Enabled => contextProvider is not null;

  public async Task<OutboundSourceContext?> ResolveContextAsync(string cameraId, CancellationToken ct)
  {
    if (contextProvider is null)
      return null;
    return await contextProvider.GetAsync(cameraId, ct);
  }

  /// <summary>
  /// Resolves the source stamp without letting a local metadata failure stop the owner from
  /// recording and retaining facts; the change then simply carries no outbound row this time.
  /// </summary>
  public async Task<OutboundSourceContext?> TryResolveContextAsync(string cameraId, CancellationToken ct)
  {
    try
    {
      return await ResolveContextAsync(cameraId, ct);
    }
    catch (OperationCanceledException) when (ct.IsCancellationRequested)
    {
      throw;
    }
    catch (Exception ex)
    {
      logger.LogWarning(ex,
        "Outbound journal context is unavailable for camera '{CameraId}'", cameraId);
      return null;
    }
  }

  public Task RecordRetentionAsync(
    NpgsqlConnection conn, NpgsqlTransaction tx, OutboundSourceContext? context,
    RetentionEpisodeSnapshot snapshot, CancellationToken ct) =>
    RecordFactAsync(
      conn, tx, context,
      JournalFactKinds.RetentionEpisode,
      snapshot.EventUuid,
      snapshot.Revision,
      JournalSnapshots.SerializeRetention(snapshot),
      ct);

  public Task RecordOutageAsync(
    NpgsqlConnection conn, NpgsqlTransaction tx, OutboundSourceContext? context,
    SourceOutageSnapshot snapshot, CancellationToken ct) =>
    RecordFactAsync(
      conn, tx, context,
      JournalFactKinds.SourceOutage,
      snapshot.OutageUid,
      snapshot.Revision,
      JournalSnapshots.SerializeOutage(snapshot),
      ct);

  public async Task RecordTombstoneAsync(
    NpgsqlConnection conn, NpgsqlTransaction tx, OutboundSourceContext? context,
    string targetKind, Guid targetUuid, string result, long revision, CancellationToken ct)
  {
    var tombstoneKind = targetKind switch
    {
      JournalFactKinds.RetentionEpisode => JournalFactKinds.RetentionTombstone,
      JournalFactKinds.SourceOutage => JournalFactKinds.SourceOutageTombstone,
      _ => throw new InvalidOperationException($"no tombstone kind for '{targetKind}'"),
    };
    var snapshot = new JournalTombstoneSnapshot(targetKind, targetUuid.ToString("D"), result);
    await RecordFactAsync(
      conn, tx, context, tombstoneKind, targetUuid.ToString("D"), revision,
      JournalSnapshots.SerializeTombstone(snapshot), ct);
  }

  private async Task RecordFactAsync(
    NpgsqlConnection conn, NpgsqlTransaction tx, OutboundSourceContext? context,
    string factKind, string factUuid, long factRevision, byte[] payload, CancellationToken ct)
  {
    if (!Guid.TryParse(factUuid, out var parsedFactUuid))
      throw new ArgumentException($"fact uuid '{factUuid}' is not a UUID", nameof(factUuid));
    var occurredAt = time.GetUtcNow().UtcDateTime;
    // Every change attempt gets a local monotonic number, including one later dropped by the
    // storage budget, so the loss record names the exact local change range.
    var localChange = await AllocateLocalChangeAsync(conn, tx, ownProducer, ct);
    if (context is null)
    {
      await RecordUnassignedAsync(
        conn, tx, parsedFactUuid, factKind, factRevision, occurredAt, payload,
        ownProducer, 0, 0, 0, "no_active_membership", ct);
      return;
    }

    var receiver = JournalReceivers.ForFactKind(factKind);
    var stream = JournalStreamKey.Create(
      context.MembershipId, context.Producer, receiver, context.AuthorityId);
    var origin = $"{context.Producer}/{context.ServerId}";
    var metadata = new JournalFactMetadata(
      factKind,
      parsedFactUuid,
      factRevision,
      occurredAt,
      context.LiveSessionNumber,
      context.AssignmentRevision,
      context.ConfigGeneration,
      context.AuthorityId,
      context.MembershipId,
      origin);

    // A change of membership epoch freezes every earlier epoch's stream in this owner journal:
    // its unconfirmed tail stays local for explicit reconciliation and is never sent to the new
    // store. A fact whose epoch is already frozen is kept locally without assignment.
    var frozenReason = await ApplyAddressingAsync(
      conn, tx, context.Producer, context.AuthorityId, context.MembershipId,
      "membership_changed", ct);
    if (frozenReason is not null)
    {
      await RecordUnassignedAsync(
        conn, tx, parsedFactUuid, factKind, factRevision, occurredAt, payload,
        context.Producer, context.LiveSessionNumber, context.AssignmentRevision,
        context.ConfigGeneration, $"frozen_membership: {frozenReason}", ct,
        origin: origin, epoch: context.MembershipId);
      return;
    }

    await EnsureStreamAsync(conn, tx, stream, context.AuthorityId, ct);
    var nextSeq = await LockStreamAsync(conn, tx, stream, ct);
    await EnsureBudgetAsync(conn, tx, storageBudgetBytes, ct);
    var budget = await LockBudgetAsync(conn, tx, ct);
    var used = budget.UsedBytes;
    var limit = budget.LimitBytes;

    var loss = await LockLossAsync(conn, tx, stream, ct);
    if (loss.Active)
    {
      var gapMetadata = BuildGapMetadata(stream, loss, context, occurredAt);
      var gapPayload = JournalSnapshots.SerializeGap(loss.ToGapSnapshot(stream));
      var gapParts = JournalFactParts.Split(gapMetadata, gapPayload).ToList();
      var gapCost = gapParts.Sum(p => StorageCost(p.Payload.Length));
      if (used + gapCost <= limit)
      {
        long? gapSeq = null;
        foreach (var gapPart in gapParts)
        {
          nextSeq++;
          var seq = nextSeq;
          await InsertChangeAsync(conn, tx, stream, seq, gapMetadata, gapPart, ct);
          used += StorageCost(gapPart.Payload.Length);
          gapSeq ??= seq;
        }
        await MarkLossGapAsync(conn, tx, stream, gapSeq ?? 0, ct);
        loss = loss with { Active = false, GapSeq = gapSeq ?? 0 };
      }
      else
      {
        await RecordLossAsync(conn, tx, stream, loss, localChange, occurredAt, ct);
        return;
      }
    }

    var parts = JournalFactParts.Split(metadata, payload).ToList();
    var cost = parts.Sum(p => StorageCost(p.Payload.Length));
    if (used + cost > limit)
    {
      await RecordLossAsync(conn, tx, stream, loss, localChange, occurredAt, ct);
      return;
    }

    foreach (var part in parts)
    {
      nextSeq++;
      await InsertChangeAsync(conn, tx, stream, nextSeq, metadata, part, ct);
      used += StorageCost(part.Payload.Length);
    }
    await UpdateStreamNextSeqAsync(
      conn, tx, stream, nextSeq, context.AuthorityId, ct);
  }

  private static JournalFactMetadata BuildGapMetadata(
    JournalStreamKey stream, LossState loss, OutboundSourceContext context, DateTime occurredAt)
  {
    var seed = $"{stream.MembershipId}\n{stream.Producer}\n{stream.Receiver}\n{stream.Partition}\n" +
               $"{loss.FirstLocalChange}\n{loss.LastLocalChange}\n{loss.LossCount}";
    var hash = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(seed));
    var gapUuid = new Guid(hash.AsSpan(0, 16));
    return new JournalFactMetadata(
      JournalFactKinds.JournalGap,
      gapUuid,
      loss.LastLocalChange,
      occurredAt,
      context.LiveSessionNumber,
      context.AssignmentRevision,
      context.ConfigGeneration,
      context.AuthorityId,
      context.MembershipId,
      $"{context.Producer}/{context.ServerId}");
  }

  private static async Task InsertChangeAsync(
    NpgsqlConnection conn, NpgsqlTransaction tx, JournalStreamKey stream, long seq,
    JournalFactMetadata metadata, JournalOutboundPart part, CancellationToken ct)
  {
    await using var insert = new NpgsqlCommand("""
      INSERT INTO outbound_change
        (membership_id, producer, receiver, partition, seq, change_uid,
         fact_kind, fact_uuid, fact_revision, part_index, part_count,
         payload, part_sha256, payload_sha256, total_length,
         occurred_at, source_session_number, assignment_revision, config_generation,
         target_parent, epoch, origin)
      VALUES
        ($1, $2, $3, $4, $5, $6,
         $7, $8, $9, $10, $11,
         $12, $13, $14, $15,
         $16, $17, $18, $19,
         $20, $21, $22);
      """, conn, tx);
    insert.Parameters.AddWithValue(stream.MembershipId);
    insert.Parameters.AddWithValue(stream.Producer);
    insert.Parameters.AddWithValue(stream.Receiver);
    insert.Parameters.AddWithValue(stream.Partition);
    insert.Parameters.AddWithValue(seq);
    insert.Parameters.AddWithValue(part.ChangeUid);
    insert.Parameters.AddWithValue(metadata.FactKind);
    insert.Parameters.AddWithValue(metadata.FactUuid);
    insert.Parameters.AddWithValue(metadata.FactRevision);
    insert.Parameters.AddWithValue((int)part.PartIndex);
    insert.Parameters.AddWithValue((int)part.PartCount);
    insert.Parameters.AddWithValue(NpgsqlTypes.NpgsqlDbType.Bytea, part.Payload);
    insert.Parameters.AddWithValue(part.PartSha256);
    insert.Parameters.AddWithValue(part.PayloadSha256);
    insert.Parameters.AddWithValue((long)part.TotalLength);
    insert.Parameters.AddWithValue(metadata.OccurredAtUtc);
    insert.Parameters.AddWithValue((long)metadata.SourceSessionNumber);
    insert.Parameters.AddWithValue((long)metadata.AssignmentRevision);
    insert.Parameters.AddWithValue((long)metadata.ConfigGeneration);
    insert.Parameters.AddWithValue(metadata.TargetParent);
    insert.Parameters.AddWithValue(metadata.Epoch);
    insert.Parameters.AddWithValue(metadata.Origin);
    await insert.ExecuteNonQueryAsync(ct);
  }

  private sealed record LossState(
    bool Active, long FirstLocalChange, long LastLocalChange, long LossCount,
    string Reason, DateTime? FirstAtUtc, DateTime? LastAtUtc, long GapSeq)
  {
    public JournalGapSnapshot ToGapSnapshot(JournalStreamKey stream) =>
      new(stream.MembershipId, stream.Producer, stream.Receiver, stream.Partition,
        FirstLocalChange, LastLocalChange, LossCount, Reason,
        JournalSnapshots.NormalizeUtc(FirstAtUtc ?? DateTime.UtcNow),
        JournalSnapshots.NormalizeUtc(LastAtUtc ?? DateTime.UtcNow));
  }

  private static async Task<LossState> LockLossAsync(
    NpgsqlConnection conn, NpgsqlTransaction tx, JournalStreamKey stream, CancellationToken ct)
  {
    await using var cmd = new NpgsqlCommand("""
      SELECT active, first_local_change, last_local_change, loss_count, reason,
             first_at, last_at, gap_seq
      FROM outbound_stream_loss
      WHERE membership_id = $1 AND producer = $2 AND receiver = $3 AND partition = $4
      FOR UPDATE;
      """, conn, tx);
    cmd.Parameters.AddWithValue(stream.MembershipId);
    cmd.Parameters.AddWithValue(stream.Producer);
    cmd.Parameters.AddWithValue(stream.Receiver);
    cmd.Parameters.AddWithValue(stream.Partition);
    await using var reader = await cmd.ExecuteReaderAsync(ct);
    if (!await reader.ReadAsync(ct))
      return new LossState(false, 0, 0, 0, "", null, null, 0);
    return new LossState(
      reader.GetBoolean(0), reader.GetInt64(1), reader.GetInt64(2), reader.GetInt64(3),
      reader.GetString(4),
      reader.IsDBNull(5) ? null : DateTime.SpecifyKind(reader.GetDateTime(5), DateTimeKind.Utc),
      reader.IsDBNull(6) ? null : DateTime.SpecifyKind(reader.GetDateTime(6), DateTimeKind.Utc),
      reader.GetInt64(7));
  }

  private static async Task RecordLossAsync(
    NpgsqlConnection conn, NpgsqlTransaction tx, JournalStreamKey stream,
    LossState previous, long localChange, DateTime occurredAt, CancellationToken ct)
  {
    await using var cmd = new NpgsqlCommand("""
      INSERT INTO outbound_stream_loss
        (membership_id, producer, receiver, partition, active,
         first_local_change, last_local_change, loss_count, reason, first_at, last_at, updated_at)
      VALUES ($1, $2, $3, $4, true, $5, $5, 1, 'storage_budget_exhausted', $6, $6, now())
      ON CONFLICT (membership_id, producer, receiver, partition) DO UPDATE
      SET active = true,
          first_local_change = CASE WHEN outbound_stream_loss.active
            THEN outbound_stream_loss.first_local_change ELSE EXCLUDED.first_local_change END,
          last_local_change = EXCLUDED.last_local_change,
          loss_count = CASE WHEN outbound_stream_loss.active
            THEN outbound_stream_loss.loss_count + 1 ELSE 1 END,
          reason = EXCLUDED.reason,
          first_at = CASE WHEN outbound_stream_loss.active
            THEN outbound_stream_loss.first_at ELSE EXCLUDED.first_at END,
          last_at = EXCLUDED.last_at,
          updated_at = now();
      """, conn, tx);
    cmd.Parameters.AddWithValue(stream.MembershipId);
    cmd.Parameters.AddWithValue(stream.Producer);
    cmd.Parameters.AddWithValue(stream.Receiver);
    cmd.Parameters.AddWithValue(stream.Partition);
    cmd.Parameters.AddWithValue(localChange);
    cmd.Parameters.AddWithValue(occurredAt);
    await cmd.ExecuteNonQueryAsync(ct);
  }

  private static async Task MarkLossGapAsync(
    NpgsqlConnection conn, NpgsqlTransaction tx, JournalStreamKey stream, long gapSeq,
    CancellationToken ct)
  {
    await using var cmd = new NpgsqlCommand("""
      UPDATE outbound_stream_loss
      SET active = false, gap_seq = $5, updated_at = now()
      WHERE membership_id = $1 AND producer = $2 AND receiver = $3 AND partition = $4;
      """, conn, tx);
    cmd.Parameters.AddWithValue(stream.MembershipId);
    cmd.Parameters.AddWithValue(stream.Producer);
    cmd.Parameters.AddWithValue(stream.Receiver);
    cmd.Parameters.AddWithValue(stream.Partition);
    cmd.Parameters.AddWithValue(gapSeq);
    await cmd.ExecuteNonQueryAsync(ct);
  }

  private static async Task EnsureStreamAsync(
    NpgsqlConnection conn, NpgsqlTransaction tx, JournalStreamKey stream,
    string targetParent, CancellationToken ct)
  {
    await using (var ensure = new NpgsqlCommand("""
      INSERT INTO outbound_stream (membership_id, producer, receiver, partition, target_parent)
      VALUES ($1, $2, $3, $4, $5)
      ON CONFLICT (membership_id, producer, receiver, partition) DO UPDATE
      SET target_parent = CASE WHEN outbound_stream.target_parent = ''
            THEN EXCLUDED.target_parent ELSE outbound_stream.target_parent END;
      """, conn, tx))
    {
      ensure.Parameters.AddWithValue(stream.MembershipId);
      ensure.Parameters.AddWithValue(stream.Producer);
      ensure.Parameters.AddWithValue(stream.Receiver);
      ensure.Parameters.AddWithValue(stream.Partition);
      ensure.Parameters.AddWithValue(targetParent ?? string.Empty);
      await ensure.ExecuteNonQueryAsync(ct);
    }
    await using (var loss = new NpgsqlCommand("""
      INSERT INTO outbound_stream_loss (membership_id, producer, receiver, partition)
      VALUES ($1, $2, $3, $4)
      ON CONFLICT (membership_id, producer, receiver, partition) DO NOTHING;
      """, conn, tx))
    {
      loss.Parameters.AddWithValue(stream.MembershipId);
      loss.Parameters.AddWithValue(stream.Producer);
      loss.Parameters.AddWithValue(stream.Receiver);
      loss.Parameters.AddWithValue(stream.Partition);
      await loss.ExecuteNonQueryAsync(ct);
    }
  }

  private static async Task<long> LockStreamAsync(
    NpgsqlConnection conn, NpgsqlTransaction tx, JournalStreamKey stream, CancellationToken ct)
  {
    await using var cmd = new NpgsqlCommand("""
      SELECT next_seq FROM outbound_stream
      WHERE membership_id = $1 AND producer = $2 AND receiver = $3 AND partition = $4
      FOR UPDATE;
      """, conn, tx);
    cmd.Parameters.AddWithValue(stream.MembershipId);
    cmd.Parameters.AddWithValue(stream.Producer);
    cmd.Parameters.AddWithValue(stream.Receiver);
    cmd.Parameters.AddWithValue(stream.Partition);
    return Convert.ToInt64(await cmd.ExecuteScalarAsync(ct));
  }

  private static async Task UpdateStreamNextSeqAsync(
    NpgsqlConnection conn, NpgsqlTransaction tx, JournalStreamKey stream, long nextSeq,
    string targetParent, CancellationToken ct)
  {
    await using var cmd = new NpgsqlCommand("""
      UPDATE outbound_stream
      SET next_seq = $5,
          target_parent = CASE WHEN $6 <> '' THEN $6 ELSE target_parent END,
          updated_at = now()
      WHERE membership_id = $1 AND producer = $2 AND receiver = $3 AND partition = $4;
      """, conn, tx);
    cmd.Parameters.AddWithValue(stream.MembershipId);
    cmd.Parameters.AddWithValue(stream.Producer);
    cmd.Parameters.AddWithValue(stream.Receiver);
    cmd.Parameters.AddWithValue(stream.Partition);
    cmd.Parameters.AddWithValue(nextSeq);
    cmd.Parameters.AddWithValue(targetParent ?? string.Empty);
    await cmd.ExecuteNonQueryAsync(ct);
  }

  private static async Task EnsureBudgetAsync(
    NpgsqlConnection conn, NpgsqlTransaction tx, long limitBytes, CancellationToken ct)
  {
    await using var cmd = new NpgsqlCommand("""
      INSERT INTO outbound_storage_budget (id, limit_bytes, used_bytes)
      VALUES (1, $1, 0)
      ON CONFLICT (id) DO UPDATE SET limit_bytes = EXCLUDED.limit_bytes;
      """, conn, tx);
    cmd.Parameters.AddWithValue(Math.Max(0, limitBytes));
    await cmd.ExecuteNonQueryAsync(ct);
  }

  private static async Task<BudgetState> LockBudgetAsync(
    NpgsqlConnection conn, NpgsqlTransaction tx, CancellationToken ct)
  {
    await using var cmd = new NpgsqlCommand(
      "SELECT used_bytes, limit_bytes FROM outbound_storage_budget WHERE id = 1 FOR UPDATE;",
      conn, tx);
    await using var reader = await cmd.ExecuteReaderAsync(ct);
    if (!await reader.ReadAsync(ct))
      return new BudgetState(0, 0);
    return new BudgetState(reader.GetInt64(0), reader.GetInt64(1));
  }

  private sealed record BudgetState(long UsedBytes, long LimitBytes);

  private static async Task<long> AllocateLocalChangeAsync(
    NpgsqlConnection conn, NpgsqlTransaction tx, string producer, CancellationToken ct)
  {
    await using var cmd = new NpgsqlCommand("""
      INSERT INTO outbound_local_counter (producer, next_local)
      VALUES ($1, 1)
      ON CONFLICT (producer) DO UPDATE
      SET next_local = outbound_local_counter.next_local + 1, updated_at = now()
      RETURNING next_local;
      """, conn, tx);
    cmd.Parameters.AddWithValue(producer);
    return Convert.ToInt64(await cmd.ExecuteScalarAsync(ct));
  }

  /// <summary>
  /// Advances the producer's addressing table to <paramref name="membershipId"/> and freezes the
  /// previous epoch in the same transaction. Returns the freeze reason when the requested epoch is
  /// already frozen, so the caller keeps the fact locally without assignment instead of sending it
  /// into a closed epoch.
  /// </summary>
  public static async Task<string?> ApplyAddressingAsync(
    NpgsqlConnection conn, NpgsqlTransaction tx,
    string producer, string? authorityId, string membershipId, string changeReason,
    CancellationToken ct)
  {
    await using (var ensure = new NpgsqlCommand("""
      INSERT INTO outbound_addressing (producer, authority_id, membership_id)
      VALUES ($1, $2, $3)
      ON CONFLICT (producer) DO NOTHING;
      """, conn, tx))
    {
      ensure.Parameters.AddWithValue(producer);
      ensure.Parameters.AddWithValue(authorityId ?? string.Empty);
      ensure.Parameters.AddWithValue(membershipId);
      await ensure.ExecuteNonQueryAsync(ct);
    }

    string? previous = null;
    var previousAuthority = string.Empty;
    await using (var find = new NpgsqlCommand("""
      SELECT membership_id, authority_id FROM outbound_addressing
      WHERE producer = $1
      FOR UPDATE;
      """, conn, tx))
    {
      find.Parameters.AddWithValue(producer);
      await using var reader = await find.ExecuteReaderAsync(ct);
      if (await reader.ReadAsync(ct))
      {
        previous = reader.GetString(0);
        previousAuthority = reader.GetString(1);
      }
    }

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
    if (!string.IsNullOrEmpty(frozenReason))
      return frozenReason;
    if (previous is null)
      return null;

    if (!string.Equals(previous, membershipId, StringComparison.Ordinal))
    {
      await using var freeze = new NpgsqlCommand("""
        INSERT INTO outbound_addressing_barrier (producer, membership_id, reason)
        VALUES ($1, $2, $3)
        ON CONFLICT (producer, membership_id) DO NOTHING;
        """, conn, tx);
      freeze.Parameters.AddWithValue(producer);
      freeze.Parameters.AddWithValue(previous);
      freeze.Parameters.AddWithValue(changeReason);
      await freeze.ExecuteNonQueryAsync(ct);
    }

    var effectiveAuthority = authorityId ?? previousAuthority;
    if (!string.Equals(previous, membershipId, StringComparison.Ordinal) ||
        !string.Equals(previousAuthority, effectiveAuthority, StringComparison.Ordinal))
    {
      await using var move = new NpgsqlCommand("""
        UPDATE outbound_addressing
        SET authority_id = $2, membership_id = $3, updated_at = now()
        WHERE producer = $1;
        """, conn, tx);
      move.Parameters.AddWithValue(producer);
      move.Parameters.AddWithValue(effectiveAuthority);
      move.Parameters.AddWithValue(membershipId);
      await move.ExecuteNonQueryAsync(ct);
    }
    return null;
  }

  private async Task RecordUnassignedAsync(
    NpgsqlConnection conn, NpgsqlTransaction tx, Guid factUuid,
    string factKind, long factRevision, DateTime occurredAt, byte[] payload,
    string producer, ulong sourceSession, ulong assignmentRevision, ulong configGeneration,
    string reason, CancellationToken ct, string? origin = null, string? epoch = null)
  {
    var metadata = new JournalFactMetadata(
      factKind, factUuid, factRevision, occurredAt, sourceSession, assignmentRevision,
      configGeneration, string.Empty, epoch ?? string.Empty, origin ?? producer);
    foreach (var part in JournalFactParts.Split(metadata, payload))
    {
      await using var insert = new NpgsqlCommand("""
        INSERT INTO outbound_unassigned
          (change_uid, producer, fact_kind, fact_uuid, fact_revision, part_index, part_count,
           payload, part_sha256, payload_sha256, total_length, occurred_at,
           source_session_number, assignment_revision, config_generation, origin, reason)
        VALUES
          ($1, $2, $3, $4, $5, $6, $7,
           $8, $9, $10, $11, $12,
           $13, $14, $15, $16, $17);
        """, conn, tx);
      insert.Parameters.AddWithValue(part.ChangeUid);
      insert.Parameters.AddWithValue(producer);
      insert.Parameters.AddWithValue(metadata.FactKind);
      insert.Parameters.AddWithValue(factUuid);
      insert.Parameters.AddWithValue(metadata.FactRevision);
      insert.Parameters.AddWithValue((int)part.PartIndex);
      insert.Parameters.AddWithValue((int)part.PartCount);
      insert.Parameters.AddWithValue(NpgsqlTypes.NpgsqlDbType.Bytea, part.Payload);
      insert.Parameters.AddWithValue(part.PartSha256);
      insert.Parameters.AddWithValue(part.PayloadSha256);
      insert.Parameters.AddWithValue((long)part.TotalLength);
      insert.Parameters.AddWithValue(metadata.OccurredAtUtc);
      insert.Parameters.AddWithValue((long)metadata.SourceSessionNumber);
      insert.Parameters.AddWithValue((long)metadata.AssignmentRevision);
      insert.Parameters.AddWithValue((long)metadata.ConfigGeneration);
      insert.Parameters.AddWithValue(metadata.Origin);
      insert.Parameters.AddWithValue(reason);
      await insert.ExecuteNonQueryAsync(ct);
    }
  }

  /// <summary>
  /// Replaces not-yet-sent positions of the fact with content-free delete markers in the same
  /// transaction as the owners' purge. A position that may already have been sent is marked
  /// <c>purge_requested</c> instead: its bytes are never substituted before reconciliation with
  /// the receiver's inbox proves the receiver does not hold it.
  /// </summary>
  public async Task PreparePurgeAsync(
    NpgsqlConnection conn, NpgsqlTransaction tx,
    string targetKind, Guid targetUuid, string result, CancellationToken ct)
  {
    var tombstoneKind = targetKind switch
    {
      JournalFactKinds.RetentionEpisode => JournalFactKinds.RetentionTombstone,
      JournalFactKinds.SourceOutage => JournalFactKinds.SourceOutageTombstone,
      _ => throw new InvalidOperationException($"no tombstone kind for '{targetKind}'"),
    };
    var payload = JournalSnapshots.SerializeTombstone(
      new JournalTombstoneSnapshot(targetKind, targetUuid.ToString("D"), result));
    var hash = JournalSha256.Hex(payload);

    // Locally kept unassigned facts have no receiver position yet: purge replaces their content
    // with the same content-free delete marker, keeping the change identity.
    await using (var scrubUnassigned = new NpgsqlCommand("""
      UPDATE outbound_unassigned
      SET fact_kind = $3,
          part_index = 0,
          part_count = 1,
          payload = $4,
          part_sha256 = $5,
          payload_sha256 = $5,
          total_length = $6,
          reason = ''
      WHERE fact_kind = $1 AND fact_uuid = $2;
      """, conn, tx))
    {
      scrubUnassigned.Parameters.AddWithValue(targetKind);
      scrubUnassigned.Parameters.AddWithValue(targetUuid);
      scrubUnassigned.Parameters.AddWithValue(tombstoneKind);
      scrubUnassigned.Parameters.AddWithValue(NpgsqlTypes.NpgsqlDbType.Bytea, payload);
      scrubUnassigned.Parameters.AddWithValue(hash);
      scrubUnassigned.Parameters.AddWithValue((long)payload.Length);
      await scrubUnassigned.ExecuteNonQueryAsync(ct);
    }

    var streams = new List<(string Membership, string Producer, string Receiver, string Partition)>();
    await using (var list = new NpgsqlCommand("""
      SELECT DISTINCT membership_id, producer, receiver, partition
      FROM outbound_change
      WHERE fact_kind = $1 AND fact_uuid = $2
      """, conn, tx))
    {
      list.Parameters.AddWithValue(targetKind);
      list.Parameters.AddWithValue(targetUuid);
      await using var reader = await list.ExecuteReaderAsync(ct);
      while (await reader.ReadAsync(ct))
        streams.Add((reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3)));
    }

    foreach (var stream in streams)
    {
      long sentThrough;
      await using (var lockStream = new NpgsqlCommand("""
        SELECT sent_through FROM outbound_stream
        WHERE membership_id = $1 AND producer = $2 AND receiver = $3 AND partition = $4
        FOR UPDATE;
        """, conn, tx))
      {
        lockStream.Parameters.AddWithValue(stream.Membership);
        lockStream.Parameters.AddWithValue(stream.Producer);
        lockStream.Parameters.AddWithValue(stream.Receiver);
        lockStream.Parameters.AddWithValue(stream.Partition);
        sentThrough = (long)(await lockStream.ExecuteScalarAsync(ct))!;
      }

      var rows = new List<(long Seq, long Revision)>();
      await using (var find = new NpgsqlCommand("""
        SELECT seq, fact_revision FROM outbound_change
        WHERE membership_id = $1 AND producer = $2 AND receiver = $3 AND partition = $4
          AND fact_kind = $5 AND fact_uuid = $6
        ORDER BY seq;
        """, conn, tx))
      {
        find.Parameters.AddWithValue(stream.Membership);
        find.Parameters.AddWithValue(stream.Producer);
        find.Parameters.AddWithValue(stream.Receiver);
        find.Parameters.AddWithValue(stream.Partition);
        find.Parameters.AddWithValue(targetKind);
        find.Parameters.AddWithValue(targetUuid);
        await using var reader = await find.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
          rows.Add((reader.GetInt64(0), reader.GetInt64(1)));
      }

      foreach (var row in rows)
      {
        if (row.Seq > sentThrough)
        {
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
          replace.Parameters.AddWithValue(stream.Membership);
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
        else
        {
          await using var mark = new NpgsqlCommand("""
            UPDATE outbound_change SET purge_requested = true, purge_result = $6
            WHERE membership_id = $1 AND producer = $2 AND receiver = $3 AND partition = $4
              AND seq = $5;
            """, conn, tx);
          mark.Parameters.AddWithValue(stream.Membership);
          mark.Parameters.AddWithValue(stream.Producer);
          mark.Parameters.AddWithValue(stream.Receiver);
          mark.Parameters.AddWithValue(stream.Partition);
          mark.Parameters.AddWithValue(row.Seq);
          mark.Parameters.AddWithValue(result ?? string.Empty);
          await mark.ExecuteNonQueryAsync(ct);
        }
      }
    }
  }
}

public enum OutboundStoragePressure
{
  Normal = 0,
  Warning = 1,
  Exhausted = 2,
}

public sealed record OutboundStorageStatus(long UsedBytes, long LimitBytes)
{
  public const double WarningRatio = 0.8;

  public OutboundStoragePressure Pressure =>
    LimitBytes > 0 && UsedBytes >= LimitBytes
      ? OutboundStoragePressure.Exhausted
      : LimitBytes > 0 && UsedBytes * 5 >= LimitBytes * 4
        ? OutboundStoragePressure.Warning
        : OutboundStoragePressure.Normal;

  public bool Warning => Pressure >= OutboundStoragePressure.Warning;
  public bool Exhausted => Pressure == OutboundStoragePressure.Exhausted;

  public static OutboundStorageStatus From(long usedBytes, long limitBytes) =>
    new(usedBytes, limitBytes);
}

public static class OutboundStorageDefaults
{
  public const long DefaultBudgetBytes = 1024L * 1024 * 1024;
}

/// <summary>
/// Resolves the outbound stamp from the Node's local VmsCfg: the active membership, the live
/// session marker, the camera's current assignment revision and the confirmed config generation.
/// </summary>
public sealed class CfgOutboundSourceContextProvider(
  Vms.Cfg.CfgService.CfgServiceClient cfg,
  CameraSetupCache setupCache,
  VmsLog.NodeConfigConsumerTracker? generationTracker,
  string producer) : IOutboundSourceContextProvider
{
  public async Task<OutboundSourceContext?> GetAsync(string cameraId, CancellationToken ct)
  {
    var state = await cfg.GetLinkMembershipAsync(
      new Vms.Cfg.GetLinkMembershipRequest(), cancellationToken: ct);
    if (!state.Found || !state.Active || string.IsNullOrWhiteSpace(state.MembershipId))
      return null;

    ulong assignmentRevision = 0;
    try
    {
      var setup = await setupCache.GetAsync(cameraId, ct);
      assignmentRevision = setup?.AssignmentRevision ?? 0;
    }
    catch (OperationCanceledException) when (ct.IsCancellationRequested)
    {
      throw;
    }
    catch (Exception ex)
    {
      Console.Error.WriteLine(
        $"outbound journal: could not read camera '{cameraId}' assignment revision: {ex.Message}");
    }

    return new OutboundSourceContext(
      state.MembershipId,
      producer,
      state.MemberId,
      state.AuthorityId,
      state.LinkId,
      state.LiveSessionNumber,
      generationTracker?.ConfirmedGeneration ?? 0,
      assignmentRevision);
  }
}
