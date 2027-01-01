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
  string ownProducer = "vmsfs")
{
  public string OwnProducer => ownProducer;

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

    foreach (var part in JournalFactParts.Split(metadata, payload))
    {
      var seq = await AllocateSeqAsync(conn, tx, stream, context.AuthorityId, ct);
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
      insert.Parameters.AddWithValue(parsedFactUuid);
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

  private static async Task<long> AllocateSeqAsync(
    NpgsqlConnection conn, NpgsqlTransaction tx, JournalStreamKey stream,
    string targetParent, CancellationToken ct)
  {
    await using (var ensure = new NpgsqlCommand("""
      INSERT INTO outbound_stream (membership_id, producer, receiver, partition, target_parent)
      VALUES ($1, $2, $3, $4, $5)
      ON CONFLICT (membership_id, producer, receiver, partition) DO NOTHING;
      """, conn, tx))
    {
      ensure.Parameters.AddWithValue(stream.MembershipId);
      ensure.Parameters.AddWithValue(stream.Producer);
      ensure.Parameters.AddWithValue(stream.Receiver);
      ensure.Parameters.AddWithValue(stream.Partition);
      ensure.Parameters.AddWithValue(targetParent ?? string.Empty);
      await ensure.ExecuteNonQueryAsync(ct);
    }

    await using var next = new NpgsqlCommand("""
      UPDATE outbound_stream
      SET next_seq = next_seq + 1,
          target_parent = CASE WHEN $5 <> '' THEN $5 ELSE target_parent END,
          updated_at = now()
      WHERE membership_id = $1 AND producer = $2 AND receiver = $3 AND partition = $4
      RETURNING next_seq;
      """, conn, tx);
    next.Parameters.AddWithValue(stream.MembershipId);
    next.Parameters.AddWithValue(stream.Producer);
    next.Parameters.AddWithValue(stream.Receiver);
    next.Parameters.AddWithValue(stream.Partition);
    next.Parameters.AddWithValue(targetParent ?? string.Empty);
    return (long)(await next.ExecuteScalarAsync(ct))!;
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
