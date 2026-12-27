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
  RecordingMode RecordingMode);

/// <summary>All stream policies of one camera, with the camera's last confirmed state.</summary>
public sealed record CameraPolicySnapshot(
  IReadOnlyList<CameraStreamPolicy> Streams,
  CameraPolicyState State);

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
  Task SaveAsync(string cameraId, IReadOnlyList<CameraStreamPolicy> streams, CancellationToken ct);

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
      SELECT stream_name, pre_record_seconds, post_record_seconds, recording_mode, state
      FROM camera_policy_snapshots
      WHERE camera_id = $1::uuid
      ORDER BY stream_name;
      """);
    cmd.Parameters.AddWithValue(cameraId);

    var streams = new List<CameraStreamPolicy>();
    var state = CameraPolicyState.Active;
    await using var reader = await cmd.ExecuteReaderAsync(ct);
    while (await reader.ReadAsync(ct))
    {
      if (streams.Count == 0)
        state = reader.GetString(4) == "removed" ? CameraPolicyState.Removed : CameraPolicyState.Active;
      streams.Add(new CameraStreamPolicy(
        reader.GetString(0),
        reader.GetInt32(1),
        reader.GetInt32(2),
        (RecordingMode)reader.GetInt32(3)));
    }

    return streams.Count == 0 ? null : new CameraPolicySnapshot(streams, state);
  }

  public async Task SaveAsync(string cameraId, IReadOnlyList<CameraStreamPolicy> streams, CancellationToken ct)
  {
    await using var conn = await dataSource.OpenConnectionAsync(ct);
    await using var tx = await conn.BeginTransactionAsync(ct);

    await using (var upsert = new NpgsqlCommand("""
      INSERT INTO camera_policy_snapshots
        (camera_id, stream_name, pre_record_seconds, post_record_seconds, recording_mode, state)
      SELECT $1::uuid, s.stream_name, s.pre_record_seconds, s.post_record_seconds, s.recording_mode, 'active'
      FROM unnest($2::text[], $3::integer[], $4::integer[], $5::integer[])
        AS s(stream_name, pre_record_seconds, post_record_seconds, recording_mode)
      ON CONFLICT (camera_id, stream_name) DO UPDATE SET
        pre_record_seconds  = EXCLUDED.pre_record_seconds,
        post_record_seconds = EXCLUDED.post_record_seconds,
        recording_mode      = EXCLUDED.recording_mode,
        state               = 'active';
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
      await upsert.ExecuteNonQueryAsync(ct);
    }

    // Rows of streams that vanished from the configuration stay, but an active camera's rows
    // agree on the camera's state.
    await using (var activate = new NpgsqlCommand("""
      UPDATE camera_policy_snapshots SET state = 'active'
      WHERE camera_id = $1::uuid AND state <> 'active';
      """, conn, tx))
    {
      activate.Parameters.AddWithValue(cameraId);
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
