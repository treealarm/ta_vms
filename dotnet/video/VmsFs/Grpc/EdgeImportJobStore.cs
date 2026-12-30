using Npgsql;
using NpgsqlTypes;

namespace VmsFs;

/// <summary>One queued or running camera-side import.</summary>
public sealed record EdgeImportJob(
  Guid JobUid,
  string CameraId,
  string StreamName,
  DateTime RangeStart,
  DateTime RangeEnd,
  Guid? OutageUid,
  string State,
  int Attempts,
  string MediaJobId,
  string Message);

/// <summary>
/// The durable side of camera-side imports: what has been asked for, what is running, what is done.
/// </summary>
/// <remarks>
/// Raw SQL rather than EF for the same reason the rest of VmsFs uses it — claiming a job is a single
/// conditional UPDATE that must be atomic against every other runner, which EF cannot express.
/// </remarks>
public sealed class EdgeImportJobStore(NpgsqlDataSource dataSource)
{
  /// <summary>
  /// Queues a piece of a gap, or does nothing if that exact stretch is already queued or running.
  /// </summary>
  public async Task EnqueueAsync(
    string cameraId, string streamName, DateTime rangeStart, DateTime rangeEnd, Guid? outageUid,
    CancellationToken ct)
  {
    await using var cmd = dataSource.CreateCommand("""
      INSERT INTO edge_import_jobs
        (camera_id, stream_name, range_start_ts, range_end_ts, outage_uid)
      VALUES ($1::uuid, $2, $3, $4, $5)
      ON CONFLICT (camera_id, stream_name, range_start_ts, range_end_ts) DO UPDATE SET
        -- A finished job for the same stretch means it is being asked for again: the archive still
        -- lacks it, so the previous outcome is history and the row goes back into the queue.
        state       = CASE WHEN edge_import_jobs.state IN ('queued', 'running')
                        THEN edge_import_jobs.state ELSE 'queued' END,
        outage_uid  = COALESCE(EXCLUDED.outage_uid, edge_import_jobs.outage_uid),
        updated_ts  = now();
      """);
    cmd.Parameters.AddWithValue(NpgsqlDbType.Text, cameraId);
    cmd.Parameters.AddWithValue(NpgsqlDbType.Text, streamName ?? string.Empty);
    cmd.Parameters.AddWithValue(NpgsqlDbType.TimestampTz, rangeStart);
    cmd.Parameters.AddWithValue(NpgsqlDbType.TimestampTz, rangeEnd);
    cmd.Parameters.AddWithValue(NpgsqlDbType.Uuid, (object?)outageUid ?? DBNull.Value);
    await cmd.ExecuteNonQueryAsync(ct);
  }

  /// <summary>
  /// Takes the oldest runnable job for one of <paramref name="streams"/> and leases it, or returns
  /// null when there is nothing to do.
  /// </summary>
  /// <remarks>
  /// A job whose lease has expired is runnable again: the process that held it is gone. This is what
  /// makes a restart mid-pull recoverable — the work is a row, not a stack frame. Only the currently
  /// selected (camera, stream) pairs are claimable, so a job for a stream the camera no longer uses
  /// cannot run after the config changed.
  /// </remarks>
  public async Task<EdgeImportJob?> ClaimAsync(
    IReadOnlyCollection<(string CameraId, string StreamName)> streams,
    TimeSpan lease,
    CancellationToken ct)
  {
    var (cameras, streamNames) = PairArrays(streams);
    if (cameras.Length == 0)
      return null;

    await using var cmd = dataSource.CreateCommand("""
      UPDATE edge_import_jobs SET
        state       = 'running',
        lease_until = now() + $3::interval,
        attempts    = attempts + 1,
        updated_ts  = now()
      WHERE job_uid = (
        SELECT job_uid FROM edge_import_jobs
        WHERE EXISTS (
                SELECT 1
                FROM unnest($1::uuid[], $2::text[]) AS allowed(camera_id, stream_name)
                WHERE allowed.camera_id = edge_import_jobs.camera_id
                  AND allowed.stream_name = edge_import_jobs.stream_name)
          AND (state = 'queued'
               OR (state = 'running' AND (lease_until IS NULL OR lease_until <= now())))
        ORDER BY range_start_ts
        LIMIT 1
        FOR UPDATE SKIP LOCKED
      )
      RETURNING job_uid, camera_id::text, stream_name, range_start_ts, range_end_ts, outage_uid,
                state, attempts, media_job_id, message;
      """);
    cmd.Parameters.Add(new NpgsqlParameter
    {
      Value = cameras,
      NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid,
    });
    cmd.Parameters.Add(new NpgsqlParameter
    {
      Value = streamNames,
      NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text,
    });
    cmd.Parameters.AddWithValue(NpgsqlDbType.Interval, lease);

    await using var reader = await cmd.ExecuteReaderAsync(ct);
    if (!await reader.ReadAsync(ct))
      return null;

    return new EdgeImportJob(
      reader.GetGuid(0),
      reader.GetString(1),
      reader.GetString(2),
      reader.GetDateTime(3),
      reader.GetDateTime(4),
      reader.IsDBNull(5) ? null : reader.GetGuid(5),
      reader.GetString(6),
      reader.GetInt32(7),
      reader.GetString(8),
      reader.GetString(9));
  }

  private static (Guid[] Cameras, string[] Streams) PairArrays(
    IReadOnlyCollection<(string CameraId, string StreamName)> streams)
  {
    var valid = new List<(Guid Camera, string Stream)>();
    foreach (var pair in streams)
    {
      if (Guid.TryParse(pair.CameraId, out var camera))
        valid.Add((camera, pair.StreamName ?? string.Empty));
    }
    var distinct = valid.Distinct().ToArray();
    return (distinct.Select(p => p.Camera).ToArray(), distinct.Select(p => p.Stream).ToArray());
  }

  /// <summary>Remembers which media-server job is doing the work, so a resumed runner can find it.</summary>
  public async Task SetMediaJobAsync(Guid jobUid, string mediaJobId, CancellationToken ct)
  {
    await using var cmd = dataSource.CreateCommand(
      "UPDATE edge_import_jobs SET media_job_id = $2, updated_ts = now() WHERE job_uid = $1;");
    cmd.Parameters.AddWithValue(NpgsqlDbType.Uuid, jobUid);
    cmd.Parameters.AddWithValue(NpgsqlDbType.Text, mediaJobId ?? string.Empty);
    await cmd.ExecuteNonQueryAsync(ct);
  }

  /// <summary>Extends the lease of a job that is still being worked on.</summary>
  public async Task RenewAsync(Guid jobUid, TimeSpan lease, CancellationToken ct)
  {
    await using var cmd = dataSource.CreateCommand(
      "UPDATE edge_import_jobs SET lease_until = now() + $2::interval WHERE job_uid = $1;");
    cmd.Parameters.AddWithValue(NpgsqlDbType.Uuid, jobUid);
    cmd.Parameters.AddWithValue(NpgsqlDbType.Interval, lease);
    await cmd.ExecuteNonQueryAsync(ct);
  }

  public async Task FinishAsync(Guid jobUid, string state, string message, CancellationToken ct)
  {
    await using var cmd = dataSource.CreateCommand("""
      UPDATE edge_import_jobs
      SET state = $2, message = $3, lease_until = NULL, updated_ts = now()
      WHERE job_uid = $1;
      """);
    cmd.Parameters.AddWithValue(NpgsqlDbType.Uuid, jobUid);
    cmd.Parameters.AddWithValue(NpgsqlDbType.Text, state);
    cmd.Parameters.AddWithValue(NpgsqlDbType.Text, message ?? string.Empty);
    await cmd.ExecuteNonQueryAsync(ct);
  }

  /// <summary>Drops everything still outstanding for a gap the operator took charge of.</summary>
  public async Task<int> CancelForOutageAsync(Guid outageUid, CancellationToken ct)
  {
    await using var cmd = dataSource.CreateCommand("""
      UPDATE edge_import_jobs
      SET state = 'cancelled', lease_until = NULL, updated_ts = now()
      WHERE outage_uid = $1 AND state IN ('queued', 'running');
      """);
    cmd.Parameters.AddWithValue(NpgsqlDbType.Uuid, outageUid);
    return await cmd.ExecuteNonQueryAsync(ct);
  }

  /// <summary>
  /// Cancels queued or running jobs whose (camera, stream) pair is no longer selected for edge
  /// backfill on this node. After a camera moves away or its selected stream changes, old jobs
  /// would otherwise stay queued in this node's database forever, since no claim on this node will
  /// ever name that pair again.
  /// </summary>
  public async Task<int> CancelForStreamsNotInAsync(
    IReadOnlyCollection<(string CameraId, string StreamName)> streams,
    string message,
    CancellationToken ct)
  {
    var (cameras, streamNames) = PairArrays(streams);
    await using var cmd = dataSource.CreateCommand("""
      UPDATE edge_import_jobs
      SET state = 'cancelled', lease_until = NULL, message = $3, updated_ts = now()
      WHERE state IN ('queued', 'running')
        AND NOT EXISTS (
          SELECT 1
          FROM unnest($1::uuid[], $2::text[]) AS allowed(camera_id, stream_name)
          WHERE allowed.camera_id = edge_import_jobs.camera_id
            AND allowed.stream_name = edge_import_jobs.stream_name);
      """);
    cmd.Parameters.Add(new NpgsqlParameter
    {
      Value = cameras,
      NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid,
    });
    cmd.Parameters.Add(new NpgsqlParameter
    {
      Value = streamNames,
      NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text,
    });
    cmd.Parameters.AddWithValue(NpgsqlDbType.Text, message ?? string.Empty);
    return await cmd.ExecuteNonQueryAsync(ct);
  }

  /// <summary>Cancels every queued or running job of one camera before an assignment stop confirms.</summary>
  public async Task<int> CancelForCameraAsync(string cameraId, string message, CancellationToken ct)
  {
    await using var cmd = dataSource.CreateCommand("""
      UPDATE edge_import_jobs
      SET state = 'cancelled', lease_until = NULL, message = $2, updated_ts = now()
      WHERE camera_id = $1::uuid AND state IN ('queued', 'running');
      """);
    cmd.Parameters.AddWithValue(NpgsqlDbType.Uuid, Guid.Parse(cameraId));
    cmd.Parameters.AddWithValue(NpgsqlDbType.Text, message ?? string.Empty);
    return await cmd.ExecuteNonQueryAsync(ct);
  }

  /// <summary>
  /// Removes finished jobs that have aged out. Queued and running ones are never touched, however
  /// old: a job with no runner is recovered by its expired lease, not by being deleted.
  /// </summary>
  public async Task<int> DeleteFinishedOlderThanAsync(DateTime cutoffUtc, CancellationToken ct)
  {
    await using var cmd = dataSource.CreateCommand("""
      DELETE FROM edge_import_jobs
      WHERE state NOT IN ('queued', 'running') AND updated_ts < $1;
      """);
    cmd.Parameters.AddWithValue(NpgsqlDbType.TimestampTz, cutoffUtc);
    return await cmd.ExecuteNonQueryAsync(ct);
  }
}
