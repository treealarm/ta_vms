using Google.Protobuf;
using Grpc.Core;
using Npgsql;
using NpgsqlTypes;
using VmsJournal;
using ProtoState = Vms.State;

namespace VmsCfg;

/// <summary>
/// Replaceable runtime state (plan 47g §2): the Node owner source and the Site projection live in
/// VmsCfg, one database per contour. The source allocates a durable source-global seq under the
/// counter row lock for every publish/delete and keeps a bounded delta log; snapshots are fixed at
/// a boundary and carry a completeness digest. The Site projection merges deltas by seq, stages
/// snapshot pages and removes absent keys only after verifying every page and the digest.
/// </summary>
public sealed class NodeStateStorage(
  NpgsqlDataSource dataSource,
  TimeProvider time)
{
  private sealed record StoredStateRecord(
    ProtoState.StateRecord Record, long Revision);

  public async Task<ProtoState.StateOperationStatus> PublishAsync(
    ProtoState.PublishStateRequest request, CancellationToken ct)
  {
    var sourceId = (request.SourceId ?? string.Empty).Trim();
    if (string.IsNullOrWhiteSpace(sourceId))
      return Fail("source_id is required");
    if (string.IsNullOrWhiteSpace(request.Kind) || string.IsNullOrWhiteSpace(request.StateKey))
      return Fail("state kind and state_key are required");
    var membershipId = string.IsNullOrWhiteSpace(request.MembershipId)
      ? await ResolveLocalMembershipAsync(ct)
      : request.MembershipId.Trim();
    request.MembershipId = membershipId;
    request.SourceId = sourceId;
    if (string.IsNullOrWhiteSpace(request.PayloadSha256))
      request.PayloadSha256 = JournalSha256.Hex(request.Payload.ToByteArray());
    if (request.SourceTime is null)
      request.SourceTime = StateRules.ToTimestamp(time.GetUtcNow().UtcDateTime);
    byte[] payload = request.Payload.ToByteArray();
    ProtoState.StateRecord record;
    try
    {
      // Validate the shape before allocating a sequence; the seq itself is set under the counter
      // lock in the same transaction as the live row and the change log row.
      record = StateRules.FromPublish(request, 1);
      StateRules.ValidateRecord(record);
    }
    catch (InvalidDataException ex)
    {
      return Fail(ex.Message);
    }

    await using var conn = await dataSource.OpenConnectionAsync(ct);
    await using var tx = await conn.BeginTransactionAsync(ct);
    var seq = await AllocateSeqAsync(conn, tx, sourceId, ct);
    record.Seq = (ulong)seq;
    await WriteStateAsync(conn, tx, record, ct);
    await tx.CommitAsync(ct);
    return new ProtoState.StateOperationStatus { Success = true, Seq = (ulong)seq };
  }

  public async Task<ProtoState.StateOperationStatus> DeleteAsync(
    ProtoState.DeleteStateRequest request, CancellationToken ct)
  {
    var sourceId = (request.SourceId ?? string.Empty).Trim();
    if (string.IsNullOrWhiteSpace(sourceId))
      return Fail("source_id is required");
    var membershipId = string.IsNullOrWhiteSpace(request.MembershipId)
      ? await ResolveLocalMembershipAsync(ct)
      : request.MembershipId.Trim();
    request.MembershipId = membershipId;
    request.SourceId = sourceId;
    if (request.SourceTime is null)
      request.SourceTime = StateRules.ToTimestamp(time.GetUtcNow().UtcDateTime);
    ProtoState.StateRecord record;
    try
    {
      record = StateRules.FromDelete(request, 1);
      StateRules.ValidateRecord(record);
    }
    catch (InvalidDataException ex)
    {
      return Fail(ex.Message);
    }

    await using var conn = await dataSource.OpenConnectionAsync(ct);
    await using var tx = await conn.BeginTransactionAsync(ct);
    var seq = await AllocateSeqAsync(conn, tx, sourceId, ct);
    record.Seq = (ulong)seq;
    await WriteStateAsync(conn, tx, record, ct);
    await tx.CommitAsync(ct);
    return new ProtoState.StateOperationStatus { Success = true, Seq = (ulong)seq };
  }

  private async Task<string> ResolveLocalMembershipAsync(CancellationToken ct)
  {
    await using var conn = await dataSource.OpenConnectionAsync(ct);
    await using var cmd = new NpgsqlCommand("""
      SELECT membership_id FROM link_membership
      WHERE active
      ORDER BY accepted_session_number DESC, membership_id
      LIMIT 1;
      """, conn);
    return await cmd.ExecuteScalarAsync(ct) as string ?? string.Empty;
  }

  private static async Task<long> AllocateSeqAsync(
    NpgsqlConnection conn, NpgsqlTransaction tx, string sourceId, CancellationToken ct)
  {
    await using (var ensure = new NpgsqlCommand("""
      INSERT INTO node_state_counter (source_id, next_seq)
      VALUES ($1, 0)
      ON CONFLICT (source_id) DO NOTHING;
      """, conn, tx))
    {
      ensure.Parameters.AddWithValue(sourceId);
      await ensure.ExecuteNonQueryAsync(ct);
    }
    await using var next = new NpgsqlCommand("""
      UPDATE node_state_counter
      SET next_seq = next_seq + 1, updated_at = now()
      WHERE source_id = $1
      RETURNING next_seq;
      """, conn, tx);
    next.Parameters.AddWithValue(sourceId);
    return Convert.ToInt64(await next.ExecuteScalarAsync(ct));
  }

  private static async Task WriteStateAsync(
    NpgsqlConnection conn, NpgsqlTransaction tx, ProtoState.StateRecord record, CancellationToken ct)
  {
    await using (var upsert = new NpgsqlCommand("""
      INSERT INTO node_state
        (source_id, kind, state_key, revision, deleted, payload, payload_sha256,
         source_version, device_epoch, device_seq, source_time, assignment_revision,
         pair_server_id, pair_fs_id, pair_onvif_id, producer, membership_id, updated_at)
      VALUES
        ($1, $2, $3, $4, $5, $6, $7,
         $8, $9, $10, $11, $12,
         $13, $14, $15, $16, $17, now())
      ON CONFLICT (source_id, kind, state_key) DO UPDATE
      SET revision = EXCLUDED.revision,
          deleted = EXCLUDED.deleted,
          payload = EXCLUDED.payload,
          payload_sha256 = EXCLUDED.payload_sha256,
          source_version = EXCLUDED.source_version,
          device_epoch = EXCLUDED.device_epoch,
          device_seq = EXCLUDED.device_seq,
          source_time = EXCLUDED.source_time,
          assignment_revision = EXCLUDED.assignment_revision,
          pair_server_id = EXCLUDED.pair_server_id,
          pair_fs_id = EXCLUDED.pair_fs_id,
          pair_onvif_id = EXCLUDED.pair_onvif_id,
          producer = EXCLUDED.producer,
          membership_id = EXCLUDED.membership_id,
          updated_at = now();
      """, conn, tx))
    {
      AddRecordParameters(upsert, record);
      upsert.Parameters.AddWithValue(record.MembershipId);
      await upsert.ExecuteNonQueryAsync(ct);
    }
    await using (var change = new NpgsqlCommand("""
      INSERT INTO node_state_change
        (source_id, seq, membership_id, producer, kind, state_key, deleted,
         payload, payload_sha256, source_version, device_epoch, device_seq,
         source_time, assignment_revision, pair_server_id, pair_fs_id, pair_onvif_id)
      VALUES
        ($1, $4, $17, $16, $2, $3, $5,
         $6, $7, $8, $9, $10,
         $11, $12, $13, $14, $15);
      """, conn, tx))
    {
      AddRecordParameters(change, record);
      change.Parameters.AddWithValue(record.MembershipId);
      await change.ExecuteNonQueryAsync(ct);
    }
    var seq = (long)record.Seq;
    if (seq > StateLimits.KeepChangeCount)
    {
      await using var prune = new NpgsqlCommand("""
        DELETE FROM node_state_change
        WHERE source_id = $1 AND seq <= $2;
        """, conn, tx);
      prune.Parameters.AddWithValue(record.SourceId);
      prune.Parameters.AddWithValue(seq - StateLimits.KeepChangeCount);
      await prune.ExecuteNonQueryAsync(ct);
    }
  }

  private static void AddRecordParameters(NpgsqlCommand cmd, ProtoState.StateRecord record)
  {
    cmd.Parameters.AddWithValue(record.SourceId);
    cmd.Parameters.AddWithValue(record.Kind);
    cmd.Parameters.AddWithValue(record.StateKey);
    cmd.Parameters.AddWithValue((long)record.Seq);
    cmd.Parameters.AddWithValue(record.Deleted);
    cmd.Parameters.AddWithValue(NpgsqlDbType.Bytea, record.Payload.ToByteArray());
    cmd.Parameters.AddWithValue(record.PayloadSha256);
    cmd.Parameters.AddWithValue(record.SourceVersion ?? string.Empty);
    cmd.Parameters.AddWithValue(record.DeviceEpoch ?? string.Empty);
    cmd.Parameters.AddWithValue((long)record.DeviceSeq);
    cmd.Parameters.AddWithValue(record.SourceTime.ToDateTime());
    cmd.Parameters.AddWithValue((long)record.AssignmentRevision);
    cmd.Parameters.AddWithValue(record.PairServerId ?? string.Empty);
    cmd.Parameters.AddWithValue(record.PairFsId ?? string.Empty);
    cmd.Parameters.AddWithValue(record.PairOnvifId ?? string.Empty);
    cmd.Parameters.AddWithValue(record.Producer ?? string.Empty);
  }

  public async Task<ProtoState.StateChangeBatch> PullChangesAsync(
    ProtoState.PullStateChangesRequest request, CancellationToken ct)
  {
    var membershipId = (request.MembershipId ?? string.Empty).Trim();
    var sourceId = (request.SourceId ?? string.Empty).Trim();
    var maxRecords = request.MaxRecords == 0
      ? StateLimits.MaxBatchRecords
      : (int)Math.Min(request.MaxRecords, StateLimits.MaxBatchRecords);
    var maxBytes = request.MaxBytes == 0
      ? StateLimits.MaxBatchBytes
      : (long)Math.Min(request.MaxBytes, StateLimits.MaxBatchBytes);
    var batch = new ProtoState.StateChangeBatch
    {
      MembershipId = membershipId,
      SourceId = sourceId,
      FromSeq = request.AfterSeq,
      NextSeq = request.AfterSeq,
    };
    if (string.IsNullOrWhiteSpace(membershipId) || string.IsNullOrWhiteSpace(sourceId))
      return batch;

    await using var conn = await dataSource.OpenConnectionAsync(ct);
    await using var cmd = new NpgsqlCommand("""
      SELECT source_id, seq, membership_id, producer, kind, state_key, deleted,
             payload, payload_sha256, source_version, device_epoch, device_seq,
             source_time, assignment_revision, pair_server_id, pair_fs_id, pair_onvif_id
      FROM node_state_change
      WHERE source_id = $1 AND membership_id = $2 AND seq > $3
      ORDER BY seq
      LIMIT $4;
      """, conn);
    cmd.Parameters.AddWithValue(sourceId);
    cmd.Parameters.AddWithValue(membershipId);
    cmd.Parameters.AddWithValue((long)request.AfterSeq);
    cmd.Parameters.AddWithValue(maxRecords + 1);
    long bytes = 0;
    await using var reader = await cmd.ExecuteReaderAsync(ct);
    while (await reader.ReadAsync(ct))
    {
      var record = ReadRecord(reader);
      var cost = record.Payload.Length + StateLimits.MaxEntryOverheadBytes;
      if (batch.Records.Count >= maxRecords ||
          (batch.Records.Count > 0 && bytes + cost > maxBytes))
      {
        batch.HasMore = true;
        break;
      }
      batch.Records.Add(record);
      batch.NextSeq = record.Seq;
      bytes += cost;
    }
    return batch;
  }

  public async Task<ProtoState.StateSnapshotDescriptor> BeginSnapshotAsync(
    ProtoState.BeginStateSnapshotRequest request, CancellationToken ct)
  {
    var membershipId = (request.MembershipId ?? string.Empty).Trim();
    var sourceId = (request.SourceId ?? string.Empty).Trim();
    if (string.IsNullOrWhiteSpace(membershipId) || string.IsNullOrWhiteSpace(sourceId))
      throw new RpcException(new Status(StatusCode.InvalidArgument,
        "membership_id and source_id are required"));

    await using var conn = await dataSource.OpenConnectionAsync(ct);
    await using var tx = await conn.BeginTransactionAsync(ct);
    await using (var ensure = new NpgsqlCommand("""
      INSERT INTO node_state_counter (source_id, next_seq)
      VALUES ($1, 0)
      ON CONFLICT (source_id) DO NOTHING;
      """, conn, tx))
    {
      ensure.Parameters.AddWithValue(sourceId);
      await ensure.ExecuteNonQueryAsync(ct);
    }
    long boundary;
    await using (var counter = new NpgsqlCommand("""
      SELECT next_seq FROM node_state_counter WHERE source_id = $1 FOR UPDATE;
      """, conn, tx))
    {
      counter.Parameters.AddWithValue(sourceId);
      boundary = Convert.ToInt64(await counter.ExecuteScalarAsync(ct));
    }

    var live = new List<ProtoState.StateRecord>();
    await using (var rows = new NpgsqlCommand("""
      SELECT source_id, revision, membership_id, producer, kind, state_key, deleted,
             payload, payload_sha256, source_version, device_epoch, device_seq,
             source_time, assignment_revision, pair_server_id, pair_fs_id, pair_onvif_id
      FROM node_state
      WHERE source_id = $1 AND NOT deleted AND revision <= $2
      ORDER BY kind, state_key;
      """, conn, tx))
    {
      rows.Parameters.AddWithValue(sourceId);
      rows.Parameters.AddWithValue(boundary);
      await using var reader = await rows.ExecuteReaderAsync(ct);
      while (await reader.ReadAsync(ct))
      {
        var record = ReadStateRow(reader);
        // A new membership epoch presents the same live state under its own membership identity;
        // the source revision seq stays unchanged across epochs.
        record.MembershipId = membershipId;
        live.Add(record);
      }
    }

    var digest = StateRules.SnapshotDigest(live);
    var pages = SplitSnapshotPages(sourceId, membershipId, boundary, live, digest);
    var snapshotId = Guid.NewGuid().ToString("N");
    foreach (var page in pages)
      page.SnapshotId = snapshotId;
    await using (var header = new NpgsqlCommand("""
      INSERT INTO node_state_snapshot
        (snapshot_id, source_id, membership_id, boundary_seq, total_pages, total_entries, digest_sha256)
      VALUES ($1, $2, $3, $4, $5, $6, $7);
      """, conn, tx))
    {
      header.Parameters.AddWithValue(snapshotId);
      header.Parameters.AddWithValue(sourceId);
      header.Parameters.AddWithValue(membershipId);
      header.Parameters.AddWithValue(boundary);
      header.Parameters.AddWithValue(pages.Count);
      header.Parameters.AddWithValue((long)live.Count);
      header.Parameters.AddWithValue(digest);
      await header.ExecuteNonQueryAsync(ct);
    }
    for (var i = 0; i < pages.Count; i++)
    {
      await using var insert = new NpgsqlCommand("""
        INSERT INTO node_state_snapshot_page (snapshot_id, page_index, page_bytes)
        VALUES ($1, $2, $3);
        """, conn, tx);
      insert.Parameters.AddWithValue(snapshotId);
      insert.Parameters.AddWithValue(i);
      insert.Parameters.AddWithValue(NpgsqlDbType.Bytea, pages[i].ToByteArray());
      await insert.ExecuteNonQueryAsync(ct);
    }
    await using (var prune = new NpgsqlCommand("""
      DELETE FROM node_state_snapshot
      WHERE source_id = $1 AND snapshot_id <> ALL($2::text[]);
      """, conn, tx))
    {
      var keep = new List<string> { snapshotId };
      await using (var older = new NpgsqlCommand("""
        SELECT snapshot_id FROM node_state_snapshot
        WHERE source_id = $1 AND snapshot_id <> $2
        ORDER BY created_at DESC
        LIMIT $3;
        """, conn, tx))
      {
        older.Parameters.AddWithValue(sourceId);
        older.Parameters.AddWithValue(snapshotId);
        older.Parameters.AddWithValue(StateLimits.KeepSnapshotCount - 1);
        await using var reader = await older.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
          keep.Add(reader.GetString(0));
      }
      prune.Parameters.AddWithValue(sourceId);
      prune.Parameters.Add(new NpgsqlParameter
      {
        Value = keep.ToArray(),
        NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text,
      });
      await prune.ExecuteNonQueryAsync(ct);
    }
    await tx.CommitAsync(ct);
    return new ProtoState.StateSnapshotDescriptor
    {
      SnapshotId = snapshotId,
      BoundarySeq = (ulong)boundary,
      TotalPages = (uint)pages.Count,
      TotalEntries = (ulong)live.Count,
      DigestSha256 = digest,
      CreatedAt = StateRules.ToTimestamp(time.GetUtcNow().UtcDateTime),
    };
  }

  private static List<ProtoState.StateSnapshotPage> SplitSnapshotPages(
    string sourceId, string membershipId, long boundary,
    IReadOnlyList<ProtoState.StateRecord> records, string digest)
  {
    var pages = new List<ProtoState.StateSnapshotPage>();
    var current = new List<ProtoState.StateRecord>();
    long bytes = 0;
    foreach (var record in records)
    {
      var cost = record.Payload.Length + StateLimits.MaxEntryOverheadBytes;
      if (current.Count >= StateLimits.MaxSnapshotPageRecords ||
          (current.Count > 0 && bytes + cost > StateLimits.MaxSnapshotPageBytes))
      {
        pages.Add(new ProtoState.StateSnapshotPage { Records = { current } });
        current = new List<ProtoState.StateRecord>();
        bytes = 0;
      }
      current.Add(record);
      bytes += cost;
    }
    pages.Add(new ProtoState.StateSnapshotPage { Records = { current } });
    var total = pages.Count;
    for (var i = 0; i < total; i++)
    {
      var page = pages[i];
      page.SnapshotId = string.Empty;
      page.MembershipId = membershipId;
      page.SourceId = sourceId;
      page.BoundarySeq = (ulong)boundary;
      page.PageIndex = (uint)i;
      page.TotalPages = (uint)total;
      page.TotalEntries = (ulong)records.Count;
      page.DigestSha256 = digest;
      page.FinalPage = i == total - 1;
    }
    return pages;
  }

  public async Task<ProtoState.StateSnapshotPage?> PullSnapshotPageAsync(
    string snapshotId, uint pageIndex, CancellationToken ct)
  {
    await using var conn = await dataSource.OpenConnectionAsync(ct);
    await using var cmd = new NpgsqlCommand("""
      SELECT p.page_bytes
      FROM node_state_snapshot_page p
      JOIN node_state_snapshot s ON s.snapshot_id = p.snapshot_id
      WHERE p.snapshot_id = $1 AND p.page_index = $2;
      """, conn);
    cmd.Parameters.AddWithValue(snapshotId ?? string.Empty);
    cmd.Parameters.AddWithValue((int)pageIndex);
    var bytes = await cmd.ExecuteScalarAsync(ct) as byte[];
    if (bytes is null)
      return null;
    var page = ProtoState.StateSnapshotPage.Parser.ParseFrom(bytes);
    page.SnapshotId = snapshotId;
    return page;
  }

  public async Task<ProtoState.StateSourceStatus> GetSourceStatusAsync(
    string? sourceId, CancellationToken ct)
  {
    var status = new ProtoState.StateSourceStatus { SourceId = sourceId ?? string.Empty };
    await using var conn = await dataSource.OpenConnectionAsync(ct);
    await using (var cmd = new NpgsqlCommand("""
      SELECT COALESCE((SELECT next_seq FROM node_state_counter WHERE source_id = $1), 0),
             (SELECT count(*) FROM node_state WHERE source_id = $1 AND NOT deleted),
             (SELECT count(*) FROM node_state_change WHERE source_id = $1);
      """, conn))
    {
      cmd.Parameters.AddWithValue(sourceId ?? string.Empty);
      await using var reader = await cmd.ExecuteReaderAsync(ct);
      if (await reader.ReadAsync(ct))
      {
        status.NextSeq = (ulong)reader.GetInt64(0);
        status.LiveKeys = (ulong)reader.GetInt64(1);
        status.ChangesKept = (ulong)reader.GetInt64(2);
      }
    }
    await using (var snapshots = new NpgsqlCommand("""
      SELECT snapshot_id, boundary_seq, total_pages, total_entries, digest_sha256, created_at
      FROM node_state_snapshot
      WHERE ($1 = '' OR source_id = $1)
      ORDER BY created_at DESC
      LIMIT $2;
      """, conn))
    {
      snapshots.Parameters.AddWithValue(sourceId ?? string.Empty);
      snapshots.Parameters.AddWithValue(StateLimits.KeepSnapshotCount);
      await using var reader = await snapshots.ExecuteReaderAsync(ct);
      while (await reader.ReadAsync(ct))
      {
        status.Snapshots.Add(new ProtoState.StateSnapshotDescriptor
        {
          SnapshotId = reader.GetString(0),
          BoundarySeq = (ulong)reader.GetInt64(1),
          TotalPages = (uint)reader.GetInt32(2),
          TotalEntries = (ulong)reader.GetInt64(3),
          DigestSha256 = reader.GetString(4),
          CreatedAt = StateRules.ToTimestamp(
            DateTime.SpecifyKind(reader.GetDateTime(5), DateTimeKind.Utc)),
        });
      }
    }
    return status;
  }

  public async Task<ProtoState.StateOperationStatus> DeliverChangesAsync(
    ProtoState.StateChangeBatch batch, CancellationToken ct)
  {
    try
    {
      StateRules.ValidateBatch(batch);
    }
    catch (InvalidDataException ex)
    {
      return Fail(ex.Message);
    }
    await using var conn = await dataSource.OpenConnectionAsync(ct);
    await using var tx = await conn.BeginTransactionAsync(ct);
    ulong applied = 0;
    foreach (var record in batch.Records)
    {
      if (await UpsertProjectionAsync(conn, tx, record, batch.DeliverySessionNumber, ct))
        applied++;
    }
    await tx.CommitAsync(ct);
    return new ProtoState.StateOperationStatus
    {
      Success = true,
      Seq = batch.NextSeq,
      Duplicate = batch.Records.Count > 0 && applied == 0,
    };
  }

  private static async Task<bool> UpsertProjectionAsync(
    NpgsqlConnection conn, NpgsqlTransaction tx, ProtoState.StateRecord record,
    ulong deliverySession, CancellationToken ct)
  {
    await using var cmd = new NpgsqlCommand("""
      INSERT INTO node_state_projection
        (source_id, kind, state_key, revision, deleted, payload, payload_sha256,
         source_version, device_epoch, device_seq, source_time, received_at,
         membership_id, producer, source_session_number, delivery_session_number,
         assignment_revision, pair_server_id, pair_fs_id, pair_onvif_id, updated_at)
      VALUES
        ($1, $2, $3, $4, $5, $6, $7,
         $8, $9, $10, $11, now(),
         $17, $16, 0, $18,
         $12, $13, $14, $15, now())
      ON CONFLICT (source_id, kind, state_key) DO UPDATE
      SET revision = EXCLUDED.revision,
          deleted = EXCLUDED.deleted,
          payload = EXCLUDED.payload,
          payload_sha256 = EXCLUDED.payload_sha256,
          source_version = EXCLUDED.source_version,
          device_epoch = EXCLUDED.device_epoch,
          device_seq = EXCLUDED.device_seq,
          source_time = EXCLUDED.source_time,
          received_at = now(),
          membership_id = EXCLUDED.membership_id,
          producer = EXCLUDED.producer,
          delivery_session_number = EXCLUDED.delivery_session_number,
          assignment_revision = EXCLUDED.assignment_revision,
          pair_server_id = EXCLUDED.pair_server_id,
          pair_fs_id = EXCLUDED.pair_fs_id,
          pair_onvif_id = EXCLUDED.pair_onvif_id,
          updated_at = now()
      WHERE EXCLUDED.revision > node_state_projection.revision;
      """, conn, tx);
    AddProjectionParameters(cmd, record, deliverySession);
    var rows = await cmd.ExecuteNonQueryAsync(ct);
    return rows > 0;
  }

  private static void AddProjectionParameters(
    NpgsqlCommand cmd, ProtoState.StateRecord record, ulong deliverySession)
  {
    cmd.Parameters.AddWithValue(record.SourceId);
    cmd.Parameters.AddWithValue(record.Kind);
    cmd.Parameters.AddWithValue(record.StateKey);
    cmd.Parameters.AddWithValue((long)record.Seq);
    cmd.Parameters.AddWithValue(record.Deleted);
    cmd.Parameters.AddWithValue(NpgsqlDbType.Bytea, record.Payload.ToByteArray());
    cmd.Parameters.AddWithValue(record.PayloadSha256);
    cmd.Parameters.AddWithValue(record.SourceVersion ?? string.Empty);
    cmd.Parameters.AddWithValue(record.DeviceEpoch ?? string.Empty);
    cmd.Parameters.AddWithValue((long)record.DeviceSeq);
    cmd.Parameters.AddWithValue(record.SourceTime.ToDateTime());
    cmd.Parameters.AddWithValue((long)record.AssignmentRevision);
    cmd.Parameters.AddWithValue(record.PairServerId ?? string.Empty);
    cmd.Parameters.AddWithValue(record.PairFsId ?? string.Empty);
    cmd.Parameters.AddWithValue(record.PairOnvifId ?? string.Empty);
    cmd.Parameters.AddWithValue(record.Producer ?? string.Empty);
    cmd.Parameters.AddWithValue(record.MembershipId);
    cmd.Parameters.AddWithValue((long)deliverySession);
  }

  public async Task<ProtoState.StateOperationStatus> DeliverSnapshotPageAsync(
    ProtoState.StateSnapshotPage page, CancellationToken ct)
  {
    try
    {
      StateRules.ValidateSnapshotPage(page);
    }
    catch (InvalidDataException ex)
    {
      return Fail(ex.Message);
    }
    await using var conn = await dataSource.OpenConnectionAsync(ct);
    await using var tx = await conn.BeginTransactionAsync(ct);

    await using (var header = new NpgsqlCommand("""
      INSERT INTO node_state_snapshot_inbox
        (snapshot_id, source_id, membership_id, boundary_seq, total_pages, total_entries,
         digest_sha256, delivery_session_number)
      VALUES ($1, $2, $3, $4, $5, $6, $7, $8)
      ON CONFLICT (snapshot_id) DO NOTHING;
      """, conn, tx))
    {
      header.Parameters.AddWithValue(page.SnapshotId);
      header.Parameters.AddWithValue(page.SourceId);
      header.Parameters.AddWithValue(page.MembershipId);
      header.Parameters.AddWithValue((long)page.BoundarySeq);
      header.Parameters.AddWithValue((int)page.TotalPages);
      header.Parameters.AddWithValue((long)page.TotalEntries);
      header.Parameters.AddWithValue(page.DigestSha256);
      header.Parameters.AddWithValue((long)page.DeliverySessionNumber);
      await header.ExecuteNonQueryAsync(ct);
    }
    string sourceId, membershipId, digest;
    long boundary, totalEntries;
    int totalPages;
    await using (var check = new NpgsqlCommand("""
      SELECT source_id, membership_id, boundary_seq, total_pages, total_entries, digest_sha256
      FROM node_state_snapshot_inbox
      WHERE snapshot_id = $1
      FOR UPDATE;
      """, conn, tx))
    {
      check.Parameters.AddWithValue(page.SnapshotId);
      await using var reader = await check.ExecuteReaderAsync(ct);
      await reader.ReadAsync(ct);
      sourceId = reader.GetString(0);
      membershipId = reader.GetString(1);
      boundary = reader.GetInt64(2);
      totalPages = reader.GetInt32(3);
      totalEntries = reader.GetInt64(4);
      digest = reader.GetString(5);
    }
    if (!string.Equals(sourceId, page.SourceId, StringComparison.Ordinal) ||
        !string.Equals(membershipId, page.MembershipId, StringComparison.Ordinal) ||
        boundary != (long)page.BoundarySeq || totalPages != (int)page.TotalPages ||
        totalEntries != (long)page.TotalEntries ||
        !string.Equals(digest, page.DigestSha256, StringComparison.Ordinal))
    {
      await tx.RollbackAsync(ct);
      return Fail("snapshot page descriptor does not match the staged snapshot");
    }

    if (page.PageIndex == 0)
    {
      // A new snapshot replaces any unfinished snapshot from the same source so abandoned pages
      // do not accumulate in the Site staging tables.
      await using var prune = new NpgsqlCommand("""
        DELETE FROM node_state_snapshot_inbox
        WHERE source_id = $1 AND snapshot_id <> $2;
        """, conn, tx);
      prune.Parameters.AddWithValue(sourceId);
      prune.Parameters.AddWithValue(page.SnapshotId);
      await prune.ExecuteNonQueryAsync(ct);
    }
    await using (var insert = new NpgsqlCommand("""
      INSERT INTO node_state_snapshot_inbox_page (snapshot_id, page_index, page_bytes)
      VALUES ($1, $2, $3)
      ON CONFLICT (snapshot_id, page_index) DO NOTHING;
      """, conn, tx))
    {
      insert.Parameters.AddWithValue(page.SnapshotId);
      insert.Parameters.AddWithValue((int)page.PageIndex);
      insert.Parameters.AddWithValue(NpgsqlDbType.Bytea, page.ToByteArray());
      await insert.ExecuteNonQueryAsync(ct);
    }

    if (!page.FinalPage)
    {
      await tx.CommitAsync(ct);
      return new ProtoState.StateOperationStatus { Success = true, Seq = page.BoundarySeq };
    }

    var records = new List<ProtoState.StateRecord>();
    var pagesSeen = 0;
    await using (var read = new NpgsqlCommand("""
      SELECT page_index, page_bytes FROM node_state_snapshot_inbox_page
      WHERE snapshot_id = $1
      ORDER BY page_index;
      """, conn, tx))
    {
      read.Parameters.AddWithValue(page.SnapshotId);
      await using var reader = await read.ExecuteReaderAsync(ct);
      while (await reader.ReadAsync(ct))
      {
        if (reader.GetInt32(0) != pagesSeen)
          break;
        var stored = ProtoState.StateSnapshotPage.Parser.ParseFrom(
          reader.GetFieldValue<byte[]>(1));
        records.AddRange(stored.Records);
        pagesSeen++;
      }
    }
    if (pagesSeen != totalPages || records.Count != (long)totalEntries)
    {
      await using (var drop = new NpgsqlCommand(
        "DELETE FROM node_state_snapshot_inbox WHERE snapshot_id = $1;", conn, tx))
      {
        drop.Parameters.AddWithValue(page.SnapshotId);
        await drop.ExecuteNonQueryAsync(ct);
      }
      await tx.CommitAsync(ct);
      return Fail($"snapshot is incomplete: {pagesSeen}/{totalPages} pages, " +
        $"{records.Count}/{totalEntries} entries");
    }
    var computed = StateRules.SnapshotDigest(records);
    if (!string.Equals(computed, digest, StringComparison.Ordinal))
    {
      await using (var drop = new NpgsqlCommand(
        "DELETE FROM node_state_snapshot_inbox WHERE snapshot_id = $1;", conn, tx))
      {
        drop.Parameters.AddWithValue(page.SnapshotId);
        await drop.ExecuteNonQueryAsync(ct);
      }
      await tx.CommitAsync(ct);
      return Fail("snapshot completeness digest mismatch");
    }

    foreach (var record in records)
    {
      if (!string.Equals(record.SourceId, sourceId, StringComparison.Ordinal))
      {
        await tx.RollbackAsync(ct);
        return Fail("snapshot record source does not match the snapshot");
      }
      await UpsertProjectionAsync(conn, tx, record, page.DeliverySessionNumber, ct);
    }
    if (boundary > 0)
    {
      await using (var temp = new NpgsqlCommand("""
        CREATE TEMP TABLE snapshot_keys_current (kind text NOT NULL, state_key text NOT NULL)
        ON COMMIT DROP;
        """, conn, tx))
        await temp.ExecuteNonQueryAsync(ct);
      foreach (var record in records)
      {
        await using var insertKey = new NpgsqlCommand(
          "INSERT INTO snapshot_keys_current (kind, state_key) VALUES ($1, $2) ON CONFLICT DO NOTHING;",
          conn, tx);
        insertKey.Parameters.AddWithValue(record.Kind);
        insertKey.Parameters.AddWithValue(record.StateKey);
        await insertKey.ExecuteNonQueryAsync(ct);
      }
      await using var remove = new NpgsqlCommand("""
        UPDATE node_state_projection p
        SET deleted = true,
            revision = $2,
            payload = ''::bytea,
            payload_sha256 = $3,
            received_at = now(),
            updated_at = now()
        WHERE p.source_id = $1 AND NOT p.deleted AND p.revision <= $2
          AND NOT EXISTS (
            SELECT 1 FROM snapshot_keys_current k
            WHERE k.kind = p.kind AND k.state_key = p.state_key);
        """, conn, tx);
      remove.Parameters.AddWithValue(sourceId);
      remove.Parameters.AddWithValue(boundary);
      remove.Parameters.AddWithValue(StateRules.Sha256OfEmpty);
      await remove.ExecuteNonQueryAsync(ct);
    }
    await using (var last = new NpgsqlCommand("""
      INSERT INTO node_state_last_snapshot
        (source_id, snapshot_id, boundary_seq, digest_sha256, applied_at)
      VALUES ($1, $2, $3, $4, now())
      ON CONFLICT (source_id) DO UPDATE
      SET snapshot_id = EXCLUDED.snapshot_id,
          boundary_seq = EXCLUDED.boundary_seq,
          digest_sha256 = EXCLUDED.digest_sha256,
          applied_at = now();
      """, conn, tx))
    {
      last.Parameters.AddWithValue(sourceId);
      last.Parameters.AddWithValue(page.SnapshotId);
      last.Parameters.AddWithValue(boundary);
      last.Parameters.AddWithValue(digest);
      await last.ExecuteNonQueryAsync(ct);
    }
    await using (var drop = new NpgsqlCommand(
      "DELETE FROM node_state_snapshot_inbox WHERE snapshot_id = $1;", conn, tx))
    {
      drop.Parameters.AddWithValue(page.SnapshotId);
      await drop.ExecuteNonQueryAsync(ct);
    }
    await tx.CommitAsync(ct);
    return new ProtoState.StateOperationStatus { Success = true, Seq = page.BoundarySeq };
  }

  public async Task<ProtoState.StateIngressStatus> GetIngressStatusAsync(
    string? sourceId, CancellationToken ct)
  {
    var status = new ProtoState.StateIngressStatus { SourceId = sourceId ?? string.Empty };
    await using var conn = await dataSource.OpenConnectionAsync(ct);
    await using (var cmd = new NpgsqlCommand("""
      SELECT COALESCE(count(*) FILTER (WHERE NOT deleted), 0),
             COALESCE(count(*) FILTER (WHERE deleted), 0),
             COALESCE(max(revision), 0)
      FROM node_state_projection
      WHERE ($1 = '' OR source_id = $1);
      """, conn))
    {
      cmd.Parameters.AddWithValue(sourceId ?? string.Empty);
      await using var reader = await cmd.ExecuteReaderAsync(ct);
      if (await reader.ReadAsync(ct))
      {
        status.ProjectedKeys = (ulong)reader.GetInt64(0);
        status.Tombstones = (ulong)reader.GetInt64(1);
        status.MaxSeq = (ulong)reader.GetInt64(2);
      }
    }
    await using (var pending = new NpgsqlCommand("""
      SELECT COALESCE(sum((SELECT count(*) FROM node_state_snapshot_inbox_page p
                           WHERE p.snapshot_id = s.snapshot_id)), 0)
      FROM node_state_snapshot_inbox s
      WHERE ($1 = '' OR s.source_id = $1);
      """, conn))
    {
      pending.Parameters.AddWithValue(sourceId ?? string.Empty);
      status.PendingSnapshotPages = (ulong)Convert.ToInt64(await pending.ExecuteScalarAsync(ct));
    }
    await using (var last = new NpgsqlCommand("""
      SELECT snapshot_id, boundary_seq, digest_sha256
      FROM node_state_last_snapshot
      WHERE ($1 = '' OR source_id = $1)
      ORDER BY applied_at DESC
      LIMIT 1;
      """, conn))
    {
      last.Parameters.AddWithValue(sourceId ?? string.Empty);
      await using var reader = await last.ExecuteReaderAsync(ct);
      if (await reader.ReadAsync(ct))
      {
        status.LastSnapshotId = reader.GetString(0);
        status.LastSnapshotBoundarySeq = (ulong)reader.GetInt64(1);
        status.LastSnapshotDigest = reader.GetString(2);
      }
    }
    return status;
  }

  /// <summary>One live source row, used locally (for example the outbound queue pressure signal).</summary>
  public async Task<ProtoState.StateRecord?> ReadLiveStateAsync(
    string kind, string stateKey, CancellationToken ct)
  {
    await using var conn = await dataSource.OpenConnectionAsync(ct);
    await using var cmd = new NpgsqlCommand("""
      SELECT source_id, revision, membership_id, producer, kind, state_key, deleted,
             payload, payload_sha256, source_version, device_epoch, device_seq,
             source_time, assignment_revision, pair_server_id, pair_fs_id, pair_onvif_id
      FROM node_state
      WHERE kind = $1 AND state_key = $2 AND NOT deleted
      ORDER BY revision DESC
      LIMIT 1;
      """, conn);
    cmd.Parameters.AddWithValue(kind);
    cmd.Parameters.AddWithValue(stateKey);
    await using var reader = await cmd.ExecuteReaderAsync(ct);
    return await reader.ReadAsync(ct) ? ReadStateRow(reader) : null;
  }

  /// <summary>Live projection rows selected by kind and structured keys (and optional source).</summary>
  public async Task<List<ProjectedNodeState>> ReadProjectionAsync(
    string kind, IReadOnlyCollection<string> stateKeys, string? sourceId, CancellationToken ct)
  {
    if (stateKeys.Count == 0)
      return [];
    await using var conn = await dataSource.OpenConnectionAsync(ct);
    await using var cmd = new NpgsqlCommand("""
      SELECT source_id, kind, state_key, revision, deleted, payload, payload_sha256,
             source_version, device_epoch, device_seq, source_time, received_at,
             membership_id, producer, source_session_number, delivery_session_number,
             assignment_revision, pair_server_id, pair_fs_id, pair_onvif_id
      FROM node_state_projection
      WHERE kind = $1 AND NOT deleted
        AND ($2 = '' OR source_id = $2)
        AND state_key = ANY($3::text[])
      ORDER BY source_id, state_key;
      """, conn);
    cmd.Parameters.AddWithValue(kind);
    cmd.Parameters.AddWithValue(sourceId ?? string.Empty);
    cmd.Parameters.Add(new NpgsqlParameter
    {
      Value = stateKeys.ToArray(),
      NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text,
    });
    var result = new List<ProjectedNodeState>();
    await using var reader = await cmd.ExecuteReaderAsync(ct);
    while (await reader.ReadAsync(ct))
      result.Add(ReadProjected(reader));
    return result;
  }

  public async Task<ProjectedNodeState?> ReadLatestProjectionAsync(
    string kind, string stateKey, CancellationToken ct)
  {
    var rows = await ReadProjectionAsync(kind, [stateKey], null, ct);
    return rows.Count == 0 ? null : rows[0];
  }

  /// <summary>Most recently received live projection row of one kind, optionally for one source.</summary>
  public async Task<ProjectedNodeState?> ReadLatestProjectionByKindAsync(
    string kind, string? sourceId, CancellationToken ct)
  {
    await using var conn = await dataSource.OpenConnectionAsync(ct);
    await using var cmd = new NpgsqlCommand("""
      SELECT source_id, kind, state_key, revision, deleted, payload, payload_sha256,
             source_version, device_epoch, device_seq, source_time, received_at,
             membership_id, producer, source_session_number, delivery_session_number,
             assignment_revision, pair_server_id, pair_fs_id, pair_onvif_id
      FROM node_state_projection
      WHERE kind = $1 AND NOT deleted
        AND ($2 = '' OR source_id = $2)
      ORDER BY received_at DESC, revision DESC
      LIMIT 1;
      """, conn);
    cmd.Parameters.AddWithValue(kind);
    cmd.Parameters.AddWithValue(sourceId ?? string.Empty);
    await using var reader = await cmd.ExecuteReaderAsync(ct);
    return await reader.ReadAsync(ct) ? ReadProjected(reader) : null;
  }

  private static ProtoState.StateRecord ReadRecord(NpgsqlDataReader reader)
  {
    var deleted = reader.GetBoolean(6);
    var payload = reader.GetFieldValue<byte[]>(7);
    return new ProtoState.StateRecord
    {
      SourceId = reader.GetString(0),
      Seq = (ulong)reader.GetInt64(1),
      MembershipId = reader.GetString(2),
      Producer = reader.GetString(3),
      Kind = reader.GetString(4),
      StateKey = reader.GetString(5),
      Deleted = deleted,
      Payload = ByteString.CopyFrom(payload),
      PayloadSha256 = reader.GetString(8),
      SourceVersion = reader.GetString(9),
      DeviceEpoch = reader.GetString(10),
      DeviceSeq = (ulong)reader.GetInt64(11),
      SourceTime = StateRules.ToTimestamp(
        DateTime.SpecifyKind(reader.GetDateTime(12), DateTimeKind.Utc)),
      AssignmentRevision = (ulong)reader.GetInt64(13),
      PairServerId = reader.GetString(14),
      PairFsId = reader.GetString(15),
      PairOnvifId = reader.GetString(16),
    };
  }

  private static ProtoState.StateRecord ReadStateRow(NpgsqlDataReader reader)
  {
    var deleted = reader.GetBoolean(6);
    var payload = reader.GetFieldValue<byte[]>(7);
    return new ProtoState.StateRecord
    {
      SourceId = reader.GetString(0),
      Seq = (ulong)reader.GetInt64(1),
      MembershipId = reader.GetString(2),
      Producer = reader.GetString(3),
      Kind = reader.GetString(4),
      StateKey = reader.GetString(5),
      Deleted = deleted,
      Payload = ByteString.CopyFrom(payload),
      PayloadSha256 = reader.GetString(8),
      SourceVersion = reader.GetString(9),
      DeviceEpoch = reader.GetString(10),
      DeviceSeq = (ulong)reader.GetInt64(11),
      SourceTime = StateRules.ToTimestamp(
        DateTime.SpecifyKind(reader.GetDateTime(12), DateTimeKind.Utc)),
      AssignmentRevision = (ulong)reader.GetInt64(13),
      PairServerId = reader.GetString(14),
      PairFsId = reader.GetString(15),
      PairOnvifId = reader.GetString(16),
    };
  }

  private static ProjectedNodeState ReadProjected(NpgsqlDataReader reader) =>
    new(
      SourceId: reader.GetString(0),
      Kind: reader.GetString(1),
      StateKey: reader.GetString(2),
      Revision: (ulong)reader.GetInt64(3),
      Payload: reader.GetFieldValue<byte[]>(5),
      PayloadSha256: reader.GetString(6),
      SourceVersion: reader.GetString(7),
      DeviceEpoch: reader.GetString(8),
      DeviceSeq: (ulong)reader.GetInt64(9),
      SourceTime: DateTime.SpecifyKind(reader.GetDateTime(10), DateTimeKind.Utc),
      ReceivedAt: DateTime.SpecifyKind(reader.GetDateTime(11), DateTimeKind.Utc),
      MembershipId: reader.GetString(12),
      Producer: reader.GetString(13),
      SourceSessionNumber: (ulong)reader.GetInt64(14),
      DeliverySessionNumber: (ulong)reader.GetInt64(15),
      AssignmentRevision: (ulong)reader.GetInt64(16),
      PairServerId: reader.GetString(17),
      PairFsId: reader.GetString(18),
      PairOnvifId: reader.GetString(19))
    {
      Deleted = false,
    };

  private static ProtoState.StateOperationStatus Fail(string detail) =>
    new() { Success = false, Detail = detail };

  private static Task<ProtoState.StateOperationStatus> FailTask(string detail) =>
    Task.FromResult(Fail(detail));
}

public sealed record ProjectedNodeState(
  string SourceId,
  string Kind,
  string StateKey,
  ulong Revision,
  byte[] Payload,
  string PayloadSha256,
  string SourceVersion,
  string DeviceEpoch,
  ulong DeviceSeq,
  DateTime SourceTime,
  DateTime ReceivedAt,
  string MembershipId,
  string Producer,
  ulong SourceSessionNumber,
  ulong DeliverySessionNumber,
  ulong AssignmentRevision,
  string PairServerId,
  string PairFsId,
  string PairOnvifId)
{
  public bool Deleted { get; init; }

  /// <summary>
  /// Age of the projection row measured by the Site's receive time, not the source device clock.
  /// Freshness rules from contract 47 apply to this elapsed time (heartbeat 15 s, three misses
  /// stale), never to a camera's own timestamp.
  /// </summary>
  public TimeSpan AgeAt(DateTime nowUtc) => nowUtc - ReceivedAt;

  public bool IsFreshAt(DateTime nowUtc, TimeSpan staleAfter) => AgeAt(nowUtc) <= staleAfter;
}
