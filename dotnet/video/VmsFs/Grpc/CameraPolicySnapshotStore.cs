using Npgsql;
using NpgsqlTypes;
using Vms.Cfg;

namespace VmsFs;

public enum CameraPolicyState
{
  Active,
  Removed,
}

/// <summary>The recording policy of one stream of a camera, as last confirmed from VmsCfg.</summary>
public sealed record CameraStreamPolicy(
  string StreamName,
  int PreRecordSeconds,
  int PostRecordSeconds,
  RecordingMode RecordingMode,
  ulong OverrideRevision = 0);

/// <summary>All stream policies of one camera, with the camera's last confirmed state.</summary>
public sealed record CameraPolicySnapshot(
  IReadOnlyList<CameraStreamPolicy> Streams,
  CameraPolicyState State,
  ulong AssignmentRevision = 0);

/// <summary>
/// Where the node keeps the last known recording policy of its cameras, so that cleanup and
/// retention do not depend on VmsCfg being reachable or on the camera still being configured.
/// The seam that lets autonomous nodes (plan 47) replace the source with the node's local
/// configuration copy without touching the consumers.
/// </summary>
public interface ICameraPolicySnapshotStore
{
  Task<CameraPolicySnapshot?> GetAsync(string cameraId, CancellationToken ct);

  /// <summary>
  /// Writes every stream of an active camera and marks all remaining rows of that camera active
  /// in one transaction. Rows of streams that disappeared from the configuration are kept: they
  /// still describe the archive this node holds for those streams.
  /// </summary>
  Task SaveAsync(
    string cameraId,
    IReadOnlyList<CameraStreamPolicy> streams,
    CancellationToken ct,
    ulong assignmentRevision = 0);

  /// <summary>Marks every row of the camera removed without deleting any value.</summary>
  Task MarkRemovedAsync(string cameraId, CancellationToken ct);
}

/// <summary>
/// Raw SQL for the same reason the other VmsFs stores use it: the multi-row upsert of all streams
/// of a camera together with the state update is one transaction EF cannot express.
/// </summary>
public sealed class PostgresCameraPolicySnapshotStore(NpgsqlDataSource dataSource) : ICameraPolicySnapshotStore
{
  public async Task<CameraPolicySnapshot?> GetAsync(string cameraId, CancellationToken ct)
  {
    await using var cmd = dataSource.CreateCommand("""
      SELECT stream_name, pre_record_seconds, post_record_seconds, recording_mode, state,
             assignment_revision, override_revision
      FROM camera_policy_snapshots
      WHERE camera_id = $1::uuid
      ORDER BY stream_name;
      """);
    cmd.Parameters.AddWithValue(cameraId);

    var streams = new List<CameraStreamPolicy>();
    var state = CameraPolicyState.Active;
    ulong assignmentRevision = 0;
    await using var reader = await cmd.ExecuteReaderAsync(ct);
    while (await reader.ReadAsync(ct))
    {
      if (streams.Count == 0)
      {
        state = reader.GetString(4) == "removed" ? CameraPolicyState.Removed : CameraPolicyState.Active;
        assignmentRevision = (ulong)Math.Max(0, reader.GetInt64(5));
      }
      streams.Add(new CameraStreamPolicy(
        reader.GetString(0),
        reader.GetInt32(1),
        reader.GetInt32(2),
        (RecordingMode)reader.GetInt32(3),
        (ulong)Math.Max(0, reader.GetInt64(6))));
    }

    return streams.Count == 0 ? null : new CameraPolicySnapshot(streams, state, assignmentRevision);
  }

  public async Task SaveAsync(
    string cameraId,
    IReadOnlyList<CameraStreamPolicy> streams,
    CancellationToken ct,
    ulong assignmentRevision = 0)
  {
    await using var conn = await dataSource.OpenConnectionAsync(ct);
    await using var tx = await conn.BeginTransactionAsync(ct);

    await using (var upsert = new NpgsqlCommand("""
      INSERT INTO camera_policy_snapshots
        (camera_id, stream_name, pre_record_seconds, post_record_seconds, recording_mode, state,
         assignment_revision, override_revision)
      SELECT $1::uuid, s.stream_name, s.pre_record_seconds, s.post_record_seconds, s.recording_mode,
             'active', $6, s.override_revision
      FROM unnest($2::text[], $3::integer[], $4::integer[], $5::integer[], $7::bigint[])
        AS s(stream_name, pre_record_seconds, post_record_seconds, recording_mode, override_revision)
      ON CONFLICT (camera_id, stream_name) DO UPDATE SET
        pre_record_seconds  = EXCLUDED.pre_record_seconds,
        post_record_seconds = EXCLUDED.post_record_seconds,
        recording_mode      = EXCLUDED.recording_mode,
        state               = 'active',
        assignment_revision = EXCLUDED.assignment_revision,
        override_revision   = EXCLUDED.override_revision;
      """, conn, tx))
    {
      upsert.Parameters.AddWithValue(cameraId);
      upsert.Parameters.AddWithValue(NpgsqlDbType.Array | NpgsqlDbType.Text,
        streams.Select(s => s.StreamName).ToArray());
      upsert.Parameters.AddWithValue(NpgsqlDbType.Array | NpgsqlDbType.Integer,
        streams.Select(s => s.PreRecordSeconds).ToArray());
      upsert.Parameters.AddWithValue(NpgsqlDbType.Array | NpgsqlDbType.Integer,
        streams.Select(s => s.PostRecordSeconds).ToArray());
      upsert.Parameters.AddWithValue(NpgsqlDbType.Array | NpgsqlDbType.Integer,
        streams.Select(s => (int)s.RecordingMode).ToArray());
      upsert.Parameters.AddWithValue((long)assignmentRevision);
      upsert.Parameters.AddWithValue(NpgsqlDbType.Array | NpgsqlDbType.Bigint,
        streams.Select(s => (long)s.OverrideRevision).ToArray());
      await upsert.ExecuteNonQueryAsync(ct);
    }

    // Rows of streams that vanished from the configuration stay, but an active camera's rows
    // agree on the camera's state and assignment revision.
    await using (var activate = new NpgsqlCommand("""
      UPDATE camera_policy_snapshots
      SET state = 'active', assignment_revision = $2
      WHERE camera_id = $1::uuid AND (state <> 'active' OR assignment_revision <> $2);
      """, conn, tx))
    {
      activate.Parameters.AddWithValue(cameraId);
      activate.Parameters.AddWithValue((long)assignmentRevision);
      await activate.ExecuteNonQueryAsync(ct);
    }

    await tx.CommitAsync(ct);
  }

  public async Task MarkRemovedAsync(string cameraId, CancellationToken ct)
  {
    await using var cmd = dataSource.CreateCommand("""
      UPDATE camera_policy_snapshots SET state = 'removed'
      WHERE camera_id = $1::uuid AND state <> 'removed';
      """);
    cmd.Parameters.AddWithValue(cameraId);
    await cmd.ExecuteNonQueryAsync(ct);
  }
}
