using System.Text.Json;
using Npgsql;
using NpgsqlTypes;

namespace VmsFs;

/// <summary>
/// One durable alarm-recording job written in the same transaction as its retention episode and
/// outbound fact (plan 47e §1). The expected assignment and manual-override revisions are those
/// observed when the fact was committed.
/// </summary>
public sealed record AlarmRecordingJob(
  Guid EventUuid,
  long Revision,
  string CameraId,
  string? StreamName,
  DateTime Until,
  ulong AssignmentRevision,
  IReadOnlyDictionary<string, long> OverrideRevisions);

/// <summary>
/// Local durable queue of alarm-recording applications in ta_fs. The immediate call after commit
/// is only an optimization; the background pass retries every pending row until the executor has
/// acknowledged it.
/// </summary>
public sealed class AlarmRecordingJobStore(NpgsqlDataSource dataSource)
{
  public static async Task WriteInTransactionAsync(
    NpgsqlConnection conn,
    NpgsqlTransaction tx,
    Guid eventUuid,
    long revision,
    string cameraId,
    string? streamName,
    DateTime until,
    ulong assignmentRevision,
    IReadOnlyDictionary<string, long>? overrideRevisions,
    CancellationToken ct)
  {
    // A newer revision supersedes older pending work for the same episode: its deadline is at
    // least as late (the episode end only moves forward), so replaying the older row adds nothing.
    await using (var supersede = new NpgsqlCommand("""
      DELETE FROM alarm_recording_jobs
      WHERE event_uuid = $1 AND revision < $2 AND completed_at IS NULL;
      """, conn, tx))
    {
      supersede.Parameters.AddWithValue(eventUuid);
      supersede.Parameters.AddWithValue(revision);
      await supersede.ExecuteNonQueryAsync(ct);
    }

    await using var insert = new NpgsqlCommand("""
      INSERT INTO alarm_recording_jobs
        (event_uuid, revision, camera_id, stream_name, until, assignment_revision,
         override_revisions, created_at)
      VALUES ($1, $2, $3::uuid, $4, $5, $6, $7::jsonb, now())
      ON CONFLICT (event_uuid, revision) DO NOTHING;
      """, conn, tx);
    insert.Parameters.AddWithValue(eventUuid);
    insert.Parameters.AddWithValue(revision);
    insert.Parameters.AddWithValue(cameraId);
    insert.Parameters.AddWithValue((object?)streamName ?? DBNull.Value);
    insert.Parameters.AddWithValue(until);
    insert.Parameters.AddWithValue((long)assignmentRevision);
    insert.Parameters.Add(new NpgsqlParameter
    {
      Value = JsonSerializer.Serialize(
        overrideRevisions ?? new Dictionary<string, long>(StringComparer.Ordinal)),
      NpgsqlDbType = NpgsqlDbType.Jsonb,
    });
    await insert.ExecuteNonQueryAsync(ct);
  }

  public async Task<List<AlarmRecordingJob>> ListPendingAsync(int limit, CancellationToken ct)
  {
    await using var cmd = dataSource.CreateCommand("""
      SELECT event_uuid, revision, camera_id::text, stream_name, until,
             assignment_revision, override_revisions::text
      FROM alarm_recording_jobs
      WHERE completed_at IS NULL
      ORDER BY created_at, event_uuid, revision
      LIMIT $1;
      """);
    cmd.Parameters.AddWithValue(limit);
    return await ReadJobsAsync(cmd, ct);
  }

  public async Task<List<AlarmRecordingJob>> ListPendingForEventAsync(Guid eventUuid, CancellationToken ct)
  {
    await using var cmd = dataSource.CreateCommand("""
      SELECT event_uuid, revision, camera_id::text, stream_name, until,
             assignment_revision, override_revisions::text
      FROM alarm_recording_jobs
      WHERE event_uuid = $1 AND completed_at IS NULL
      ORDER BY revision;
      """);
    cmd.Parameters.AddWithValue(eventUuid);
    return await ReadJobsAsync(cmd, ct);
  }

  public async Task CompleteAsync(Guid eventUuid, long revision, string reason, CancellationToken ct)
  {
    await using var cmd = dataSource.CreateCommand("""
      UPDATE alarm_recording_jobs
      SET completed_at = now(), completed_reason = $3, attempts = attempts + 1, last_error = ''
      WHERE event_uuid = $1 AND revision = $2 AND completed_at IS NULL;
      """);
    cmd.Parameters.AddWithValue(eventUuid);
    cmd.Parameters.AddWithValue(revision);
    cmd.Parameters.AddWithValue(reason);
    await cmd.ExecuteNonQueryAsync(ct);
  }

  public async Task FailAsync(Guid eventUuid, long revision, string error, CancellationToken ct)
  {
    var message = error.Length <= 1000 ? error : error[..1000];
    await using var cmd = dataSource.CreateCommand("""
      UPDATE alarm_recording_jobs
      SET attempts = attempts + 1, last_error = $3
      WHERE event_uuid = $1 AND revision = $2 AND completed_at IS NULL;
      """);
    cmd.Parameters.AddWithValue(eventUuid);
    cmd.Parameters.AddWithValue(revision);
    cmd.Parameters.AddWithValue(message);
    await cmd.ExecuteNonQueryAsync(ct);
  }

  private static async Task<List<AlarmRecordingJob>> ReadJobsAsync(
    NpgsqlCommand cmd, CancellationToken ct)
  {
    var jobs = new List<AlarmRecordingJob>();
    await using var reader = await cmd.ExecuteReaderAsync(ct);
    while (await reader.ReadAsync(ct))
    {
      var raw = reader.IsDBNull(6) ? "{}" : reader.GetString(6);
      IReadOnlyDictionary<string, long> revisions;
      try
      {
        revisions = JsonSerializer.Deserialize<Dictionary<string, long>>(raw)
          ?? new Dictionary<string, long>();
      }
      catch (JsonException)
      {
        revisions = new Dictionary<string, long>();
      }
      jobs.Add(new AlarmRecordingJob(
        reader.GetGuid(0),
        reader.GetInt64(1),
        reader.GetString(2),
        reader.IsDBNull(3) ? null : reader.GetString(3),
        DateTime.SpecifyKind(reader.GetDateTime(4), DateTimeKind.Utc),
        (ulong)Math.Max(0, reader.GetInt64(5)),
        revisions));
    }
    return jobs;
  }
}
