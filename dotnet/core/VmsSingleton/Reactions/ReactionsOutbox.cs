using Npgsql;
using VmsJournal;

namespace VmsSingleton.Reactions;

/// <summary>Source stamp of one fact accepted by the local reactions handler.</summary>
public sealed record ReactionsSourceContext(
  string MembershipId,
  string Producer,
  string ServerId,
  string AuthorityId,
  string LinkId,
  ulong LiveSessionNumber,
  ulong ConfigGeneration);

public interface IReactionsSourceContextProvider
{
  Task<ReactionsSourceContext?> GetAsync(CancellationToken ct);
}

/// <summary>
/// Writes the 47g outbox row for an accepted fact/operation in the caller's transaction. The
/// dense seq is allocated under the stream row lock; while no active link membership exists the
/// fact is kept in outbound_unassigned instead of being sent blindly to a future store.
/// </summary>
public static class ReactionsOutbox
{
  public const string Producer = "vmsreactions";

  public static async Task WriteReactionAsync(
    NpgsqlConnection conn,
    NpgsqlTransaction tx,
    ReactionsSourceContext? context,
    ReactionFactSnapshot snapshot,
    Guid factUuid,
    long factRevision,
    DateTime occurredAtUtc,
    CancellationToken ct)
  {
    if (snapshot.DeliveryKey.Length == 0)
      throw new ArgumentException("reaction snapshot delivery_key is required", nameof(snapshot));
    var payload = JournalSnapshots.SerializeReaction(snapshot);
    var metadata = new JournalFactMetadata(
      JournalFactKinds.ReactionFact,
      factUuid,
      factRevision,
      occurredAtUtc,
      context?.LiveSessionNumber ?? 0,
      0,
      context?.ConfigGeneration ?? 0,
      context?.AuthorityId ?? string.Empty,
      context?.MembershipId ?? string.Empty,
      $"{Producer}/{context?.ServerId ?? string.Empty}");
    var parts = JournalFactParts.Split(metadata, payload);

    if (context is null)
    {
      foreach (var part in parts)
      {
        await using var insert = new NpgsqlCommand("""
          INSERT INTO outbound_unassigned
            (change_uid, producer, fact_kind, fact_uuid, fact_revision, part_index, part_count,
             payload, part_sha256, payload_sha256, total_length, occurred_at,
             source_session_number, assignment_revision, config_generation, origin, reason)
          VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11, $12, 0, 0, 0, $13, 'no_active_membership')
          ON CONFLICT (change_uid) DO NOTHING;
          """, conn, tx);
        AddPartParameters(insert, part, Producer);
        await insert.ExecuteNonQueryAsync(ct);
      }
      return;
    }

    var receiver = JournalReceivers.ForFactKind(JournalFactKinds.ReactionFact);
    var stream = JournalStreamKey.Create(
      context.MembershipId, Producer, receiver, context.AuthorityId);
    await using (var ensure = new NpgsqlCommand("""
      INSERT INTO outbound_stream
        (membership_id, producer, receiver, partition, target_parent)
      VALUES ($1, $2, $3, $4, $5)
      ON CONFLICT (membership_id, producer, receiver, partition) DO NOTHING;
      """, conn, tx))
    {
      ensure.Parameters.AddWithValue(stream.MembershipId);
      ensure.Parameters.AddWithValue(stream.Producer);
      ensure.Parameters.AddWithValue(stream.Receiver);
      ensure.Parameters.AddWithValue(stream.Partition);
      ensure.Parameters.AddWithValue(stream.TargetParent);
      await ensure.ExecuteNonQueryAsync(ct);
    }

    long nextSeq;
    await using (var lockStream = new NpgsqlCommand("""
      SELECT next_seq FROM outbound_stream
      WHERE membership_id = $1 AND producer = $2 AND receiver = $3 AND partition = $4
      FOR UPDATE;
      """, conn, tx))
    {
      lockStream.Parameters.AddWithValue(stream.MembershipId);
      lockStream.Parameters.AddWithValue(stream.Producer);
      lockStream.Parameters.AddWithValue(stream.Receiver);
      lockStream.Parameters.AddWithValue(stream.Partition);
      nextSeq = Convert.ToInt64(await lockStream.ExecuteScalarAsync(ct));
    }

    foreach (var part in parts)
    {
      nextSeq++;
      await using var insert = new NpgsqlCommand("""
        INSERT INTO outbound_change
          (membership_id, producer, receiver, partition, seq, change_uid, fact_kind, fact_uuid,
           fact_revision, part_index, part_count, payload, part_sha256, payload_sha256,
           total_length, occurred_at, source_session_number, assignment_revision,
           config_generation, target_parent, epoch, origin)
        VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11, $12, $13, $14, $15, $16,
                $17, $18, $19, $20, $21, $22);
        """, conn, tx);
      insert.Parameters.AddWithValue(stream.MembershipId);
      insert.Parameters.AddWithValue(stream.Producer);
      insert.Parameters.AddWithValue(stream.Receiver);
      insert.Parameters.AddWithValue(stream.Partition);
      insert.Parameters.AddWithValue(nextSeq);
      insert.Parameters.AddWithValue(part.ChangeUid);
      insert.Parameters.AddWithValue(part.Metadata.FactKind);
      insert.Parameters.AddWithValue(part.Metadata.FactUuid);
      insert.Parameters.AddWithValue(part.Metadata.FactRevision);
      insert.Parameters.AddWithValue((int)part.PartIndex);
      insert.Parameters.AddWithValue((int)part.PartCount);
      insert.Parameters.AddWithValue(part.Payload);
      insert.Parameters.AddWithValue(part.PartSha256);
      insert.Parameters.AddWithValue(part.PayloadSha256);
      insert.Parameters.AddWithValue((long)part.TotalLength);
      insert.Parameters.AddWithValue(part.Metadata.OccurredAtUtc);
      insert.Parameters.AddWithValue((long)part.Metadata.SourceSessionNumber);
      insert.Parameters.AddWithValue((long)part.Metadata.AssignmentRevision);
      insert.Parameters.AddWithValue((long)part.Metadata.ConfigGeneration);
      insert.Parameters.AddWithValue(part.Metadata.TargetParent);
      insert.Parameters.AddWithValue(part.Metadata.Epoch);
      insert.Parameters.AddWithValue(part.Metadata.Origin);
      await insert.ExecuteNonQueryAsync(ct);
    }

    await using (var update = new NpgsqlCommand("""
      UPDATE outbound_stream
      SET next_seq = $5, updated_at = now()
      WHERE membership_id = $1 AND producer = $2 AND receiver = $3 AND partition = $4;
      """, conn, tx))
    {
      update.Parameters.AddWithValue(stream.MembershipId);
      update.Parameters.AddWithValue(stream.Producer);
      update.Parameters.AddWithValue(stream.Receiver);
      update.Parameters.AddWithValue(stream.Partition);
      update.Parameters.AddWithValue(nextSeq);
      await update.ExecuteNonQueryAsync(ct);
    }
  }

  private static void AddPartParameters(NpgsqlCommand insert, JournalOutboundPart part, string producer)
  {
    insert.Parameters.AddWithValue(part.ChangeUid);
    insert.Parameters.AddWithValue(producer);
    insert.Parameters.AddWithValue(part.Metadata.FactKind);
    insert.Parameters.AddWithValue(part.Metadata.FactUuid);
    insert.Parameters.AddWithValue(part.Metadata.FactRevision);
    insert.Parameters.AddWithValue((int)part.PartIndex);
    insert.Parameters.AddWithValue((int)part.PartCount);
    insert.Parameters.AddWithValue(part.Payload);
    insert.Parameters.AddWithValue(part.PartSha256);
    insert.Parameters.AddWithValue(part.PayloadSha256);
    insert.Parameters.AddWithValue((long)part.TotalLength);
    insert.Parameters.AddWithValue(part.Metadata.OccurredAtUtc);
    insert.Parameters.AddWithValue(part.Metadata.Origin);
  }
}
