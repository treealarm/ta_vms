using Npgsql;
using NpgsqlTypes;
using VmsJournal;

namespace VmsFs;

/// <summary>One row of <c>source_outages</c>, as the rest of VmsFs needs it.</summary>
public sealed record SourceOutage(
  Guid OutageUid,
  string CameraId,
  string StreamName,
  DateTime StartedTs,
  DateTime? EndedTs,
  string Cause,
  string State,
  long FilledMs,
  int Attempts,
  string Message,
  long Revision = 1);

/// <summary>
/// Reads and writes the outage intervals derived from source heartbeats.
/// </summary>
/// <remarks>
/// Raw SQL rather than EF here for the same reason <see cref="ClipStorage"/> uses it: every write is
/// an upsert keyed on <c>(camera_id, stream_name, started_ts)</c>, which EF cannot express.
/// </remarks>
public sealed class SourceOutageStore(NpgsqlDataSource dataSource, OutboundJournal? outbound = null)
{
  private readonly OutboundJournal? _outbound = outbound;

  private const string OutageColumns =
    "outage_uid, camera_id::text, stream_name, started_ts, ended_ts, cause, state, filled_ms, attempts, message, revision";

  private async Task RecordSnapshotAsync(
    NpgsqlConnection conn, NpgsqlTransaction tx, OutboundSourceContext? context,
    Guid outageUid, CancellationToken ct)
  {
    if (context is null || _outbound is null)
      return;
    SourceOutage? row = null;
    await using (var cmd = new NpgsqlCommand($"""
      SELECT {OutageColumns} FROM source_outages WHERE outage_uid = $1;
      """, conn, tx))
    {
      cmd.Parameters.AddWithValue(outageUid);
      await using var reader = await cmd.ExecuteReaderAsync(ct);
      if (await reader.ReadAsync(ct))
        row = ReadOutage(reader);
    }
    if (row is null)
      return;
    await _outbound.RecordOutageAsync(conn, tx, context, new SourceOutageSnapshot(
      row.OutageUid.ToString("D"),
      row.CameraId,
      row.StreamName,
      DateTime.SpecifyKind(row.StartedTs, DateTimeKind.Utc),
      row.EndedTs is { } ended ? DateTime.SpecifyKind(ended, DateTimeKind.Utc) : null,
      row.Cause,
      row.State,
      row.FilledMs,
      row.Attempts,
      row.Message,
      row.Revision), ct);
  }

  private async Task<OutboundSourceContext?> ResolveContextAsync(string cameraId, CancellationToken ct) =>
    _outbound is null ? null : await _outbound.TryResolveContextAsync(cameraId, ct);

  /// <summary>
  /// Opens an outage, or extends the previous one when the source was only briefly alive between
  /// them. Returns the row's start, which the caller uses as the interval's identity.
  /// </summary>
  /// <remarks>
  /// The coalescing is not cosmetic: a camera flapping every 20 s past a 15 s threshold would
  /// otherwise mint some 4000 rows a day on its own. A blink shorter than the grace window is not a
  /// recovery, and treating it as one makes the table unbounded and the operator's view unreadable.
  /// </remarks>
  public async Task<DateTime> OpenAsync(
    string cameraId,
    string streamName,
    DateTime startedTs,
    string cause,
    TimeSpan coalesceWindow,
    CancellationToken ct)
  {
    var context = await ResolveContextAsync(cameraId, ct);
    await using var conn = await dataSource.OpenConnectionAsync(ct);
    await using var tx = await conn.BeginTransactionAsync(ct);

    Guid? changedUid = null;
    DateTime resultStarted = startedTs;
    await using (var find = new NpgsqlCommand("""
      SELECT outage_uid, started_ts FROM source_outages
      WHERE camera_id = $1::uuid AND stream_name = $2
        AND ended_ts IS NOT NULL
        AND ended_ts >= $3 - $5::interval
      ORDER BY started_ts DESC
      LIMIT 1
      FOR UPDATE;
      """, conn, tx))
    {
      find.Parameters.AddWithValue(NpgsqlDbType.Text, cameraId);
      find.Parameters.AddWithValue(NpgsqlDbType.Text, streamName);
      find.Parameters.AddWithValue(NpgsqlDbType.TimestampTz, startedTs);
      find.Parameters.AddWithValue(NpgsqlDbType.Text, cause);
      find.Parameters.AddWithValue(NpgsqlDbType.Interval, coalesceWindow);
      await using var reader = await find.ExecuteReaderAsync(ct);
      if (await reader.ReadAsync(ct))
      {
        var uid = reader.GetGuid(0);
        resultStarted = DateTime.SpecifyKind(reader.GetDateTime(1), DateTimeKind.Utc);
        await reader.CloseAsync();
        await using var reopen = new NpgsqlCommand("""
          UPDATE source_outages
          SET ended_ts = NULL, revision = revision + 1
          WHERE outage_uid = $1;
          """, conn, tx);
        reopen.Parameters.AddWithValue(NpgsqlDbType.Uuid, uid);
        await reopen.ExecuteNonQueryAsync(ct);
        changedUid = uid;
      }
    }

    if (changedUid is null)
    {
      await using var insert = new NpgsqlCommand("""
        INSERT INTO source_outages (camera_id, stream_name, started_ts, cause)
        VALUES ($1::uuid, $2, $3, $4)
        ON CONFLICT (camera_id, stream_name, started_ts) DO NOTHING
        RETURNING outage_uid, started_ts;
        """, conn, tx);
      insert.Parameters.AddWithValue(NpgsqlDbType.Text, cameraId);
      insert.Parameters.AddWithValue(NpgsqlDbType.Text, streamName);
      insert.Parameters.AddWithValue(NpgsqlDbType.TimestampTz, startedTs);
      insert.Parameters.AddWithValue(NpgsqlDbType.Text, cause);
      await using var reader = await insert.ExecuteReaderAsync(ct);
      if (await reader.ReadAsync(ct))
      {
        changedUid = reader.GetGuid(0);
        resultStarted = DateTime.SpecifyKind(reader.GetDateTime(1), DateTimeKind.Utc);
      }
      else
      {
        // Same instant already present: keep the existing identity without inventing a change.
        await reader.CloseAsync();
        await using var existing = new NpgsqlCommand("""
          SELECT started_ts FROM source_outages
          WHERE camera_id = $1::uuid AND stream_name = $2 AND started_ts = $3;
          """, conn, tx);
        existing.Parameters.AddWithValue(NpgsqlDbType.Text, cameraId);
        existing.Parameters.AddWithValue(NpgsqlDbType.Text, streamName);
        existing.Parameters.AddWithValue(NpgsqlDbType.TimestampTz, startedTs);
        var value = await existing.ExecuteScalarAsync(ct);
        if (value is DateTime dt)
          resultStarted = DateTime.SpecifyKind(dt, DateTimeKind.Utc);
      }
    }

    if (changedUid is { } uidChanged)
      await RecordSnapshotAsync(conn, tx, context, uidChanged, ct);
    await tx.CommitAsync(ct);
    return resultStarted;
  }

  /// <summary>Closes the open interval of a stream. No-op when nothing is open.</summary>
  public async Task CloseAsync(string cameraId, string streamName, DateTime endedTs, CancellationToken ct)
  {
    var context = await ResolveContextAsync(cameraId, ct);
    await using var conn = await dataSource.OpenConnectionAsync(ct);
    await using var tx = await conn.BeginTransactionAsync(ct);
    var changed = new List<Guid>();
    await using (var cmd = new NpgsqlCommand("""
      -- An interval can never end before it began. The two boundaries come from different reports,
      -- and one of them being stale must not produce a row that reads backwards.
      UPDATE source_outages
      SET ended_ts = GREATEST($3, started_ts), revision = revision + 1
      WHERE camera_id = $1::uuid AND stream_name = $2 AND ended_ts IS NULL
      RETURNING outage_uid;
      """, conn, tx))
    {
      cmd.Parameters.AddWithValue(NpgsqlDbType.Text, cameraId);
      cmd.Parameters.AddWithValue(NpgsqlDbType.Text, streamName);
      cmd.Parameters.AddWithValue(NpgsqlDbType.TimestampTz, endedTs);
      await using var reader = await cmd.ExecuteReaderAsync(ct);
      while (await reader.ReadAsync(ct))
        changed.Add(reader.GetGuid(0));
    }
    foreach (var uid in changed)
      await RecordSnapshotAsync(conn, tx, context, uid, ct);
    await tx.CommitAsync(ct);
  }

  /// <summary>
  /// Puts closed gaps back into automation after the coverage they were judged against shrank.
  /// </summary>
  /// <remarks>
  /// "Filled" is terminal on purpose — nothing rescans the whole history. But the verdict is only
  /// as good as what the archive claimed at the time, and finishing a clip left open by a crash
  /// removes the minute it was assumed to cover. A gap judged against that assumption has to be
  /// judged again, or the footage behind it is never fetched.
  /// </remarks>
  public async Task<int> ReopenFilledAsync(
    string cameraId, string streamName, DateTime from, DateTime to, CancellationToken ct)
  {
    var context = await ResolveContextAsync(cameraId, ct);
    await using var conn = await dataSource.OpenConnectionAsync(ct);
    await using var tx = await conn.BeginTransactionAsync(ct);
    var changed = new List<Guid>();
    await using (var cmd = new NpgsqlCommand("""
      UPDATE source_outages
      SET state = 'open', next_retry_ts = NULL, message = '', revision = revision + 1
      WHERE camera_id = $1::uuid AND stream_name = $2
        AND state = 'filled'
        AND started_ts < $4
        AND COALESCE(ended_ts, now()) > $3
      RETURNING outage_uid;
      """, conn, tx))
    {
      cmd.Parameters.AddWithValue(NpgsqlDbType.Text, cameraId);
      cmd.Parameters.AddWithValue(NpgsqlDbType.Text, streamName);
      cmd.Parameters.AddWithValue(NpgsqlDbType.TimestampTz, from);
      cmd.Parameters.AddWithValue(NpgsqlDbType.TimestampTz, to);
      await using var reader = await cmd.ExecuteReaderAsync(ct);
      while (await reader.ReadAsync(ct))
        changed.Add(reader.GetGuid(0));
    }
    foreach (var uid in changed)
      await RecordSnapshotAsync(conn, tx, context, uid, ct);
    await tx.CommitAsync(ct);
    return changed.Count;
  }

  /// <summary>
  /// Moves the start of the open interval forward to where the archive actually stops.
  /// </summary>
  /// <remarks>
  /// This corrects a provisional boundary, it does not track progress. A row opened because a media
  /// server fell silent begins at the last heartbeat, which on a crash is up to one heartbeat period
  /// older than the last frame that reached the disk — the clip being written at that moment was
  /// still unmeasured. Once it has been finished from its own fragments the archive can say where
  /// recording really stopped, and leaving the earlier guess in place would claim a hole over
  /// footage that is right there and have it pulled from the camera again.
  /// </remarks>
  public async Task<int> AdvanceOpenStartAsync(
    string cameraId, string streamName, DateTime startedTs, CancellationToken ct)
  {
    var context = await ResolveContextAsync(cameraId, ct);
    await using var conn = await dataSource.OpenConnectionAsync(ct);
    await using var tx = await conn.BeginTransactionAsync(ct);
    Guid? changed = null;
    await using (var cmd = new NpgsqlCommand("""
      UPDATE source_outages o SET started_ts = $3, revision = revision + 1
      WHERE o.camera_id = $1::uuid AND o.stream_name = $2
        AND o.ended_ts IS NULL
        AND o.started_ts < $3
        -- (camera, stream, start) is unique, and a closed row may already sit on that instant.
        AND NOT EXISTS (
          SELECT 1 FROM source_outages c
          WHERE c.camera_id = $1::uuid AND c.stream_name = $2 AND c.started_ts = $3)
      RETURNING o.outage_uid;
      """, conn, tx))
    {
      cmd.Parameters.AddWithValue(NpgsqlDbType.Text, cameraId);
      cmd.Parameters.AddWithValue(NpgsqlDbType.Text, streamName);
      cmd.Parameters.AddWithValue(NpgsqlDbType.TimestampTz, startedTs);
      var value = await cmd.ExecuteScalarAsync(ct);
      if (value is Guid uid)
        changed = uid;
    }
    if (changed is { } uidChanged)
      await RecordSnapshotAsync(conn, tx, context, uidChanged, ct);
    await tx.CommitAsync(ct);
    return changed is null ? 0 : 1;
  }

  /// <summary>
  /// Writes an interval that is already over, reconstructed from the archive after the fact.
  /// </summary>
  /// <remarks>
  /// Deliberately not <see cref="OpenAsync"/>: that one coalesces with whatever ended recently,
  /// which is right for an outage happening now and wrong for one being filled in behind it — the
  /// newest row would be reopened and handed this interval's identity.
  ///
  /// Degenerate rows inside the span are dropped on the way. Nothing legitimate is shorter than the
  /// grace window, so an interval measured in microseconds never happened: it is the residue of a
  /// sweep that raced a media server coming back, and leaving it beside the real one tells the
  /// operator the node went down twice. Open rows are never touched — a NULL end makes the
  /// comparison NULL, which is not true.
  /// </remarks>
  public async Task<bool> RecordRecoveredAsync(
    string cameraId, string streamName, DateTime startedTs, DateTime endedTs, string cause,
    CancellationToken ct)
  {
    var context = await ResolveContextAsync(cameraId, ct);
    await using var conn = await dataSource.OpenConnectionAsync(ct);
    await using var tx = await conn.BeginTransactionAsync(ct);

    var dropped = new List<(Guid Uid, long Revision)>();
    await using (var delete = new NpgsqlCommand("""
      DELETE FROM source_outages
      WHERE camera_id = $1::uuid AND stream_name = $2
        AND ended_ts - started_ts < interval '1 second'
        AND started_ts BETWEEN $3 AND $4
      RETURNING outage_uid, revision;
      """, conn, tx))
    {
      delete.Parameters.AddWithValue(NpgsqlDbType.Text, cameraId);
      delete.Parameters.AddWithValue(NpgsqlDbType.Text, streamName);
      delete.Parameters.AddWithValue(NpgsqlDbType.TimestampTz, startedTs);
      delete.Parameters.AddWithValue(NpgsqlDbType.TimestampTz, endedTs);
      await using var reader = await delete.ExecuteReaderAsync(ct);
      while (await reader.ReadAsync(ct))
        dropped.Add((reader.GetGuid(0), reader.GetInt64(1)));
    }

    if (context is not null && _outbound is not null)
    {
      foreach (var (uid, revision) in dropped)
        await _outbound.RecordTombstoneAsync(
          conn, tx, context, JournalFactKinds.SourceOutage, uid, "merged", revision, ct);
    }

    Guid? insertedUid = null;
    await using (var insert = new NpgsqlCommand("""
      INSERT INTO source_outages (camera_id, stream_name, started_ts, ended_ts, cause)
      VALUES ($1::uuid, $2, $3, $4, $5)
      ON CONFLICT (camera_id, stream_name, started_ts) DO NOTHING
      RETURNING outage_uid;
      """, conn, tx))
    {
      insert.Parameters.AddWithValue(NpgsqlDbType.Text, cameraId);
      insert.Parameters.AddWithValue(NpgsqlDbType.Text, streamName);
      insert.Parameters.AddWithValue(NpgsqlDbType.TimestampTz, startedTs);
      insert.Parameters.AddWithValue(NpgsqlDbType.TimestampTz, endedTs);
      insert.Parameters.AddWithValue(NpgsqlDbType.Text, cause);
      var value = await insert.ExecuteScalarAsync(ct);
      if (value is Guid uid)
        insertedUid = uid;
    }
    if (insertedUid is { } newUid)
      await RecordSnapshotAsync(conn, tx, context, newUid, ct);

    await tx.CommitAsync(ct);
    return insertedUid is not null;
  }

  /// <summary>Streams that are silent right now — the tracker's state after a restart.</summary>
  public async Task<List<(string CameraId, string StreamName)>> ListOpenAsync(CancellationToken ct)
  {
    await using var cmd = dataSource.CreateCommand(
      "SELECT camera_id::text, stream_name FROM source_outages WHERE ended_ts IS NULL;");
    var result = new List<(string, string)>();
    await using var reader = await cmd.ExecuteReaderAsync(ct);
    while (await reader.ReadAsync(ct))
      result.Add((reader.GetString(0), reader.GetString(1)));
    return result;
  }

  /// <summary>
  /// Last clip end for a stream — the only honest interval start after a node-wide restart, when
  /// no in-memory last-frame timestamp survived. The archive stopped exactly there.
  /// </summary>
  /// <param name="startedBefore">
  /// Only clips that began before this moment. Without the bound the answer includes recordings the
  /// stream made *after* the outage — the new run's first clip, for one — and using that as "when
  /// recording stopped" pushes the start of the gap past its own end. Strictly before, because the
  /// caller passes the first frame of the run that came back and the segment that run opened starts
  /// on exactly that frame: including it would return an end past the outage and the archive-derived
  /// boundary would be thrown away.
  /// </param>
  public async Task<DateTime?> LastClipEndAsync(
    string cameraId, string streamName, DateTime startedBefore, CancellationToken ct)
  {
    await using var cmd = dataSource.CreateCommand("""
      SELECT MAX(COALESCE(end_ts, start_ts)) FROM clips
      WHERE camera_id = $1::uuid AND stream_name = $2 AND start_ts < $3;
      """);
    cmd.Parameters.AddWithValue(NpgsqlDbType.Text, cameraId);
    cmd.Parameters.AddWithValue(NpgsqlDbType.Text, streamName);
    cmd.Parameters.AddWithValue(NpgsqlDbType.TimestampTz, startedBefore);
    var value = await cmd.ExecuteScalarAsync(ct);
    return value is DateTime dt ? dt : null;
  }

  /// <summary>
  /// When the archive resumed after <paramref name="after"/> — the start of the next clip.
  /// </summary>
  /// <remarks>
  /// For a media server that died and came back, this is the honest end of the hole: the moment
  /// recording actually resumed, not the moment packets started arriving again. The first frames
  /// after a reconnect are not written until a keyframe turns up, and nothing before it exists to
  /// play.
  /// </remarks>
  public async Task<DateTime?> FirstClipStartAfterAsync(
    string cameraId, string streamName, DateTime after, CancellationToken ct)
  {
    await using var cmd = dataSource.CreateCommand("""
      SELECT MIN(start_ts) FROM clips
      WHERE camera_id = $1::uuid AND stream_name = $2 AND start_ts > $3;
      """);
    cmd.Parameters.AddWithValue(NpgsqlDbType.Text, cameraId);
    cmd.Parameters.AddWithValue(NpgsqlDbType.Text, streamName);
    cmd.Parameters.AddWithValue(NpgsqlDbType.TimestampTz, after);
    var value = await cmd.ExecuteScalarAsync(ct);
    return value is DateTime dt ? dt : null;
  }

  public async Task<List<SourceOutage>> ListAsync(
    string? cameraId, DateTime? fromTs, DateTime? toTs, int limit, CancellationToken ct,
    Guid? outageUid = null, IReadOnlyCollection<string>? cameraIds = null)
  {
    Guid[]? allowed = null;
    if (cameraIds is { Count: > 0 })
    {
      allowed = cameraIds
        .Where(id => Guid.TryParse(id, out _))
        .Select(Guid.Parse)
        .Distinct()
        .ToArray();
    }

    await using var cmd = dataSource.CreateCommand("""
      SELECT outage_uid, camera_id::text, stream_name, started_ts, ended_ts, cause,
             state, filled_ms, attempts, message, revision
      FROM source_outages
      WHERE ($1::text IS NULL OR camera_id = $1::uuid)
        AND ($2::timestamptz IS NULL OR COALESCE(ended_ts, now()) >= $2)
        AND ($3::timestamptz IS NULL OR started_ts <= $3)
        AND ($5::uuid IS NULL OR outage_uid = $5)
        AND ($6::uuid[] IS NULL OR camera_id = ANY($6::uuid[]))
      ORDER BY started_ts DESC, outage_uid ASC
      LIMIT $4;
      """);
    cmd.Parameters.AddWithValue(NpgsqlDbType.Text, (object?)cameraId ?? DBNull.Value);
    cmd.Parameters.AddWithValue(NpgsqlDbType.TimestampTz, (object?)fromTs ?? DBNull.Value);
    cmd.Parameters.AddWithValue(NpgsqlDbType.TimestampTz, (object?)toTs ?? DBNull.Value);
    cmd.Parameters.AddWithValue(NpgsqlDbType.Integer, limit <= 0 ? 200 : limit);
    cmd.Parameters.AddWithValue(NpgsqlDbType.Uuid, (object?)outageUid ?? DBNull.Value);
    cmd.Parameters.Add(new NpgsqlParameter
    {
      Value = (object?)allowed ?? DBNull.Value,
      NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid,
    });

    var result = new List<SourceOutage>();
    await using var reader = await cmd.ExecuteReaderAsync(ct);
    while (await reader.ReadAsync(ct))
      result.Add(ReadOutage(reader));
    return result;
  }

  private static SourceOutage ReadOutage(NpgsqlDataReader reader) => new(
    reader.GetGuid(0),
    reader.GetString(1),
    reader.GetString(2),
    reader.GetDateTime(3),
    reader.IsDBNull(4) ? null : reader.GetDateTime(4),
    reader.GetString(5),
    reader.GetString(6),
    reader.GetInt64(7),
    reader.GetInt32(8),
    reader.GetString(9),
    reader.GetInt64(10));

  /// <summary>
  /// Closed gaps that are still worth trying, oldest first. The camera holds about an hour, so a
  /// backlog is worked from the oldest end — that is the part about to disappear.
  /// </summary>
  /// <param name="settledBefore">
  /// Only gaps that ended before this. A camera does not offer a just-recorded stretch for replay
  /// immediately; asking too early returns nothing and burns an attempt.
  /// </param>
  /// <param name="abandonedBefore">
  /// A row still saying <c>filling</c> whose retry moment passed this long ago has no run behind it
  /// any more — the process that set it is gone. Without reclaiming those, a restart mid-pull takes
  /// the gap out of automation for good, since only open rows are ever selected.
  /// </param>
  public async Task<List<SourceOutage>> ListPendingAsync(
    DateTime settledBefore, DateTime notOlderThan, DateTime abandonedBefore, int limit,
    IReadOnlyCollection<(string CameraId, string StreamName)>? enabledStreams, CancellationToken ct)
  {
    Guid[]? allowedCameras = null;
    string[]? allowedStreams = null;
    if (enabledStreams is not null)
    {
      var pairs = enabledStreams
        .Select(p => (
          CameraId: Guid.TryParse(p.CameraId, out var id) ? id : (Guid?)null,
          StreamName: p.StreamName ?? string.Empty))
        .Where(p => p.CameraId.HasValue)
        .Select(p => (CameraId: p.CameraId!.Value, p.StreamName))
        .Distinct()
        .ToList();
      allowedCameras = pairs.Select(p => p.CameraId).ToArray();
      allowedStreams = pairs.Select(p => p.StreamName).ToArray();
    }

    await using var cmd = dataSource.CreateCommand("""
      SELECT outage_uid, camera_id::text, stream_name, started_ts, ended_ts, cause,
             state, filled_ms, attempts, message, revision
      FROM source_outages
      WHERE ended_ts IS NOT NULL
        AND ended_ts <= $1
        AND started_ts >= $2
        AND (
          (state = 'open' AND (next_retry_ts IS NULL OR next_retry_ts <= now()))
          OR (state = 'filling' AND next_retry_ts IS NOT NULL AND next_retry_ts <= $4)
        )
        AND ($5::uuid[] IS NULL OR (camera_id, stream_name) IN (
          SELECT c, s FROM unnest($5::uuid[], $6::text[]) AS allowed(c, s)))
      ORDER BY started_ts
      LIMIT $3;
      """);
    cmd.Parameters.AddWithValue(NpgsqlDbType.TimestampTz, settledBefore);
    cmd.Parameters.AddWithValue(NpgsqlDbType.TimestampTz, notOlderThan);
    cmd.Parameters.AddWithValue(NpgsqlDbType.Integer, limit <= 0 ? 10 : limit);
    cmd.Parameters.AddWithValue(NpgsqlDbType.TimestampTz, abandonedBefore);
    cmd.Parameters.Add(new NpgsqlParameter
    {
      Value = (object?)allowedCameras ?? DBNull.Value,
      NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid,
    });
    cmd.Parameters.Add(new NpgsqlParameter
    {
      Value = (object?)allowedStreams ?? DBNull.Value,
      NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text,
    });

    var result = new List<SourceOutage>();
    await using var reader = await cmd.ExecuteReaderAsync(ct);
    while (await reader.ReadAsync(ct))
      result.Add(ReadOutage(reader));
    return result;
  }

  /// <summary>Holds a gap back until <paramref name="retryAt"/>, so retries are spaced out.</summary>
  public async Task SetNextRetryAsync(Guid outageUid, DateTime retryAt, CancellationToken ct)
  {
    await using var cmd = dataSource.CreateCommand(
      "UPDATE source_outages SET next_retry_ts = $2 WHERE outage_uid = $1;");
    cmd.Parameters.AddWithValue(NpgsqlDbType.Uuid, outageUid);
    cmd.Parameters.AddWithValue(NpgsqlDbType.TimestampTz, retryAt);
    await cmd.ExecuteNonQueryAsync(ct);
  }

  /// <summary>
  /// Records the outcome of a restore attempt. Returns false when the row is gone (retention).
  /// </summary>
  public async Task<bool> UpdateOutcomeAsync(
    Guid outageUid, string state, long filledMs, int attempts, string message, CancellationToken ct)
  {
    string? cameraId = null;
    if (_outbound is not null)
    {
      await using var lookup = dataSource.CreateCommand(
        "SELECT camera_id::text FROM source_outages WHERE outage_uid = $1;");
      lookup.Parameters.AddWithValue(NpgsqlDbType.Uuid, outageUid);
      cameraId = await lookup.ExecuteScalarAsync(ct) as string;
    }
    var context = cameraId is null ? null : await ResolveContextAsync(cameraId, ct);

    await using var conn = await dataSource.OpenConnectionAsync(ct);
    await using var tx = await conn.BeginTransactionAsync(ct);
    bool updated;
    await using (var cmd = new NpgsqlCommand("""
      UPDATE source_outages
      SET state = $2, filled_ms = $3, attempts = $4, message = $5, revision = revision + 1
      WHERE outage_uid = $1
      RETURNING outage_uid;
      """, conn, tx))
    {
      cmd.Parameters.AddWithValue(NpgsqlDbType.Uuid, outageUid);
      cmd.Parameters.AddWithValue(NpgsqlDbType.Text, state);
      cmd.Parameters.AddWithValue(NpgsqlDbType.Bigint, filledMs);
      cmd.Parameters.AddWithValue(NpgsqlDbType.Integer, attempts);
      cmd.Parameters.AddWithValue(NpgsqlDbType.Text, message ?? string.Empty);
      updated = await cmd.ExecuteScalarAsync(ct) is not null;
    }
    if (updated)
      await RecordSnapshotAsync(conn, tx, context, outageUid, ct);
    await tx.CommitAsync(ct);
    return updated;
  }

  /// <summary>
  /// Removes closed intervals older than the retention window. Rows still open are never removed
  /// regardless of age: forgetting an outage that is happening right now would make the system
  /// report everything as healthy. State plays no part — an unpatched gap this old is unpatchable
  /// anyway, since the camera holds about an hour.
  /// </summary>
  public async Task<int> DeleteClosedOlderThanAsync(DateTime cutoffUtc, CancellationToken ct)
  {
    var contexts = new Dictionary<string, OutboundSourceContext?>(StringComparer.Ordinal);
    if (_outbound is not null)
    {
      await using var cameras = dataSource.CreateCommand(
        "SELECT DISTINCT camera_id::text FROM source_outages WHERE ended_ts IS NOT NULL AND ended_ts < $1;");
      cameras.Parameters.AddWithValue(NpgsqlDbType.TimestampTz, cutoffUtc);
      var ids = new List<string>();
      await using (var reader = await cameras.ExecuteReaderAsync(ct))
      {
        while (await reader.ReadAsync(ct))
          ids.Add(reader.GetString(0));
      }
      foreach (var id in ids)
        contexts[id] = await ResolveContextAsync(id, ct);
    }

    await using var conn = await dataSource.OpenConnectionAsync(ct);
    await using var tx = await conn.BeginTransactionAsync(ct);
    var deleted = new List<(Guid Uid, string CameraId, long Revision)>();
    await using (var cmd = new NpgsqlCommand("""
      DELETE FROM source_outages
      WHERE ended_ts IS NOT NULL AND ended_ts < $1
      RETURNING outage_uid, camera_id::text, revision;
      """, conn, tx))
    {
      cmd.Parameters.AddWithValue(NpgsqlDbType.TimestampTz, cutoffUtc);
      await using var reader = await cmd.ExecuteReaderAsync(ct);
      while (await reader.ReadAsync(ct))
        deleted.Add((reader.GetGuid(0), reader.GetString(1), reader.GetInt64(2)));
    }
    if (_outbound is not null)
    {
      foreach (var (uid, cameraId, revision) in deleted)
      {
        if (contexts.TryGetValue(cameraId, out var context) && context is not null)
          await _outbound.RecordTombstoneAsync(
            conn, tx, context, JournalFactKinds.SourceOutage, uid, "purged", revision, ct);
      }
    }
    await tx.CommitAsync(ct);
    return deleted.Count;
  }
}
