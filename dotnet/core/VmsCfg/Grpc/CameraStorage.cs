using VmsLog;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;
using NpgsqlTypes;
using Vms.Cfg;

namespace VmsCfg;

/// <summary>One unacknowledged alarm override expiry, tagged with the generation to acknowledge.</summary>
public readonly record struct PendingAlarmOverrideNotification(string CameraId, long Generation);

public class CameraStorage(
  NpgsqlDataSource dataSource,
  IDbContextFactory<VmsCfgDbContext> dbFactory,
  ScheduleCache scheduleCache,
  StreamStatsCache streamStats,
  ILogger<CameraStorage> logger,
  DeploymentProfile? profile = null,
  NodeConfigGenerationStorage? generations = null)
{
  private readonly NpgsqlDataSource _dataSource = dataSource;
  private readonly DeploymentProfile _profile = profile ?? DeploymentProfile.FromEnvironment();
  private readonly NodeConfigGenerationStorage? _generations = generations;
  private static readonly Guid BuiltinContinuousProfileId = new("00000000-0000-0000-0000-000000000001");
  private static readonly Guid BuiltinPrealarmProfileId   = new("00000000-0000-0000-0000-000000000002");
  private static readonly Guid BuiltinOffProfileId        = new("00000000-0000-0000-0000-000000000003");

  private static Guid[] ParseCameraIds(IReadOnlyList<string> cameraIds) =>
    cameraIds
      .Select(id => Guid.TryParse(id, out var parsed) ? parsed : (Guid?)null)
      .Where(id => id.HasValue)
      .Select(id => id!.Value)
      .Distinct()
      .ToArray();

  // Moves the declarative version of the listed cameras inside the caller's transaction. A write
  // whose result is part of CameraSetup or MediaMTX routing and its revision bump must commit
  // together; otherwise a crash or a failed bump leaves the periodic resync blind to the change.
  internal static async Task BumpConfigRevisionsAsync(
    NpgsqlConnection connection,
    NpgsqlTransaction? transaction,
    IReadOnlyList<string> cameraIds,
    CancellationToken ct)
  {
    var ids = ParseCameraIds(cameraIds);
    if (ids.Length == 0)
      return;

    await using var command = new NpgsqlCommand("""
      UPDATE device
      SET config_revision = config_revision + 1
      WHERE id = ANY($1::uuid[]) AND kind = 'camera';
      """, connection, transaction);
    command.Parameters.Add(new NpgsqlParameter
    {
      Value = ids,
      NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid,
    });
    await command.ExecuteNonQueryAsync(ct);
  }

  internal static Task BumpConfigRevisionsAsync(
    VmsCfgDbContext db, IReadOnlyList<string> cameraIds, CancellationToken ct)
  {
    var connection = (NpgsqlConnection)db.Database.GetDbConnection();
    var transaction = (NpgsqlTransaction?)db.Database.CurrentTransaction?.GetDbTransaction();
    return BumpConfigRevisionsAsync(connection, transaction, cameraIds, ct);
  }

  private static async Task<List<string>> ListCamerasUsingProfileAsync(
    NpgsqlConnection connection,
    NpgsqlTransaction transaction,
    Guid profileId,
    CancellationToken ct)
  {
    await using var command = new NpgsqlCommand("""
      SELECT DISTINCT camera_id::text
      FROM camera_stream
      WHERE recording_profile_id = $1::uuid OR override_profile_id = $1::uuid
      ORDER BY camera_id::text;
      """, connection, transaction);
    command.Parameters.AddWithValue(profileId);
    var result = new List<string>();
    await using var reader = await command.ExecuteReaderAsync(ct);
    while (await reader.ReadAsync(ct))
      result.Add(reader.GetString(0));
    return result;
  }

  public async Task SetupCameraAsync(CameraSetup camera, CancellationToken ct)
  {
    await using var connection = await _dataSource.OpenConnectionAsync(ct);
    await using var tx = await connection.BeginTransactionAsync(ct);

    // Direct callers (the demo, the storage tests) still need the registry row the camera_setup
    // foreign key points at. The device registry's own path inserts it through EF and calls the
    // overload below.
    await EnsureDeviceRowAsync(connection, tx, camera, ct);

    await SetupCameraAsync(camera, connection, tx, ct);
    await tx.CommitAsync(ct);
  }

  private static async Task EnsureDeviceRowAsync(
    NpgsqlConnection connection,
    NpgsqlTransaction tx,
    CameraSetup camera,
    CancellationToken ct)
  {
    await using var command = new NpgsqlCommand("""
      INSERT INTO device (id, kind, integration, name, enabled, generation, config_revision, created_at)
      VALUES ($1::uuid, 'camera', 'onvif', $2, $3, gen_random_uuid(), 1, now())
      ON CONFLICT (id) DO UPDATE SET
        name = EXCLUDED.name,
        enabled = EXCLUDED.enabled;
      """, connection, tx);
    command.Parameters.AddWithValue(camera.CameraId);
    command.Parameters.AddWithValue(camera.Name ?? string.Empty);
    command.Parameters.AddWithValue(true);
    await command.ExecuteNonQueryAsync(ct);
  }

  /// <summary>
  /// The write without its transaction, for the device registry's camera lifecycle: the device
  /// row and the camera detail must commit together. The caller owns the connection and
  /// transaction.
  /// </summary>
  internal async Task SetupCameraAsync(
    CameraSetup camera,
    NpgsqlConnection connection,
    NpgsqlTransaction tx,
    CancellationToken ct)
  {
    // Serialise with storage assignments and other camera writes before reading the assignments
    // the ownership check below depends on.
    await StorageLocks.AcquireCameraAsync(connection, tx, camera.CameraId, ct);

    var storageIds = new List<string>();
    await using (var existingCmd = new NpgsqlCommand(
      "SELECT storage_id::text FROM camera_storage WHERE camera_id = $1::uuid;", connection, tx))
    {
      existingCmd.Parameters.AddWithValue(camera.CameraId);
      await using var reader = await existingCmd.ExecuteReaderAsync(ct);
      while (await reader.ReadAsync(ct))
        storageIds.Add(reader.GetString(0));
    }
    await StorageLocks.AcquireStoragesAsync(connection, tx, storageIds, ct);

    if (_profile.NewSiteProfile)
    {
      // A camera moving to another node must not carry a storage owned by its previous node: the
      // storage root is one node's disk and its physical owner does not follow the camera.
      await using var conflictCmd = new NpgsqlCommand("""
        SELECT a.storage_id::text, s.owner_server_id
        FROM camera_storage a
        JOIN storage s ON s.storage_id = a.storage_id
        WHERE a.camera_id = $1::uuid
          AND s.owner_server_id <> $2
        LIMIT 1;
        """, connection, tx);
      conflictCmd.Parameters.AddWithValue(camera.CameraId);
      conflictCmd.Parameters.AddWithValue(camera.ServerId ?? string.Empty);
      await using var reader = await conflictCmd.ExecuteReaderAsync(ct);
      if (await reader.ReadAsync(ct))
      {
        throw new InvalidOperationException(
          $"Storage '{reader.GetString(0)}' belongs to node '{reader.GetString(1)}'; a storage " +
          $"belongs to one node, so camera '{camera.CameraId}' cannot move to node " +
          $"'{camera.ServerId}' while using it");
      }
    }
    else
    {
      // Shared-configuration contour: the baseline volume check, unchanged until 47i — a move is
      // refused only when the storage is also assigned to a camera of another node.
      await using var conflictCmd = new NpgsqlCommand("""
        SELECT a.storage_id::text, other.camera_id::text, other.server_id
        FROM camera_storage a
        JOIN camera_storage shared ON shared.storage_id = a.storage_id AND shared.camera_id <> a.camera_id
        JOIN camera_setup other ON other.camera_id = shared.camera_id
        WHERE a.camera_id = $1::uuid
          AND other.server_id <> $2
        LIMIT 1;
        """, connection, tx);
      conflictCmd.Parameters.AddWithValue(camera.CameraId);
      conflictCmd.Parameters.AddWithValue(camera.ServerId ?? string.Empty);
      await using var reader = await conflictCmd.ExecuteReaderAsync(ct);
      if (await reader.ReadAsync(ct))
      {
        throw new InvalidOperationException(
          $"Storage '{reader.GetString(0)}' is assigned to camera '{reader.GetString(1)}' on node " +
          $"'{reader.GetString(2)}'; a storage belongs to one node, so camera '{camera.CameraId}' " +
          $"cannot move to node '{camera.ServerId}' while using it");
      }
    }

    Guid? mediaMtxServerId = null;
    if (!string.IsNullOrWhiteSpace(camera.MediaMtxServerId))
    {
      if (!Guid.TryParse(camera.MediaMtxServerId, out var parsedMmx))
        throw new InvalidOperationException(
          $"Camera '{camera.CameraId}': media_mtx_server_id must be a UUID");
      mediaMtxServerId = parsedMmx;

      // The catalog entry restricts which nodes a MediaMTX may serve; an explicit camera
      // override must be a real server allowed on the camera's node. Changing the node on a
      // move is checked here too, before the row is rewritten.
      string? mediaMtxNodeId;
      await using (var existsCmd = new NpgsqlCommand(
        "SELECT server_id FROM media_mtx_server WHERE id = $1::uuid FOR KEY SHARE;", connection, tx))
      {
        existsCmd.Parameters.Add(new NpgsqlParameter
        {
          Value = mediaMtxServerId.Value,
          NpgsqlDbType = NpgsqlDbType.Uuid,
        });
        await using var reader = await existsCmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
          throw new InvalidOperationException(
            $"Camera '{camera.CameraId}': MediaMTX server '{mediaMtxServerId}' does not exist");
        mediaMtxNodeId = reader.IsDBNull(0) ? null : reader.GetString(0);
      }
      if (!MediaMtxDestination.IsAllowedForNode(mediaMtxNodeId, camera.ServerId))
        throw new InvalidOperationException(
          $"MediaMTX server '{mediaMtxServerId}' belongs to node '{mediaMtxNodeId}' and cannot " +
          $"serve camera '{camera.CameraId}' on node '{camera.ServerId}'");
    }

    await using (var command = new NpgsqlCommand("""
      INSERT INTO camera_setup (camera_id, server_id, cred_user, cred_pass, onvif_ip, onvif_port, onvif_xaddr, media_mtx_server_id, name, edge_backfill_stream, roi_transcode, roi_delay_hours, roi_min_coverage, roi_max_coverage, onvif_metadata_disabled, has_telemetry, geo_from_device, store_tracks)
      VALUES ($1::uuid, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11, $12, $13, $14, $15, $16, $17, COALESCE($18, true))
      ON CONFLICT (camera_id) DO UPDATE SET
        server_id           = EXCLUDED.server_id,
        cred_user           = EXCLUDED.cred_user,
        cred_pass           = EXCLUDED.cred_pass,
        onvif_ip            = EXCLUDED.onvif_ip,
        onvif_port          = EXCLUDED.onvif_port,
        onvif_xaddr         = EXCLUDED.onvif_xaddr,
        media_mtx_server_id = EXCLUDED.media_mtx_server_id,
        name                = EXCLUDED.name,
        edge_backfill_stream = EXCLUDED.edge_backfill_stream,
        roi_transcode       = EXCLUDED.roi_transcode,
        roi_delay_hours     = EXCLUDED.roi_delay_hours,
        roi_min_coverage    = EXCLUDED.roi_min_coverage,
        roi_max_coverage    = EXCLUDED.roi_max_coverage,
        onvif_metadata_disabled = EXCLUDED.onvif_metadata_disabled,
        has_telemetry       = EXCLUDED.has_telemetry,
        geo_from_device     = EXCLUDED.geo_from_device,
        -- Absent means "no opinion": a caller that does not know the field keeps the stored
        -- choice instead of resetting it. The update reads the parameter, not EXCLUDED: EXCLUDED
        -- already carries the insert's COALESCE and can no longer tell absent from true.
        store_tracks        = COALESCE($18, camera_setup.store_tracks);
      """, connection, tx))
    {
      command.Parameters.AddWithValue(camera.CameraId);
      command.Parameters.AddWithValue(camera.ServerId ?? string.Empty);
      command.Parameters.AddWithValue((object?)camera.Cred?.User ?? DBNull.Value);
      command.Parameters.AddWithValue((object?)camera.Cred?.Pass ?? DBNull.Value);
      command.Parameters.AddWithValue((object?)camera.OnvifConn?.Ip ?? DBNull.Value);
      command.Parameters.AddWithValue((object?)camera.OnvifConn?.Port ?? DBNull.Value);
      command.Parameters.AddWithValue((object?)(string.IsNullOrEmpty(camera.OnvifConn?.Xaddr) ? null : camera.OnvifConn.Xaddr) ?? DBNull.Value);
      command.Parameters.Add(new NpgsqlParameter { Value = (object?)mediaMtxServerId ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.Uuid });
      command.Parameters.AddWithValue(camera.Name ?? string.Empty);
      command.Parameters.AddWithValue(camera.EdgeBackfillStream ?? string.Empty);
      command.Parameters.AddWithValue(camera.RoiTranscode);
      command.Parameters.AddWithValue(camera.RoiDelayHours);
      command.Parameters.AddWithValue(camera.RoiMinCoverage);
      command.Parameters.AddWithValue(camera.RoiMaxCoverage);
      command.Parameters.AddWithValue(camera.OnvifMetadataDisabled);
      command.Parameters.AddWithValue(camera.HasTelemetry);
      command.Parameters.AddWithValue(camera.GeoFromDevice);
      // Missing means "no opinion": the insert then takes the column's default, and the update
      // keeps what is stored. A caller that sends false really turns recording off.
      command.Parameters.Add(new NpgsqlParameter
      {
        Value = camera.HasStoreTracks ? camera.StoreTracks : DBNull.Value,
        NpgsqlDbType = NpgsqlDbType.Boolean
      });
      await command.ExecuteNonQueryAsync(ct);
    }

    await UpsertStreamsAsync(connection, tx, camera.CameraId, camera.Streams, ct);
  }

  private static async Task UpsertStreamsAsync(
    NpgsqlConnection connection,
    NpgsqlTransaction tx,
    string cameraId,
    IEnumerable<CameraStream> streams,
    CancellationToken ct)
  {
    var streamList = streams.ToList();
    var keepNames = streamList.Select(s => s.StreamName).ToArray();

    await using (var deleteCmd = new NpgsqlCommand("""
      DELETE FROM camera_stream
      WHERE camera_id = $1::uuid AND NOT (stream_name = ANY($2));
      """, connection, tx))
    {
      deleteCmd.Parameters.AddWithValue(cameraId);
      deleteCmd.Parameters.AddWithValue(keepNames);
      await deleteCmd.ExecuteNonQueryAsync(ct);
    }

    foreach (var stream in streamList)
    {
      Guid? profileId = stream.RecordingProfile != null && !string.IsNullOrEmpty(stream.RecordingProfile.Id)
        ? Guid.Parse(stream.RecordingProfile.Id)
        : null;

      await using var cmd = new NpgsqlCommand("""
        INSERT INTO camera_stream (camera_id, stream_name, profile_token, path, web_rtc, recording_profile_id, disabled, recordable, declared_width, declared_height)
        VALUES ($1::uuid, $2, $3, $4, $5, $6, $7, $8, $9, $10)
        ON CONFLICT (camera_id, stream_name) DO UPDATE SET
          profile_token        = EXCLUDED.profile_token,
          path                 = EXCLUDED.path,
          web_rtc              = EXCLUDED.web_rtc,
          recording_profile_id = EXCLUDED.recording_profile_id,
          disabled             = EXCLUDED.disabled,
          recordable           = EXCLUDED.recordable,
          -- Zero means "the caller does not know", not "the camera declares nothing": most callers
          -- re-send the whole setup without ever having asked ONVIF, and must not erase what a
          -- discovery or an encoder-settings change learned.
          declared_width       = CASE WHEN EXCLUDED.declared_width  > 0 THEN EXCLUDED.declared_width  ELSE camera_stream.declared_width  END,
          declared_height      = CASE WHEN EXCLUDED.declared_height > 0 THEN EXCLUDED.declared_height ELSE camera_stream.declared_height END;
        """, connection, tx);
      cmd.Parameters.AddWithValue(cameraId);
      cmd.Parameters.AddWithValue(stream.StreamName);
      cmd.Parameters.AddWithValue(stream.ProfileToken ?? string.Empty);
      cmd.Parameters.AddWithValue(stream.Path ?? string.Empty);
      cmd.Parameters.AddWithValue(stream.WebRtc);
      cmd.Parameters.Add(new NpgsqlParameter { Value = (object?)profileId ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.Uuid });
      cmd.Parameters.Add(new NpgsqlParameter { Value = (stream.HasDisabled && stream.Disabled) ? (object)true : DBNull.Value, NpgsqlDbType = NpgsqlDbType.Boolean });
      // Unset means recordable: a caller that does not know about the flag must not clear it.
      cmd.Parameters.AddWithValue(!stream.HasRecordable || stream.Recordable);
      cmd.Parameters.AddWithValue(stream.DeclaredWidth);
      cmd.Parameters.AddWithValue(stream.DeclaredHeight);
      await cmd.ExecuteNonQueryAsync(ct);
    }
  }

  public Task<(bool Found, CameraSetup? Setup)> GetCameraAsync(
    string cameraId, CancellationToken ct) =>
    GetCameraAsync(cameraId, enrich: true, ct);

  /// <summary>
  /// The declarative camera configuration, without the runtime enrichment. The registry compares
  /// it before a write and never needs the active schedule or stream statistics; avoiding those
  /// reads also keeps the write path off the Dapr state store.
  /// </summary>
  internal Task<(bool Found, CameraSetup? Setup)> GetCameraConfigAsync(
    string cameraId, CancellationToken ct) =>
    GetCameraAsync(cameraId, enrich: false, ct);

  private async Task<(bool Found, CameraSetup? Setup)> GetCameraAsync(
    string cameraId, bool enrich, CancellationToken ct)
  {
    await using var connection = await _dataSource.OpenConnectionAsync(ct);

    CameraSetup? setup = null;

    await using (var cmd = new NpgsqlCommand("""
      SELECT camera_setup.camera_id::text, camera_setup.server_id, cred_user, cred_pass, onvif_ip, onvif_port,
             onvif_xaddr, camera_setup.media_mtx_server_id,
             EXISTS(SELECT 1 FROM onvif_event_subscription s WHERE s.camera_id = camera_setup.camera_id AND s.subscribed = true) AS onvif_events_enabled,
             EXISTS(SELECT 1 FROM onvif_alarm_filter f WHERE f.camera_id = camera_setup.camera_id) AS has_onvif_filters,
             EXISTS(SELECT 1 FROM onvif_event_subscription s WHERE s.camera_id = camera_setup.camera_id) AS onvif_managed,
             COALESCE(oes.poll_timeout_seconds, 5) AS poll_timeout_seconds,
             COALESCE(oes.message_limit, 1024) AS message_limit,
             camera_setup.name,
             mtx.stun_url,
             camera_setup.edge_backfill_stream,
             camera_setup.roi_transcode,
             camera_setup.roi_delay_hours,
             camera_setup.roi_min_coverage,
             camera_setup.roi_max_coverage,
             camera_setup.onvif_metadata_disabled,
             camera_setup.has_telemetry,
             camera_setup.geo_from_device,
             camera_setup.store_tracks,
             mtx.id::text AS effective_media_mtx_server_id,
             camera_setup.assignment_revision
      FROM camera_setup
      LEFT JOIN onvif_event_subscription oes ON oes.camera_id = camera_setup.camera_id
      LEFT JOIN media_server_node n ON n.server_id = camera_setup.server_id
      LEFT JOIN media_mtx_server mtx ON mtx.id = COALESCE(camera_setup.media_mtx_server_id, n.media_mtx_server_id)
        AND (mtx.server_id IS NULL OR mtx.server_id = camera_setup.server_id)
      WHERE camera_setup.camera_id = $1::uuid
        AND NOT EXISTS (
          SELECT 1 FROM node_camera_assignment_fence f
          WHERE f.camera_id = camera_setup.camera_id AND f.stop_move_id IS NOT NULL)
        AND NOT EXISTS (
          SELECT 1 FROM node_device_purge_tombstone t
          WHERE t.device_id = camera_setup.camera_id);
      """, connection))
    {
      cmd.Parameters.AddWithValue(cameraId);
      await using var reader = await cmd.ExecuteReaderAsync(ct);
      if (await reader.ReadAsync(ct))
        setup = ReadCameraSetup(reader);
    }

    if (setup is null)
      return (false, null);

    await LoadStreamsAsync(connection, [setup], ct);
    if (enrich)
    {
      await scheduleCache.EnsureFreshAsync(ct);
      ApplySchedules([setup]);
      var generation = _generations is null ? 0 : await _generations.GetGenerationAsync(setup.ServerId, ct);
      ApplyRecordingDecisions([setup], generation);
      await streamStats.ApplyAsync([setup], ct);
    }
    return (true, setup);
  }

  /// The single place where a schedule becomes a fact: schedule_active is resolved from the wall
  /// clock every time a setup is read, and never stored. Consumers (video_srv, VmsFs,
  /// web_srv.Server) treat it as "record continuously, overriding profile and overrides".
  private void ApplySchedules(IReadOnlyList<CameraSetup> cameras)
  {
    var now = DateTime.UtcNow;
    foreach (var camera in cameras)
    {
      camera.ScheduleIds.Clear();
      camera.ScheduleIds.AddRange(scheduleCache.GetCameraScheduleIds(camera.CameraId));
      camera.ScheduleActive = scheduleCache.IsCameraActive(camera.CameraId, now);
    }
  }

  /// <summary>
  /// The effective recording decision of each stream and its monotonic version (plan 47e §1),
  /// computed here so video_srv and VmsFs apply one answer instead of repeating the precedence.
  /// </summary>
  private static void ApplyRecordingDecisions(IReadOnlyList<CameraSetup> cameras, ulong generation)
  {
    foreach (var camera in cameras)
    {
      foreach (var stream in camera.Streams)
      {
        var recordable = !stream.HasRecordable || stream.Recordable;
        var mode = !recordable
          ? RecordingMode.RecordingOff
          : camera.ScheduleActive
            ? RecordingMode.RecordingContinuous
            : stream.OverrideProfile is not null
              ? stream.OverrideProfile.Mode
              : stream.RecordingProfile is not null
                ? stream.RecordingProfile.Mode
                : RecordingMode.RecordingOff;

        var profile = stream.OverrideProfile is not null ? stream.OverrideProfile : stream.RecordingProfile;
        stream.EffectiveRecordingMode = mode;
        stream.EffectiveSegmentSeconds = mode switch
        {
          RecordingMode.RecordingContinuous => 60u,
          RecordingMode.RecordingPrealarm => profile is { SegmentSeconds: > 0 } ? profile.SegmentSeconds : 5u,
          _ => 0u,
        };

        var version = stream.RecordingDecisionVersion ?? new RecordingDecisionVersion();
        version.AssignmentRevision = camera.AssignmentRevision;
        version.Generation = generation;
        stream.RecordingDecisionVersion = version;
      }
    }
  }

  /// <summary>
  /// Advances the runtime counter of every stream of the listed cameras. Called before a
  /// camera-runtime-changed announcement so the decision read after the event is newer than the
  /// one the executor applied before it (plan 47e §1).
  /// </summary>
  public async Task BumpRuntimeCountersAsync(IReadOnlyList<string> cameraIds, CancellationToken ct)
  {
    var ids = ParseCameraIds(cameraIds);
    if (ids.Length == 0)
      return;
    await using var command = _dataSource.CreateCommand("""
      UPDATE camera_stream
      SET runtime_counter = runtime_counter + 1, runtime_changed_at = now()
      WHERE camera_id = ANY($1::uuid[]);
      """);
    command.Parameters.Add(new NpgsqlParameter
    {
      Value = ids,
      NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid,
    });
    await command.ExecuteNonQueryAsync(ct);
  }

  public async Task<bool> RemoveCameraAsync(string cameraId, CancellationToken ct)
  {
    // Deleting the registry row cascades into camera_setup and every table that hangs off it.
    await using var command = _dataSource.CreateCommand(
      "DELETE FROM device WHERE id = $1::uuid;");
    command.Parameters.AddWithValue(cameraId);
    return await command.ExecuteNonQueryAsync(ct) > 0;
  }

  public async Task<List<RecordingProfile>> ListRecordingProfilesAsync(CancellationToken ct)
  {
    await using var command = _dataSource.CreateCommand("""
      SELECT id, name, mode, pre_record_seconds, post_record_seconds, segment_seconds, is_override_preset, is_builtin
      FROM recording_profile
      ORDER BY name;
      """);

    var profiles = new List<RecordingProfile>();
    await using var reader = await command.ExecuteReaderAsync(ct);
    while (await reader.ReadAsync(ct))
      profiles.Add(ReadRecordingProfile(reader));
    return profiles;
  }

  /// <summary>
  /// Outcome of a profile write. A creation and a no-op both leave the stored columns unchanged,
  /// but only a changed existing profile changes what cameras using it read back.
  /// </summary>
  public readonly record struct RecordingProfileUpsertOutcome(
    string? Id, bool Created, bool Changed, IReadOnlyList<string> AffectedCameraIds);

  public async Task<RecordingProfileUpsertOutcome> UpsertRecordingProfileAsync(
    RecordingProfile profile, CancellationToken ct)
  {
    await using var connection = await _dataSource.OpenConnectionAsync(ct);
    await using var tx = await connection.BeginTransactionAsync(ct);

    string? id = null;
    bool created = false;
    bool changed = false;
    await using (var command = new NpgsqlCommand("""
      INSERT INTO recording_profile (id, name, mode, pre_record_seconds, post_record_seconds, segment_seconds, is_override_preset)
      VALUES (COALESCE(NULLIF($1, '')::uuid, gen_random_uuid()), $2, $3, $4, $5, $6, $7)
      ON CONFLICT (id) DO UPDATE SET
        name                = EXCLUDED.name,
        mode                = EXCLUDED.mode,
        pre_record_seconds  = EXCLUDED.pre_record_seconds,
        post_record_seconds = EXCLUDED.post_record_seconds,
        segment_seconds     = EXCLUDED.segment_seconds,
        is_override_preset  = EXCLUDED.is_override_preset
      WHERE recording_profile.is_builtin = false
        AND (recording_profile.name, recording_profile.mode, recording_profile.pre_record_seconds,
             recording_profile.post_record_seconds, recording_profile.segment_seconds,
             recording_profile.is_override_preset)
            IS DISTINCT FROM
            (EXCLUDED.name, EXCLUDED.mode, EXCLUDED.pre_record_seconds,
             EXCLUDED.post_record_seconds, EXCLUDED.segment_seconds,
             EXCLUDED.is_override_preset)
      RETURNING id::text, (xmax = 0) AS created;
      """, connection, tx))
    {
      command.Parameters.AddWithValue(profile.Id ?? string.Empty);
      command.Parameters.AddWithValue(profile.Name);
      command.Parameters.AddWithValue(RecordingModeToDb(profile.Mode));
      command.Parameters.AddWithValue((int)profile.PreRecordSeconds);
      command.Parameters.AddWithValue((int)profile.PostRecordSeconds);
      command.Parameters.AddWithValue((int)Math.Max(1u, profile.SegmentSeconds));
      command.Parameters.AddWithValue(profile.IsOverridePreset);

      await using var reader = await command.ExecuteReaderAsync(ct);
      if (await reader.ReadAsync(ct))
      {
        id = reader.GetString(0);
        created = reader.GetBoolean(1);
        changed = !created;
      }
    }

    IReadOnlyList<string> affected = [];
    if (changed && id is not null && Guid.TryParse(id, out var profileId))
    {
      affected = await ListCamerasUsingProfileAsync(connection, tx, profileId, ct);
      await BumpConfigRevisionsAsync(connection, tx, affected, ct);
    }

    await tx.CommitAsync(ct);
    return new RecordingProfileUpsertOutcome(id, created, changed, affected);
  }

  public async Task SetStreamOverrideAsync(string cameraId, string streamName, string profileId, CancellationToken ct)
  {
    await using var command = _dataSource.CreateCommand("""
      -- Manual override and the local alarm lease are independent. A real change of the manual
      -- intent (including an explicit clear in ClearStreamOverride) advances override_revision;
      -- a repeated Set of the same profile does not, so applying it cannot reset an alarm lease.
      WITH updated AS (
        UPDATE camera_stream
        SET override_profile_id = $3::uuid,
            override_revision = override_revision + 1
        WHERE camera_id = $1::uuid AND stream_name = $2
          AND override_profile_id IS DISTINCT FROM $3::uuid
        RETURNING camera_id
      ),
      bumped AS (
        UPDATE device
        SET config_revision = config_revision + 1
        WHERE id IN (SELECT DISTINCT camera_id FROM updated) AND kind = 'camera'
      )
      SELECT count(*)::int FROM updated;
      """);
    command.Parameters.AddWithValue(cameraId);
    command.Parameters.AddWithValue(streamName);
    command.Parameters.AddWithValue(profileId);
    await command.ExecuteScalarAsync(ct);
  }

  public async Task ClearStreamOverrideAsync(string cameraId, string streamName, CancellationToken ct)
  {
    await using var command = _dataSource.CreateCommand("""
      -- A clear is a manual command too: it advances the revision only when there was a manual
      -- override to clear, so repeating Clear does not reset the local alarm lease.
      WITH updated AS (
        UPDATE camera_stream
        SET override_profile_id = NULL,
            override_revision = override_revision + 1
        WHERE camera_id = $1::uuid AND stream_name = $2
          AND override_profile_id IS NOT NULL
        RETURNING camera_id
      ),
      bumped AS (
        UPDATE device
        SET config_revision = config_revision + 1
        WHERE id IN (SELECT DISTINCT camera_id FROM updated) AND kind = 'camera'
      )
      SELECT count(*)::int FROM updated;
      """);
    command.Parameters.AddWithValue(cameraId);
    command.Parameters.AddWithValue(streamName);
    await command.ExecuteScalarAsync(ct);
  }

  /// <summary>
  /// Switches continuous recording on or off across every enabled, recordable stream of one
  /// camera, in one statement. Streams that already hold the target profile are not touched and are
  /// not reported, so a repeated click publishes nothing.
  ///
  /// Turning it off returns the streams to the pre-alarm profile when the camera is armed, and to
  /// off otherwise — the same choice the per-stream path has always made, kept here so a caller
  /// cannot get it wrong and so the armed state is read inside the same transaction as the write.
  ///
  /// Raw SQL because the set of rows to touch is defined by a join over three tables and the answer
  /// must name the rows that actually changed (see the raw-SQL exception in CLAUDE.md).
  /// </summary>
  /// <returns>The streams whose base profile changed.</returns>
  public async Task<IReadOnlyList<string>> SetCameraContinuousRecordingAsync(
    string cameraId, bool on, CancellationToken ct)
  {
    await using var command = _dataSource.CreateCommand("""
      WITH target AS (
        SELECT CASE
                 WHEN $2 THEN $3::uuid
                 WHEN COALESCE((SELECT armed FROM camera_states WHERE camera_id = $1::uuid), false) THEN $4::uuid
                 ELSE $5::uuid
               END AS profile_id
      ),
      updated AS (
        UPDATE camera_stream cs
        SET recording_profile_id = (SELECT profile_id FROM target)
        WHERE cs.camera_id = $1::uuid
          AND cs.recordable
          AND COALESCE(cs.disabled, false) = false
          AND cs.recording_profile_id IS DISTINCT FROM (SELECT profile_id FROM target)
        RETURNING cs.stream_name, cs.camera_id
      ),
      bumped AS (
        UPDATE device
        SET config_revision = config_revision + 1
        WHERE id IN (SELECT DISTINCT camera_id FROM updated) AND kind = 'camera'
      )
      SELECT stream_name FROM updated;
      """);
    command.Parameters.AddWithValue(cameraId);
    command.Parameters.AddWithValue(on);
    command.Parameters.AddWithValue(BuiltinContinuousProfileId);
    command.Parameters.AddWithValue(BuiltinPrealarmProfileId);
    command.Parameters.AddWithValue(BuiltinOffProfileId);

    var changed = new List<string>();
    await using var reader = await command.ExecuteReaderAsync(ct);
    while (await reader.ReadAsync(ct))
      changed.Add(reader.GetString(0));
    return changed;
  }

  /// <summary>
  /// Whether this profile may be assigned to this stream. A stream that is not available for
  /// recording accepts only a profile that records nothing: switching recording off is always
  /// allowed, switching it on is not. Answering here rather than at the call sites keeps the base
  /// profile and the override under one rule.
  /// Null means the stream or the profile does not exist — a bad request, not a refusal.
  /// </summary>
  public async Task<bool?> IsRecordingProfileAllowedAsync(
    string cameraId, string streamName, string profileId, CancellationToken ct)
  {
    await using var command = _dataSource.CreateCommand("""
      SELECT cs.recordable, rp.mode
      FROM camera_stream cs, recording_profile rp
      WHERE cs.camera_id = $1::uuid AND cs.stream_name = $2 AND rp.id = $3::uuid;
      """);
    command.Parameters.AddWithValue(cameraId);
    command.Parameters.AddWithValue(streamName);
    command.Parameters.AddWithValue(profileId);

    await using var reader = await command.ExecuteReaderAsync(ct);
    if (!await reader.ReadAsync(ct))
      return null;

    return reader.GetBoolean(0) || reader.GetString(1) == "off";
  }

  public async Task SetStreamRecordingProfileAsync(string cameraId, string streamName, string profileId, CancellationToken ct)
  {
    await using var command = _dataSource.CreateCommand("""
      WITH updated AS (
        UPDATE camera_stream
        SET recording_profile_id = $3::uuid
        WHERE camera_id = $1::uuid AND stream_name = $2
        RETURNING camera_id
      ),
      bumped AS (
        UPDATE device
        SET config_revision = config_revision + 1
        WHERE id IN (SELECT DISTINCT camera_id FROM updated) AND kind = 'camera'
      )
      SELECT count(*)::int FROM updated;
      """);
    command.Parameters.AddWithValue(cameraId);
    command.Parameters.AddWithValue(streamName);
    command.Parameters.AddWithValue(profileId);
    await command.ExecuteScalarAsync(ct);
  }

  /// Outcome of an alarm activation. The distinction matters far more than it looks: a chatty
  /// motion detector re-fires every second or two, and treating each re-fire as a fresh activation
  /// made every one of them publish a config change and push camera state — a full reload of every
  /// camera on the node, several times a second, to re-apply a recording mode that was already in
  /// force. Only the transition is news; extending a deadline changes nothing anyone downstream
  /// can observe.
  /// Outcome of an alarm activation. The distinction matters far more than it looks: a chatty
  /// motion detector re-fires every second or two, and treating each re-fire as a fresh activation
  /// made every one of them publish a config change and push camera state — a full reload of every
  /// camera on the node, several times a second, to re-apply a recording mode that was already in
  /// force. Only the transition is news; extending a deadline changes nothing anyone downstream
  /// can observe.
  public readonly record struct AlarmOverrideOutcome(bool Started, bool Extended);

  /// <summary>
  /// Puts the camera's eligible streams under an alarm override until <paramref name="until"/>, and
  /// reports which of them were not already under one.
  /// </summary>
  /// <remarks>
  /// One statement, deliberately. Reading the previous state and writing the new one has to be
  /// atomic: AlarmOverrideExpiryService clears expired overrides concurrently, and doing this as
  /// two passes (one for "not yet overridden", one for "extend the existing") let a sweep land in
  /// between — the row matched neither pass, the activation was reported as "nothing happened", and
  /// AlarmEpisodeTracker then suppressed every repeat for the rest of the episode. The alarm was
  /// lost outright.
  ///
  /// Raw SQL because EF cannot express it: the answer depends on each row's value *before* the
  /// update, which needs a data-modifying CTE (see the raw-SQL exception in CLAUDE.md).
  ///
  /// Eligible is a stream available for recording that is either already under an alarm override
  /// (so its deadline is pushed out), or has no manual override and a base profile that is off or
  /// absent. A stream someone is deliberately recording is left alone.
  /// </remarks>
  public async Task<AlarmOverrideOutcome> ActivateAlarmOverrideAsync(
    string cameraId,
    string? streamName,
    DateTime until,
    CancellationToken ct,
    ulong expectedAssignmentRevision = 0,
    IReadOnlyDictionary<string, ulong>? expectedOverrideRevisions = null)
  {
    var expectedStreams = expectedOverrideRevisions?.Keys.ToArray() ?? [];
    var expectedRevisions = expectedOverrideRevisions?.Values.Select(v => (long)v).ToArray() ?? [];
    await using var command = _dataSource.CreateCommand("""
      WITH target AS (
        SELECT cs.stream_name, cs.alarm_override_until AS was_until
        FROM camera_stream cs
        LEFT JOIN recording_profile rp ON rp.id = cs.recording_profile_id
        WHERE cs.camera_id = $1::uuid
          AND ($2::text IS NULL OR cs.stream_name = $2)
          -- An expired fact must not install a lease even when a retry arrives late.
          AND $3 > now()
          -- A fact captured under another assignment revision belongs to an older ownership.
          AND ($4::bigint = 0 OR EXISTS (
            SELECT 1 FROM camera_setup cf
            WHERE cf.camera_id = cs.camera_id AND cf.assignment_revision = $4))
          -- A newer manual command on this stream advances override_revision; the old fact must
          -- not resurrect the lease that command cleared.
          AND (
            COALESCE(cardinality($5::text[]), 0) = 0
            OR NOT (cs.stream_name = ANY($5::text[]))
            OR cs.override_revision = (
              SELECT er.rev FROM unnest($5::text[], $6::bigint[]) AS er(name, rev)
              WHERE er.name = cs.stream_name
              LIMIT 1))
          -- A stream that is not available for recording is never a candidate: an alarm must not
          -- be a way around the flag.
          AND cs.recordable
          AND (cs.alarm_override_until IS NOT NULL
               OR (cs.override_profile_id IS NULL
                   AND (cs.recording_profile_id IS NULL OR rp.mode = 'off')))
      ),
      applied AS (
        UPDATE camera_stream cs
        SET -- The alarm lease is a deadline only; the manual override stays its own field.
            alarm_override_until = GREATEST(COALESCE(cs.alarm_override_until, $3), $3)
        FROM target t
        WHERE cs.camera_id = $1::uuid AND cs.stream_name = t.stream_name
        RETURNING t.was_until
      )
      SELECT
        count(*) FILTER (WHERE was_until IS NULL)     AS started,
        count(*) FILTER (WHERE was_until IS NOT NULL) AS extended
      FROM applied;
      """);

    command.Parameters.AddWithValue(cameraId);
    command.Parameters.AddWithValue((object?)streamName ?? DBNull.Value);
    command.Parameters.AddWithValue(until);
    command.Parameters.AddWithValue((long)expectedAssignmentRevision);
    command.Parameters.Add(new NpgsqlParameter
    {
      Value = expectedStreams,
      NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text,
    });
    command.Parameters.Add(new NpgsqlParameter
    {
      Value = expectedRevisions,
      NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Bigint,
    });

    await using var reader = await command.ExecuteReaderAsync(ct);
    if (!await reader.ReadAsync(ct))
      return new AlarmOverrideOutcome(false, false);

    return new AlarmOverrideOutcome(reader.GetInt64(0) > 0, reader.GetInt64(1) > 0);
  }

  /// Ends a timed override whose deadline has passed, returning the stream to its base profile.
  ///
  /// The deadline is re-checked in the UPDATE rather than trusted from the caller's earlier read:
  /// between listing an expired row and clearing it the override can be renewed — an alarm re-fires,
  /// or an operator extends the window — and an unconditional clear would then wipe a deadline that
  /// is once again in the future, cutting short recording somebody deliberately asked for.
  public async Task<bool> ClearAlarmOverrideAsync(string cameraId, string streamName, CancellationToken ct)
  {
    // Raw SQL because the clear and the durable pending marker have to commit in one statement:
    // once the override is gone, re-reading camera_stream cannot tell that it ever expired.
    await using var command = _dataSource.CreateCommand("""
      WITH cleared AS (
        UPDATE camera_stream
        SET alarm_override_until = NULL
        WHERE camera_id = $1::uuid AND stream_name = $2
          AND alarm_override_until IS NOT NULL AND alarm_override_until < $3
        RETURNING camera_id
      ),
      pending AS (
        INSERT INTO alarm_override_expiry_pending (camera_id)
        SELECT DISTINCT camera_id FROM cleared
        ON CONFLICT (camera_id) DO UPDATE
          SET generation = nextval('alarm_override_expiry_generation_seq')
        RETURNING camera_id, generation
      )
      SELECT count(*)::int FROM cleared;
      """);
    command.Parameters.AddWithValue(cameraId);
    command.Parameters.AddWithValue(streamName);
    command.Parameters.AddWithValue(DateTime.UtcNow);
    var cleared = Convert.ToInt32(await command.ExecuteScalarAsync(ct));
    return cleared > 0;
  }

  /// <summary>
  /// Cameras whose expired alarm override has been cleared but whose runtime change has not been
  /// published yet. Survives a VmsSingleton restart, unlike an in-memory queue.
  /// </summary>
  public async Task<List<PendingAlarmOverrideNotification>> ListPendingAlarmOverrideNotificationsAsync(
    CancellationToken ct)
  {
    await using var command = _dataSource.CreateCommand(
      "SELECT camera_id::text, generation FROM alarm_override_expiry_pending ORDER BY camera_id;");
    var result = new List<PendingAlarmOverrideNotification>();
    await using var reader = await command.ExecuteReaderAsync(ct);
    while (await reader.ReadAsync(ct))
      result.Add(new PendingAlarmOverrideNotification(reader.GetString(0), reader.GetInt64(1)));
    return result;
  }

  /// <summary>
  /// Drops pending markers only for the generation that was published. A concurrent expiry for the
  /// same camera advances the generation, so a stale acknowledgement leaves the newer marker in
  /// place. An acknowledgement failure is harmless: the next sweep re-announces the same tokens.
  /// </summary>
  public async Task AcknowledgeAlarmOverrideNotificationsAsync(
    IReadOnlyList<PendingAlarmOverrideNotification> pending, CancellationToken ct)
  {
    var pairs = new List<(Guid CameraId, long Generation)>();
    foreach (var item in pending)
    {
      if (Guid.TryParse(item.CameraId, out var id))
        pairs.Add((id, item.Generation));
    }
    var unique = pairs.Distinct().ToArray();
    if (unique.Length == 0)
      return;

    await using var command = _dataSource.CreateCommand("""
      DELETE FROM alarm_override_expiry_pending p
      USING unnest($1::uuid[], $2::bigint[]) AS a(camera_id, generation)
      WHERE p.camera_id = a.camera_id AND p.generation = a.generation;
      """);
    command.Parameters.Add(new NpgsqlParameter
    {
      Value = unique.Select(p => p.CameraId).ToArray(),
      NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid,
    });
    command.Parameters.Add(new NpgsqlParameter
    {
      Value = unique.Select(p => p.Generation).ToArray(),
      NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Bigint,
    });
    await command.ExecuteNonQueryAsync(ct);
  }

  public async Task<List<(string CameraId, string StreamName)>> ListAlarmOverrideStreamsAsync(CancellationToken ct)
  {
    await using var db = await dbFactory.CreateDbContextAsync(ct);
    var now = DateTime.UtcNow;
    var rows = await db.CameraStreams
      .Where(cs => cs.AlarmOverrideUntil != null && cs.AlarmOverrideUntil < now)
      .Select(cs => new { cs.CameraId, cs.StreamName })
      .ToListAsync(ct);
    return rows.Select(x => (x.CameraId, x.StreamName)).ToList();
  }

  /// <summary>
  /// Alarm leases still in force at <paramref name="utcNow"/>. A restarting Node's schedule
  /// runtime re-announces these so the media server and VmsFs reapply the override before the
  /// periodic loop starts.
  /// </summary>
  public async Task<List<(string CameraId, string StreamName, DateTime Until)>> ListActiveAlarmOverrideStreamsAsync(
    DateTime utcNow, CancellationToken ct)
  {
    await using var db = await dbFactory.CreateDbContextAsync(ct);
    var rows = await db.CameraStreams
      .Where(cs => cs.AlarmOverrideUntil != null && cs.AlarmOverrideUntil > utcNow)
      .Select(cs => new { cs.CameraId, cs.StreamName, cs.AlarmOverrideUntil })
      .ToListAsync(ct);
    return rows
      .Select(x => (x.CameraId, x.StreamName, DateTime.SpecifyKind(x.AlarmOverrideUntil!.Value, DateTimeKind.Utc)))
      .ToList();
  }

  public async Task<(bool Removed, IReadOnlyList<string> AffectedCameraIds)> RemoveRecordingProfileAsync(
    string id, CancellationToken ct)
  {
    await using var connection = await _dataSource.OpenConnectionAsync(ct);
    await using var tx = await connection.BeginTransactionAsync(ct);

    // Lock the profile row before collecting its cameras: a concurrent assignment takes a key-share
    // lock on this row and must either commit before the collection or fail after the delete,
    // never slip between the collection and ON DELETE SET NULL.
    bool exists;
    await using (var lockCmd = new NpgsqlCommand("""
      SELECT 1 FROM recording_profile WHERE id = $1::uuid AND is_builtin = false FOR UPDATE;
      """, connection, tx))
    {
      lockCmd.Parameters.AddWithValue(id);
      exists = await lockCmd.ExecuteScalarAsync(ct) is not null;
    }
    if (!exists)
    {
      await tx.CommitAsync(ct);
      return (false, []);
    }

    var profileId = Guid.Parse(id);
    var affected = await ListCamerasUsingProfileAsync(connection, tx, profileId, ct);

    await using (var delete = new NpgsqlCommand(
      "DELETE FROM recording_profile WHERE id = $1::uuid AND is_builtin = false;", connection, tx))
    {
      delete.Parameters.AddWithValue(id);
      await delete.ExecuteNonQueryAsync(ct);
    }
    await BumpConfigRevisionsAsync(connection, tx, affected, ct);

    await tx.CommitAsync(ct);
    return (true, affected);
  }

  private static async Task LoadStreamsAsync(
    NpgsqlConnection connection,
    IReadOnlyList<CameraSetup> cameras,
    CancellationToken ct)
  {
    if (cameras.Count == 0) return;

    var ids = cameras.Select(c => c.CameraId).ToArray();
    var index = cameras.ToDictionary(c => c.CameraId);

    await using var cmd = new NpgsqlCommand("""
      SELECT cs.camera_id::text, cs.stream_name, cs.profile_token, cs.path, cs.web_rtc,
             rp.id,  rp.name,  rp.mode,  rp.pre_record_seconds,  rp.post_record_seconds,  rp.segment_seconds,  rp.is_override_preset,  rp.is_builtin,
             ov.id,  ov.name,  ov.mode,  ov.pre_record_seconds,  ov.post_record_seconds,  ov.segment_seconds,  ov.is_override_preset,  ov.is_builtin,
             cs.disabled, cs.recordable, cs.declared_width, cs.declared_height, cs.override_revision,
             cs.runtime_counter
      FROM camera_stream cs
      LEFT JOIN recording_profile rp ON rp.id = cs.recording_profile_id
      -- A legacy alarm deadline without a manual override is still reported as the built-in
      -- continuous override to consumers that predate the local alarm lease split.
      LEFT JOIN recording_profile ov ON ov.id = COALESCE(
        cs.override_profile_id,
        CASE WHEN cs.alarm_override_until IS NOT NULL
             THEN '00000000-0000-0000-0000-000000000001'::uuid END)
      WHERE cs.camera_id = ANY($1::uuid[])
      ORDER BY cs.camera_id, cs.stream_name;
      """, connection);
    cmd.Parameters.AddWithValue(ids);

    await using var reader = await cmd.ExecuteReaderAsync(ct);
    while (await reader.ReadAsync(ct))
    {
      var camId = reader.GetString(0);
      if (!index.TryGetValue(camId, out var camera)) continue;

      var stream = new CameraStream
      {
        StreamName   = reader.GetString(1),
        ProfileToken = reader.GetString(2),
        Path         = reader.GetString(3),
        WebRtc       = reader.GetBoolean(4),
      };

      if (!reader.IsDBNull(5))
        stream.RecordingProfile = ReadRecordingProfileFromRow(reader, offset: 5);

      if (!reader.IsDBNull(13))
        stream.OverrideProfile = ReadRecordingProfileFromRow(reader, offset: 13);

      if (!reader.IsDBNull(21) && reader.GetBoolean(21))
        stream.Disabled = true;

      stream.Recordable = reader.GetBoolean(22);
      stream.DeclaredWidth = reader.GetInt32(23);
      stream.DeclaredHeight = reader.GetInt32(24);
      stream.OverrideRevision = (ulong)Math.Max(0, reader.GetInt64(25));
      stream.RecordingDecisionVersion = new RecordingDecisionVersion
      {
        RuntimeCounter = (ulong)Math.Max(0, reader.GetInt64(26)),
      };

      camera.Streams.Add(stream);
    }
  }

  private static RecordingProfile ReadRecordingProfile(NpgsqlDataReader reader) =>
    ReadRecordingProfileFromRow(reader, offset: 0);

  private static RecordingProfile ReadRecordingProfileFromRow(NpgsqlDataReader reader, int offset) =>
    new()
    {
      Id                = reader.GetGuid(offset).ToString(),
      Name              = reader.GetString(offset + 1),
      Mode              = ParseRecordingMode(reader.GetString(offset + 2)),
      PreRecordSeconds  = (uint)reader.GetInt32(offset + 3),
      PostRecordSeconds = (uint)reader.GetInt32(offset + 4),
      SegmentSeconds    = (uint)reader.GetInt32(offset + 5),
      IsOverridePreset  = reader.GetBoolean(offset + 6),
      IsBuiltin         = reader.GetBoolean(offset + 7),
    };

  private static string RecordingModeToDb(RecordingMode mode) => mode switch
  {
    RecordingMode.RecordingContinuous => "continuous",
    RecordingMode.RecordingPrealarm   => "prealarm",
    _                                 => "off",
  };

  private static RecordingMode ParseRecordingMode(string raw) =>
    raw.Trim().ToLowerInvariant() switch
    {
      "continuous" => RecordingMode.RecordingContinuous,
      "prealarm"   => RecordingMode.RecordingPrealarm,
      _            => RecordingMode.RecordingOff,
    };

  private static CameraSetup ReadCameraSetup(NpgsqlDataReader reader)
  {
    var setup = new CameraSetup
    {
      CameraId = reader.GetString(0),
      ServerId = reader.GetString(1),
    };

    if (!reader.IsDBNull(2) || !reader.IsDBNull(3))
      setup.Cred = new Credentials
      {
        User = reader.IsDBNull(2) ? string.Empty : reader.GetString(2),
        Pass = reader.IsDBNull(3) ? string.Empty : reader.GetString(3)
      };

    if (!reader.IsDBNull(4))
      setup.OnvifConn = new OnvifConnection
      {
        Ip    = reader.GetString(4),
        Port  = reader.IsDBNull(5) ? 0 : reader.GetInt32(5),
        Xaddr = reader.IsDBNull(6) ? string.Empty : reader.GetString(6)
      };

    if (!reader.IsDBNull(7))
      setup.MediaMtxServerId = reader.GetGuid(7).ToString();

    setup.OnvifEventsEnabled = reader.GetBoolean(8);
    setup.HasOnvifFilters    = reader.GetBoolean(9);
    setup.OnvifManaged       = reader.GetBoolean(10);

    setup.OnvifPollTimeoutSeconds = reader.GetInt32(11);
    setup.OnvifMessageLimit       = reader.GetInt32(12);
    setup.Name                    = reader.GetString(13);

    // Left unset when no media router is assigned — the browser then falls back to its default
    // ICE config instead of reading "no router" as "no STUN".
    if (!reader.IsDBNull(14))
      setup.EffectiveWebrtcStunUrl = reader.GetString(14);

    setup.EdgeBackfillStream = reader.IsDBNull(15) ? string.Empty : reader.GetString(15);
    setup.RoiTranscode = !reader.IsDBNull(16) && reader.GetBoolean(16);
    setup.RoiDelayHours = reader.IsDBNull(17) ? 0 : reader.GetDouble(17);
    setup.RoiMinCoverage = reader.IsDBNull(18) ? 0 : reader.GetDouble(18);
    setup.RoiMaxCoverage = reader.IsDBNull(19) ? 1 : reader.GetDouble(19);
    setup.OnvifMetadataDisabled = !reader.IsDBNull(20) && reader.GetBoolean(20);
    setup.HasTelemetry = !reader.IsDBNull(21) && reader.GetBoolean(21);
    setup.GeoFromDevice = !reader.IsDBNull(22) && reader.GetBoolean(22);
    setup.StoreTracks = reader.GetBoolean(23);
    if (!reader.IsDBNull(24))
      setup.EffectiveMediaMtxServerId = reader.GetString(24);
    setup.AssignmentRevision = (ulong)Math.Max(1, reader.GetInt64(25));

    return setup;
  }

  // ── MediaMTX server management ───────────────────────────────────────────

  public async Task<List<MediaMtxServer>> ListMediaMtxServersAsync(CancellationToken ct)
  {
    await using var command = _dataSource.CreateCommand("""
      SELECT id, name, host, webrtc_host, rtsp_port, webrtc_port, api_port, stun_url, server_id,
             publish_user, publish_pass, read_user, read_pass, transcode_hevc,
             external, shared_across_sites, site_prefix
      FROM media_mtx_server ORDER BY name;
      """);

    var result = new List<MediaMtxServer>();
    await using var reader = await command.ExecuteReaderAsync(ct);
    while (await reader.ReadAsync(ct))
      result.Add(ReadMediaMtxServer(reader));
    return result;
  }

  public async Task<IReadOnlyList<string>> UpsertMediaMtxServerAsync(MediaMtxServer server, CancellationToken ct)
  {
    await using var connection = await _dataSource.OpenConnectionAsync(ct);
    await using var tx = await connection.BeginTransactionAsync(ct);

    var restrictedNodeId = MediaMtxDestination.NonEmpty(server.ServerId);
    if (restrictedNodeId is not null)
    {
      await using var knownNode = new NpgsqlCommand(
        "SELECT 1 FROM media_server_node WHERE server_id = $1;", connection, tx);
      knownNode.Parameters.AddWithValue(restrictedNodeId);
      if (await knownNode.ExecuteScalarAsync(ct) is null)
        throw new InvalidOperationException(
          $"MediaMTX server '{server.Name}' cannot be restricted to unknown node '{restrictedNodeId}'");
    }

    // Narrowing or moving a server's allowed-node restriction while a camera override or a node
    // default still names it would silently leave an invalid destination behind. Require the
    // administrator to clear or replace those references first; never migrate them implicitly.
    if (Guid.TryParse(server.Id, out var existingId))
    {
      await using (var oldScope = new NpgsqlCommand(
        "SELECT server_id FROM media_mtx_server WHERE id = $1::uuid FOR UPDATE;", connection, tx))
      {
        oldScope.Parameters.Add(new NpgsqlParameter { Value = existingId, NpgsqlDbType = NpgsqlDbType.Uuid });
        var previous = await oldScope.ExecuteScalarAsync(ct) as string;
        var scopeChanged = !string.Equals(
          MediaMtxDestination.NonEmpty(previous), restrictedNodeId, StringComparison.Ordinal);
        if (scopeChanged && restrictedNodeId is not null)
        {
          await using var cameraRef = new NpgsqlCommand("""
            SELECT camera_id::text, server_id
            FROM camera_setup
            WHERE media_mtx_server_id = $1::uuid AND server_id <> $2
            LIMIT 1;
            """, connection, tx);
          cameraRef.Parameters.Add(new NpgsqlParameter { Value = existingId, NpgsqlDbType = NpgsqlDbType.Uuid });
          cameraRef.Parameters.AddWithValue(restrictedNodeId);
          await using (var reader = await cameraRef.ExecuteReaderAsync(ct))
          {
            if (await reader.ReadAsync(ct))
              throw new InvalidOperationException(
                $"MediaMTX server is assigned to camera '{reader.GetString(0)}' on node " +
                $"'{reader.GetString(1)}'; clear or replace that override before restricting the " +
                $"server to node '{restrictedNodeId}'");
          }

          await using var nodeRef = new NpgsqlCommand("""
            SELECT server_id
            FROM media_server_node
            WHERE media_mtx_server_id = $1::uuid AND server_id <> $2
            LIMIT 1;
            """, connection, tx);
          nodeRef.Parameters.Add(new NpgsqlParameter { Value = existingId, NpgsqlDbType = NpgsqlDbType.Uuid });
          nodeRef.Parameters.AddWithValue(restrictedNodeId);
          if (await nodeRef.ExecuteScalarAsync(ct) is string otherNode)
            throw new InvalidOperationException(
              $"MediaMTX server is the default destination of node '{otherNode}'; replace that " +
              $"node default before restricting the server to node '{restrictedNodeId}'");
        }
      }
    }

    if (server.SharedAcrossSites)
    {
      if (!server.External)
        throw new InvalidOperationException(
          $"MediaMTX server '{server.Name}' shared across Sites must be marked external");
      if (string.IsNullOrWhiteSpace(server.PublishUser) || string.IsNullOrEmpty(server.PublishPass) ||
          string.IsNullOrWhiteSpace(server.ReadUser) || string.IsNullOrEmpty(server.ReadPass))
        throw new InvalidOperationException(
          $"MediaMTX server '{server.Name}' shared across Sites needs its own non-empty publish " +
          "and read credentials; credentials of another Site's row must not be translated implicitly");
      if (string.IsNullOrWhiteSpace(server.Host))
        throw new InvalidOperationException(
          $"MediaMTX server '{server.Name}' shared across Sites needs a host");
    }
    string siteId;
    await using (var siteCommand = new NpgsqlCommand(
      "SELECT site_id::text FROM deployment WHERE id = 1;", connection, tx))
      siteId = (string)(await siteCommand.ExecuteScalarAsync(ct)
        ?? throw new InvalidOperationException("deployment site_id is missing"));
    var sitePrefix = server.SharedAcrossSites ? siteId : string.Empty;
    MediaMtxPaths.EnsurePrefix(sitePrefix);

    Guid id;
    await using (var command = new NpgsqlCommand("""
      INSERT INTO media_mtx_server (
        id, name, host, webrtc_host, rtsp_port, webrtc_port, api_port, stun_url, server_id,
        publish_user, publish_pass, read_user, read_pass, transcode_hevc,
        external, shared_across_sites, site_prefix)
      VALUES (
        COALESCE(NULLIF($1, '')::uuid, gen_random_uuid()), $2, $3, $4, $5, $6, $7, $8,
        NULLIF($9, ''), $10, $11, $12, $13, $14, $15, $16, $17)
      ON CONFLICT (id) DO UPDATE SET
        name        = EXCLUDED.name,
        host        = EXCLUDED.host,
        webrtc_host = EXCLUDED.webrtc_host,
        rtsp_port   = EXCLUDED.rtsp_port,
        webrtc_port = EXCLUDED.webrtc_port,
        api_port    = EXCLUDED.api_port,
        stun_url    = EXCLUDED.stun_url,
        server_id   = EXCLUDED.server_id,
        publish_user = EXCLUDED.publish_user,
        publish_pass = EXCLUDED.publish_pass,
        read_user    = EXCLUDED.read_user,
        read_pass    = EXCLUDED.read_pass,
        transcode_hevc = EXCLUDED.transcode_hevc,
        external = EXCLUDED.external,
        shared_across_sites = EXCLUDED.shared_across_sites,
        site_prefix = EXCLUDED.site_prefix
      RETURNING id;
      """, connection, tx))
    {
      command.Parameters.AddWithValue(server.Id ?? string.Empty);
      command.Parameters.AddWithValue(server.Name);
      command.Parameters.AddWithValue(server.Host);
      command.Parameters.AddWithValue(server.WebrtcHost);
      command.Parameters.AddWithValue(server.RtspPort);
      command.Parameters.AddWithValue(server.WebrtcPort);
      command.Parameters.AddWithValue(server.ApiPort);
      command.Parameters.AddWithValue(server.StunUrl ?? string.Empty);
      command.Parameters.AddWithValue(restrictedNodeId ?? string.Empty);
      command.Parameters.AddWithValue(server.PublishUser?.Trim() ?? string.Empty);
      command.Parameters.AddWithValue(server.PublishPass ?? string.Empty);
      command.Parameters.AddWithValue(server.ReadUser?.Trim() ?? string.Empty);
      command.Parameters.AddWithValue(server.ReadPass ?? string.Empty);
      command.Parameters.AddWithValue(server.TranscodeHevc);
      command.Parameters.AddWithValue(server.External);
      command.Parameters.AddWithValue(server.SharedAcrossSites);
      command.Parameters.AddWithValue(sitePrefix);
      id = (Guid)(await command.ExecuteScalarAsync(ct))!;
    }

    // The row's push target, transcode flag and STUN URL are embedded in every effective
    // consumer's configuration: explicit camera overrides and cameras inheriting a node default
    // that names this server. Moving their revisions lets the periodic resync see an edit whose
    // event was missed; the returned ids drive the addressed announcement after commit.
    var affected = new List<string>();
    await using (var bump = new NpgsqlCommand("""
      UPDATE device d
      SET config_revision = config_revision + 1
      FROM camera_setup cs
      WHERE d.id = cs.camera_id
        AND d.kind = 'camera'
        AND (cs.media_mtx_server_id = $1::uuid
             OR (cs.media_mtx_server_id IS NULL
                 AND cs.server_id IN (
                   SELECT n.server_id FROM media_server_node n
                   WHERE n.media_mtx_server_id = $1::uuid)))
      RETURNING d.id::text;
      """, connection, tx))
    {
      bump.Parameters.AddWithValue(id);
      await using var reader = await bump.ExecuteReaderAsync(ct);
      while (await reader.ReadAsync(ct))
        affected.Add(reader.GetString(0));
    }

    await tx.CommitAsync(ct);
    server.Id = id.ToString();
    affected.Sort(StringComparer.Ordinal);
    return affected;
  }

  public async Task<bool> RemoveMediaMtxServerAsync(string id, CancellationToken ct)
  {
    await using var connection = await _dataSource.OpenConnectionAsync(ct);
    await using var tx = await connection.BeginTransactionAsync(ct);

    // Lock the row first: a concurrent camera assignment/update takes a key-share lock on it
    // while validating the reference, so it either commits before this check or sees the row
    // gone; the FK is RESTRICT as the database-level backstop.
    bool exists;
    await using (var lockCmd = new NpgsqlCommand("""
      SELECT 1 FROM media_mtx_server WHERE id = $1::uuid FOR UPDATE;
      """, connection, tx))
    {
      lockCmd.Parameters.AddWithValue(id);
      exists = await lockCmd.ExecuteScalarAsync(ct) is not null;
    }
    if (!exists)
    {
      await tx.CommitAsync(ct);
      return false;
    }

    await using (var cameraRef = new NpgsqlCommand("""
      SELECT camera_id::text, server_id
      FROM camera_setup
      WHERE media_mtx_server_id = $1::uuid
      ORDER BY camera_id
      LIMIT 1;
      """, connection, tx))
    {
      cameraRef.Parameters.AddWithValue(id);
      await using var reader = await cameraRef.ExecuteReaderAsync(ct);
      if (await reader.ReadAsync(ct))
        throw new InvalidOperationException(
          $"MediaMTX server is assigned to camera '{reader.GetString(0)}' on node " +
          $"'{reader.GetString(1)}'; clear or replace that override before removing it");
    }

    await using (var nodeRef = new NpgsqlCommand("""
      SELECT server_id
      FROM media_server_node
      WHERE media_mtx_server_id = $1::uuid
      ORDER BY server_id
      LIMIT 1;
      """, connection, tx))
    {
      nodeRef.Parameters.AddWithValue(id);
      if (await nodeRef.ExecuteScalarAsync(ct) is string node)
        throw new InvalidOperationException(
          $"MediaMTX server is the default destination of node '{node}'; replace that " +
          "node default before removing it");
    }

    bool removed;
    await using (var delete = new NpgsqlCommand(
      "DELETE FROM media_mtx_server WHERE id = $1::uuid;", connection, tx))
    {
      delete.Parameters.AddWithValue(id);
      removed = await delete.ExecuteNonQueryAsync(ct) > 0;
    }

    await tx.CommitAsync(ct);
    return removed;
  }

  /// <summary>
  /// The effective MediaMTX destination for a camera, read-only: explicit camera override,
  /// otherwise its node default, otherwise none. The server must be allowed for the camera's node
  /// (own or shared); an unavailable or disallowed choice is never replaced by another server, and
  /// the inherited result is never written back over NULL.
  /// </summary>
  public async Task<MediaMtxServer?> ResolveMediaMtxServerAsync(string cameraId, CancellationToken ct)
  {
    await using var connection = await _dataSource.OpenConnectionAsync(ct);
    await using var command = new NpgsqlCommand("""
      SELECT m.id, m.name, m.host, m.webrtc_host, m.rtsp_port, m.webrtc_port, m.api_port, m.stun_url,
             m.server_id, m.publish_user, m.publish_pass, m.read_user, m.read_pass, m.transcode_hevc,
             m.external, m.shared_across_sites, m.site_prefix
      FROM camera_setup cs
      JOIN media_server_node n ON n.server_id = cs.server_id
      JOIN media_mtx_server m ON m.id = COALESCE(cs.media_mtx_server_id, n.media_mtx_server_id)
        AND (m.server_id IS NULL OR m.server_id = cs.server_id)
      WHERE cs.camera_id = $1::uuid;
      """, connection);
    command.Parameters.AddWithValue(cameraId);
    await using var reader = await command.ExecuteReaderAsync(ct);
    if (await reader.ReadAsync(ct))
      return ReadMediaMtxServer(reader);
    logger.LogDebug("No effective MediaMTX destination for camera '{CameraId}'", cameraId);
    return null;
  }

  /// offset lets the same mapper read the server columns when they sit behind other columns in a
  /// joined row.
  private static MediaMtxServer ReadMediaMtxServer(NpgsqlDataReader reader, int offset = 0) =>
    new()
    {
      Id         = reader.GetGuid(offset).ToString(),
      Name       = reader.GetString(offset + 1),
      Host       = reader.GetString(offset + 2),
      WebrtcHost = reader.GetString(offset + 3),
      RtspPort   = reader.GetInt32(offset + 4),
      WebrtcPort = reader.GetInt32(offset + 5),
      ApiPort    = reader.GetInt32(offset + 6),
      StunUrl    = reader.GetString(offset + 7),
      ServerId   = reader.IsDBNull(offset + 8) ? string.Empty : reader.GetString(offset + 8),
      PublishUser = reader.GetString(offset + 9),
      PublishPass = reader.GetString(offset + 10),
      ReadUser    = reader.GetString(offset + 11),
      ReadPass    = reader.GetString(offset + 12),
      TranscodeHevc = reader.GetBoolean(offset + 13),
      External = reader.GetBoolean(offset + 14),
      SharedAcrossSites = reader.GetBoolean(offset + 15),
      SitePrefix = reader.GetString(offset + 16),
    };

  // ── Monitor management ────────────────────────────────────────────────────

  public const string MonitorKindWall = "wall";
  public const string MonitorKindInvestigation = "investigation";

  /// <summary>
  /// Walls are visible to everyone; investigation boards only to their owner. This filter is the
  /// access boundary for private boards, so it lives in SQL rather than in the calling service.
  /// </summary>
  public async Task<List<MonitorSetup>> ListMonitorsAsync(string owner, CancellationToken ct)
  {
    await using var connection = await _dataSource.OpenConnectionAsync(ct);

    var monitors = new Dictionary<Guid, MonitorSetup>();
    var order    = new List<Guid>();

    await using (var cmd = new NpgsqlCommand("""
      SELECT id, name, layout, kind, owner FROM monitor
      WHERE kind = 'wall' OR owner = $1
      ORDER BY kind, name;
      """, connection))
    {
      cmd.Parameters.AddWithValue(owner);
      await using var reader = await cmd.ExecuteReaderAsync(ct);
      while (await reader.ReadAsync(ct))
      {
        var id = reader.GetGuid(0);
        monitors[id] = new MonitorSetup
        {
          MonitorId = id.ToString(),
          Name      = reader.GetString(1),
          Layout    = reader.GetString(2),
          Kind      = reader.GetString(3),
          Owner     = reader.GetString(4),
        };
        order.Add(id);
      }
    }

    if (monitors.Count == 0)
      return [];

    var idArray = order.ToArray();

    await using (var cmd = new NpgsqlCommand("""
      SELECT monitor_id, camera_id::text FROM monitor_camera
      WHERE monitor_id = ANY($1)
      ORDER BY monitor_id, position;
      """, connection))
    {
      cmd.Parameters.Add(new NpgsqlParameter { Value = idArray, NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid });
      await using var reader = await cmd.ExecuteReaderAsync(ct);
      while (await reader.ReadAsync(ct))
      {
        if (monitors.TryGetValue(reader.GetGuid(0), out var m))
          m.CameraIds.Add(reader.GetString(1));
      }
    }

    // The pinned stream is this caller's own; the camera in the slot is everyone's. Joined here so
    // a wall shared by several operators still answers each of them with their own pin.
    await using (var cmd = new NpgsqlCommand("""
      SELECT ms.monitor_id, ms.slot_index, ms.camera_id::text, COALESCE(p.stream_name, '')
      FROM monitor_slot ms
      LEFT JOIN monitor_slot_pref p
        ON p.monitor_id = ms.monitor_id AND p.slot_index = ms.slot_index AND p.owner = $2
      WHERE ms.monitor_id = ANY($1);
      """, connection))
    {
      cmd.Parameters.Add(new NpgsqlParameter { Value = idArray, NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid });
      cmd.Parameters.AddWithValue(owner);
      await using var reader = await cmd.ExecuteReaderAsync(ct);
      while (await reader.ReadAsync(ct))
      {
        if (monitors.TryGetValue(reader.GetGuid(0), out var m))
          m.Slots.Add(new MonitorSlot
          {
            SlotIndex  = reader.GetInt32(1),
            CameraId   = reader.GetString(2),
            StreamName = reader.GetString(3),
          });
      }
    }

    return order.Select(id => monitors[id]).ToList();
  }

  /// <summary>
  /// Pins a slot to one stream for this operator, or releases it back to automatic selection when
  /// <paramref name="streamName"/> is empty. Releasing deletes the row rather than storing an empty
  /// one: automatic is the default, and a table of rows saying "default" is a table nobody can read.
  /// </summary>
  public async Task SetMonitorSlotStreamAsync(
    string owner, Guid monitorId, int slotIndex, string streamName, CancellationToken ct)
  {
    if (string.IsNullOrEmpty(streamName))
    {
      await using var deleteCmd = _dataSource.CreateCommand("""
        DELETE FROM monitor_slot_pref
        WHERE owner = $1 AND monitor_id = $2 AND slot_index = $3;
        """);
      deleteCmd.Parameters.AddWithValue(owner);
      deleteCmd.Parameters.AddWithValue(monitorId);
      deleteCmd.Parameters.AddWithValue(slotIndex);
      await deleteCmd.ExecuteNonQueryAsync(ct);
      return;
    }

    await using var command = _dataSource.CreateCommand("""
      INSERT INTO monitor_slot_pref (owner, monitor_id, slot_index, stream_name)
      VALUES ($1, $2, $3, $4)
      ON CONFLICT (owner, monitor_id, slot_index) DO UPDATE SET stream_name = EXCLUDED.stream_name;
      """);
    command.Parameters.AddWithValue(owner);
    command.Parameters.AddWithValue(monitorId);
    command.Parameters.AddWithValue(slotIndex);
    command.Parameters.AddWithValue(streamName);
    await command.ExecuteNonQueryAsync(ct);
  }

  public async Task<int> CountInvestigationBoardsAsync(string owner, CancellationToken ct)
  {
    await using var command = _dataSource.CreateCommand(
      "SELECT COUNT(*) FROM monitor WHERE kind = 'investigation' AND owner = $1;");
    command.Parameters.AddWithValue(owner);
    return (int)(long)(await command.ExecuteScalarAsync(ct) ?? 0L);
  }

  /// <summary>
  /// Returns null when the monitor exists but belongs to somebody else. kind and owner are set on
  /// insert only — an update never reassigns them, so ownership cannot be taken over by upserting
  /// over an existing id.
  /// </summary>
  public async Task<MonitorSetup?> UpsertMonitorAsync(MonitorSetup request, CancellationToken ct)
  {
    await using var command = _dataSource.CreateCommand("""
      INSERT INTO monitor (id, name, layout, kind, owner)
      VALUES (COALESCE(NULLIF($1, '')::uuid, gen_random_uuid()), $2, $3, $4, $5)
      ON CONFLICT (id) DO UPDATE SET
        name   = EXCLUDED.name,
        layout = EXCLUDED.layout
      WHERE monitor.kind = 'wall' OR monitor.owner = $5
      RETURNING id;
      """);
    command.Parameters.AddWithValue(request.MonitorId ?? string.Empty);
    command.Parameters.AddWithValue(request.Name);
    command.Parameters.AddWithValue(request.Layout);
    command.Parameters.AddWithValue(string.IsNullOrEmpty(request.Kind) ? MonitorKindWall : request.Kind);
    command.Parameters.AddWithValue(request.Owner ?? string.Empty);
    var id = await command.ExecuteScalarAsync(ct);
    // No row back means the ON CONFLICT update was filtered out — the id exists and is not ours.
    if (id is null)
      return null;

    request.MonitorId = id.ToString() ?? request.MonitorId;
    return request;
  }

  public async Task<bool> RemoveMonitorAsync(string monitorId, string owner, CancellationToken ct)
  {
    await using var command = _dataSource.CreateCommand(
      "DELETE FROM monitor WHERE id = $1::uuid AND (kind = 'wall' OR owner = $2);");
    command.Parameters.AddWithValue(monitorId);
    command.Parameters.AddWithValue(owner);
    return await command.ExecuteNonQueryAsync(ct) > 0;
  }

  public async Task<bool> SetMonitorCamerasAsync(string monitorId, IEnumerable<string> cameraIds, string owner, CancellationToken ct)
  {
    await using var connection = await _dataSource.OpenConnectionAsync(ct);
    await using var tx = await connection.BeginTransactionAsync(ct);

    if (!await IsWritableAsync(connection, tx, monitorId, owner, ct))
      return false;

    await using (var del = new NpgsqlCommand(
      "DELETE FROM monitor_camera WHERE monitor_id = $1::uuid;", connection, tx))
    {
      del.Parameters.AddWithValue(monitorId);
      await del.ExecuteNonQueryAsync(ct);
    }

    var pool = cameraIds as IList<string> ?? cameraIds.ToList();

    // Only slots whose camera left the pool are dropped. Clearing every slot here would empty the
    // whole grid each time one camera is added, which is exactly what adding a camera to an
    // investigation board does.
    await using (var delSlots = new NpgsqlCommand(
      "DELETE FROM monitor_slot WHERE monitor_id = $1::uuid AND camera_id <> ALL($2::uuid[]);", connection, tx))
    {
      delSlots.Parameters.AddWithValue(monitorId);
      delSlots.Parameters.Add(new NpgsqlParameter { Value = pool.ToArray(), NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text });
      await delSlots.ExecuteNonQueryAsync(ct);
    }

    int pos = 0;
    foreach (var cameraId in pool)
    {
      await using var ins = new NpgsqlCommand("""
        INSERT INTO monitor_camera (monitor_id, camera_id, position)
        VALUES ($1::uuid, $2::uuid, $3);
        """, connection, tx);
      ins.Parameters.AddWithValue(monitorId);
      ins.Parameters.AddWithValue(cameraId);
      ins.Parameters.AddWithValue(pos++);
      await ins.ExecuteNonQueryAsync(ct);
    }

    await tx.CommitAsync(ct);
    return true;
  }

  public async Task<bool> SetMonitorSlotAsync(string monitorId, int slotIndex, string cameraId, string owner, CancellationToken ct)
  {
    // The ownership check is part of the same statement rather than a preceding SELECT: a slot
    // change is a single write and must not be racing a concurrent delete of the board.
    await using var command = _dataSource.CreateCommand("""
      INSERT INTO monitor_slot (monitor_id, slot_index, camera_id)
      SELECT $1::uuid, $2, $3::uuid
      WHERE EXISTS (
        SELECT 1 FROM monitor WHERE id = $1::uuid AND (kind = 'wall' OR owner = $4))
      ON CONFLICT (monitor_id, slot_index) DO UPDATE SET camera_id = EXCLUDED.camera_id;
      """);
    command.Parameters.AddWithValue(monitorId);
    command.Parameters.AddWithValue(slotIndex);
    command.Parameters.AddWithValue(cameraId);
    command.Parameters.AddWithValue(owner);
    return await command.ExecuteNonQueryAsync(ct) > 0;
  }

  public async Task<bool> ClearMonitorSlotAsync(string monitorId, int slotIndex, string owner, CancellationToken ct)
  {
    await using var command = _dataSource.CreateCommand("""
      DELETE FROM monitor_slot
      WHERE monitor_id = $1::uuid AND slot_index = $2
        AND EXISTS (
          SELECT 1 FROM monitor WHERE id = $1::uuid AND (kind = 'wall' OR owner = $3));
      """);
    command.Parameters.AddWithValue(monitorId);
    command.Parameters.AddWithValue(slotIndex);
    command.Parameters.AddWithValue(owner);
    return await command.ExecuteNonQueryAsync(ct) > 0;
  }

  /// <summary>
  /// Copies a board to another user, who becomes its owner — sharing an investigation hands over
  /// an independent board rather than granting access to the original.
  /// Returns null when the source is not the caller's to copy.
  /// </summary>
  public async Task<MonitorSetup?> CopyMonitorAsync(
    string monitorId,
    string owner,
    string targetOwner,
    CancellationToken ct)
  {
    await using var connection = await _dataSource.OpenConnectionAsync(ct);
    await using var tx = await connection.BeginTransactionAsync(ct);

    string sourceName;
    string sourceLayout;
    await using (var cmd = new NpgsqlCommand(
      "SELECT name, layout FROM monitor WHERE id = $1::uuid AND owner = $2;", connection, tx))
    {
      cmd.Parameters.AddWithValue(monitorId);
      cmd.Parameters.AddWithValue(owner);
      await using var reader = await cmd.ExecuteReaderAsync(ct);
      if (!await reader.ReadAsync(ct))
        return null;
      sourceName   = reader.GetString(0);
      sourceLayout = reader.GetString(1);
    }

    var baseName = string.IsNullOrEmpty(owner) ? sourceName : $"{sourceName} (from {owner})";
    var name = await FreeMonitorNameAsync(connection, tx, baseName, targetOwner, ct);

    Guid newId;
    await using (var cmd = new NpgsqlCommand("""
      INSERT INTO monitor (name, layout, kind, owner)
      VALUES ($1, $2, 'investigation', $3)
      RETURNING id;
      """, connection, tx))
    {
      cmd.Parameters.AddWithValue(name);
      cmd.Parameters.AddWithValue(sourceLayout);
      cmd.Parameters.AddWithValue(targetOwner);
      newId = (Guid)(await cmd.ExecuteScalarAsync(ct))!;
    }

    await using (var cmd = new NpgsqlCommand("""
      INSERT INTO monitor_camera (monitor_id, position, camera_id)
      SELECT $1::uuid, position, camera_id FROM monitor_camera WHERE monitor_id = $2::uuid;
      """, connection, tx))
    {
      cmd.Parameters.AddWithValue(newId);
      cmd.Parameters.AddWithValue(monitorId);
      await cmd.ExecuteNonQueryAsync(ct);
    }

    await using (var cmd = new NpgsqlCommand("""
      INSERT INTO monitor_slot (monitor_id, slot_index, camera_id)
      SELECT $1::uuid, slot_index, camera_id FROM monitor_slot WHERE monitor_id = $2::uuid;
      """, connection, tx))
    {
      cmd.Parameters.AddWithValue(newId);
      cmd.Parameters.AddWithValue(monitorId);
      await cmd.ExecuteNonQueryAsync(ct);
    }

    await tx.CommitAsync(ct);

    var copy = new MonitorSetup
    {
      MonitorId = newId.ToString(),
      Name      = name,
      Layout    = sourceLayout,
      Kind      = MonitorKindInvestigation,
      Owner     = targetOwner,
    };
    return copy;
  }

  private static async Task<bool> IsWritableAsync(
    NpgsqlConnection connection,
    NpgsqlTransaction tx,
    string monitorId,
    string owner,
    CancellationToken ct)
  {
    await using var cmd = new NpgsqlCommand(
      "SELECT 1 FROM monitor WHERE id = $1::uuid AND (kind = 'wall' OR owner = $2);", connection, tx);
    cmd.Parameters.AddWithValue(monitorId);
    cmd.Parameters.AddWithValue(owner);
    return await cmd.ExecuteScalarAsync(ct) is not null;
  }

  // Names are unique per (name, kind, owner); a copy sent twice must not fail on the second send.
  private static async Task<string> FreeMonitorNameAsync(
    NpgsqlConnection connection,
    NpgsqlTransaction tx,
    string baseName,
    string owner,
    CancellationToken ct)
  {
    for (var attempt = 1; ; attempt++)
    {
      var candidate = attempt == 1 ? baseName : $"{baseName} {attempt}";
      await using var cmd = new NpgsqlCommand(
        "SELECT 1 FROM monitor WHERE name = $1 AND kind = 'investigation' AND owner = $2;",
        connection, tx);
      cmd.Parameters.AddWithValue(candidate);
      cmd.Parameters.AddWithValue(owner);
      if (await cmd.ExecuteScalarAsync(ct) is null)
        return candidate;
    }
  }

  // ── ONVIF alarm filters ───────────────────────────────────────────────────

  public async Task<List<OnvifAlarmFilter>> ListOnvifAlarmFiltersAsync(string cameraId, CancellationToken ct)
  {
    await using var db = await dbFactory.CreateDbContextAsync(ct);
    var rows = await db.OnvifAlarmFilters
      .Where(f => f.CameraId == cameraId)
      .OrderBy(f => f.Id)
      .ToListAsync(ct);
    return rows.Select(ToProto).ToList();
  }

  public async Task<OnvifAlarmFilter> UpsertOnvifAlarmFilterAsync(OnvifAlarmFilter filter, CancellationToken ct)
  {
    await using var db = await dbFactory.CreateDbContextAsync(ct);
    await using var tx = await db.Database.BeginTransactionAsync(ct);

    DbOnvifAlarmFilter entity;
    if (Guid.TryParse(filter.Id, out var existingId))
    {
      entity = await db.OnvifAlarmFilters.FindAsync([existingId], ct)
               ?? db.OnvifAlarmFilters.Add(new DbOnvifAlarmFilter { Id = existingId, CameraId = filter.CameraId }).Entity;
    }
    else
    {
      entity = db.OnvifAlarmFilters.Add(new DbOnvifAlarmFilter { Id = Guid.NewGuid(), CameraId = filter.CameraId }).Entity;
    }

    entity.FilterText     = filter.FilterText;
    entity.TimeoutSeconds = filter.TimeoutSeconds;
    entity.TextFilter     = filter.TextFilter;

    await db.SaveChangesAsync(ct);
    await BumpConfigRevisionsAsync(db, [entity.CameraId], ct);
    await tx.CommitAsync(ct);
    return ToProto(entity);
  }

  public async Task<(bool Removed, string? CameraId)> RemoveOnvifAlarmFilterAsync(string id, CancellationToken ct)
  {
    if (!Guid.TryParse(id, out var guid)) return (false, null);
    await using var db = await dbFactory.CreateDbContextAsync(ct);
    await using var tx = await db.Database.BeginTransactionAsync(ct);
    var filter = await db.OnvifAlarmFilters.FindAsync([guid], ct);
    if (filter == null) return (false, null);
    db.OnvifAlarmFilters.Remove(filter);
    await db.SaveChangesAsync(ct);
    await BumpConfigRevisionsAsync(db, [filter.CameraId], ct);
    await tx.CommitAsync(ct);
    return (true, filter.CameraId);
  }

  private static OnvifAlarmFilter ToProto(DbOnvifAlarmFilter row) =>
    new()
    {
      Id             = row.Id.ToString(),
      CameraId       = row.CameraId,
      FilterText     = row.FilterText,
      TimeoutSeconds = row.TimeoutSeconds,
      TextFilter     = row.TextFilter,
    };

  public async Task SubscribeOnvifEventsAsync(string cameraId, CancellationToken ct)
  {
    await using var cmd = _dataSource.CreateCommand("""
      WITH updated AS (
        INSERT INTO onvif_event_subscription (camera_id, subscribed) VALUES ($1::uuid, true)
        ON CONFLICT (camera_id) DO NOTHING
        RETURNING camera_id
      ),
      bumped AS (
        UPDATE device
        SET config_revision = config_revision + 1
        WHERE id IN (SELECT DISTINCT camera_id FROM updated) AND kind = 'camera'
      )
      SELECT count(*)::int FROM updated;
      """);
    cmd.Parameters.AddWithValue(cameraId);
    await cmd.ExecuteScalarAsync(ct);
  }

  public async Task UnsubscribeOnvifEventsAsync(string cameraId, CancellationToken ct)
  {
    await using var cmd = _dataSource.CreateCommand("""
      WITH updated AS (
        DELETE FROM onvif_event_subscription WHERE camera_id = $1::uuid RETURNING camera_id
      ),
      bumped AS (
        UPDATE device
        SET config_revision = config_revision + 1
        WHERE id IN (SELECT DISTINCT camera_id FROM updated) AND kind = 'camera'
      )
      SELECT count(*)::int FROM updated;
      """);
    cmd.Parameters.AddWithValue(cameraId);
    await cmd.ExecuteScalarAsync(ct);
  }

  public async Task SetOnvifSubscribedAsync(string cameraId, bool subscribed, CancellationToken ct)
  {
    await using var cmd = _dataSource.CreateCommand("""
      WITH updated AS (
        UPDATE onvif_event_subscription SET subscribed = $2
        WHERE camera_id = $1::uuid
        RETURNING camera_id
      ),
      bumped AS (
        UPDATE device
        SET config_revision = config_revision + 1
        WHERE id IN (SELECT DISTINCT camera_id FROM updated) AND kind = 'camera'
      )
      SELECT count(*)::int FROM updated;
      """);
    cmd.Parameters.AddWithValue(cameraId);
    cmd.Parameters.AddWithValue(subscribed);
    await cmd.ExecuteScalarAsync(ct);
  }

  public async Task<List<(string CameraId, bool Subscribed, int PollTimeoutSeconds, int MessageLimit)>> ListOnvifSubscriptionsAsync(CancellationToken ct)
  {
    await using var cmd = _dataSource.CreateCommand(
      "SELECT camera_id::text, subscribed, poll_timeout_seconds, message_limit FROM onvif_event_subscription ORDER BY camera_id;");
    var result = new List<(string, bool, int, int)>();
    await using var reader = await cmd.ExecuteReaderAsync(ct);
    while (await reader.ReadAsync(ct))
      result.Add((reader.GetString(0), reader.GetBoolean(1), reader.GetInt32(2), reader.GetInt32(3)));
    return result;
  }

  public async Task SetOnvifPollConfigAsync(string cameraId, int pollTimeoutSeconds, int messageLimit, CancellationToken ct)
  {
    await using var cmd = _dataSource.CreateCommand("""
      WITH updated AS (
        UPDATE onvif_event_subscription
        SET poll_timeout_seconds = $2, message_limit = $3
        WHERE camera_id = $1::uuid
        RETURNING camera_id
      ),
      bumped AS (
        UPDATE device
        SET config_revision = config_revision + 1
        WHERE id IN (SELECT DISTINCT camera_id FROM updated) AND kind = 'camera'
      )
      SELECT count(*)::int FROM updated;
      """);
    cmd.Parameters.AddWithValue(cameraId);
    cmd.Parameters.AddWithValue(pollTimeoutSeconds);
    cmd.Parameters.AddWithValue(messageLimit);
    await cmd.ExecuteScalarAsync(ct);
  }

  /// <summary>A camera that never had a state row has never been armed by the map — off.</summary>
  public async Task<bool> GetCameraArmedAsync(string cameraId, CancellationToken ct)
  {
    await using var cmd = _dataSource.CreateCommand(
      "SELECT armed FROM camera_states WHERE camera_id = $1::uuid;");
    cmd.Parameters.AddWithValue(cameraId);

    await using var reader = await cmd.ExecuteReaderAsync(ct);
    return await reader.ReadAsync(ct) && reader.GetBoolean(0);
  }

  // The same state for a page's worth of cameras. Only rows that exist are returned: a camera that
  // never had one has never been armed by the map, exactly as the single read says. Callers default
  // the missing.
  public async Task<Dictionary<string, bool>> GetCameraArmedManyAsync(
    IReadOnlyCollection<string> cameraIds, CancellationToken ct)
  {
    var ids = cameraIds
      .Distinct(StringComparer.Ordinal)
      .Select(id => Guid.TryParse(id, out var guid) ? guid : (Guid?)null)
      .Where(guid => guid.HasValue)
      .Select(guid => guid!.Value)
      .Distinct()
      .ToArray();
    var result = new Dictionary<string, bool>(StringComparer.Ordinal);
    if (ids.Length == 0)
      return result;

    await using var cmd = _dataSource.CreateCommand(
      "SELECT camera_id::text, armed FROM camera_states WHERE camera_id = ANY($1::uuid[]);");
    cmd.Parameters.AddWithValue(ids);

    await using var reader = await cmd.ExecuteReaderAsync(ct);
    while (await reader.ReadAsync(ct))
      result[reader.GetString(0)] = reader.GetBoolean(1);

    return result;
  }

  /// <summary>
  /// The camera's effective flag, for the services near the hardware. The map is the only writer:
  /// it resolves the flag from the camera's arming mode or the zone the camera stands in.
  /// </summary>
  public async Task<bool> SetCameraEffectiveArmedAsync(string cameraId, bool armed, CancellationToken ct)
  {
    await using var cmd = _dataSource.CreateCommand("""
      INSERT INTO camera_states (camera_id, armed) VALUES ($1::uuid, $2)
      ON CONFLICT (camera_id) DO UPDATE
        SET armed = EXCLUDED.armed
        WHERE camera_states.armed IS DISTINCT FROM EXCLUDED.armed
      RETURNING 1;
      """);
    cmd.Parameters.AddWithValue(cameraId);
    cmd.Parameters.AddWithValue(armed);
    return await cmd.ExecuteScalarAsync(ct) is not null;
  }

  // ── Analytics watches (1:1 per camera, mirrors onvif_event_subscription) ─

  public async Task<List<AnalyticsWatch>> ListAnalyticsWatchesAsync(
    string? cameraId, string? serverId, CancellationToken ct)
  {
    await using var db = await dbFactory.CreateDbContextAsync(ct);
    // Only active cameras are watched: a camera in the trash keeps its analytics_watch row for a
    // later restore, but VmsAnalytics must stop working on it at once.
    var activeCameras = db.Devices
      .Where(d => d.Kind == DeviceKinds.Camera && d.Status == DeviceStatuses.Active)
      .Select(d => d.Id);
    var stoppedCameras = db.NodeCameraAssignmentFences
      .Where(f => f.StopMoveId != null)
      .Select(f => f.CameraId);
    var purgedCameras = await db.NodeDevicePurgeTombstones.AsNoTracking()
      .Select(t => t.DeviceId)
      .ToListAsync(ct);
    var query = db.AnalyticsWatches.Where(
      w => activeCameras.Contains(w.CameraId)
        && !stoppedCameras.Contains(w.CameraId)
        && !purgedCameras.Contains(w.CameraId));
    if (!string.IsNullOrWhiteSpace(serverId))
    {
      // Node-scoped instance: only cameras whose media server is this node.
      var nodeCameras = db.CameraSetups
        .Where(c => c.ServerId == serverId)
        .Select(c => c.CameraId);
      query = query.Where(w => nodeCameras.Contains(w.CameraId));
    }
    if (!string.IsNullOrWhiteSpace(cameraId))
      query = query.Where(w => w.CameraId == cameraId);

    var rows = await query.OrderBy(w => w.CameraId).ToListAsync(ct);
    // Armed for every row in one query. Asking per row turned a list of N watches into N+1 round
    // trips, which is what GetCameraAnalyticsSourcesAsync below deliberately avoids as well.
    var armed = await ArmedByCameraAsync(db, rows.Select(r => r.CameraId), ct);
    return rows.Select(r => ToAnalyticsWatchProto(r, armed.GetValueOrDefault(r.CameraId))).ToList();
  }

  /// Armed flags for these cameras, keyed by camera id. Cameras with no camera_states row are
  /// absent -- callers treat that as not armed.
  private static async Task<Dictionary<string, bool>> ArmedByCameraAsync(
    VmsCfgDbContext db, IEnumerable<string> cameraIds, CancellationToken ct)
  {
    var ids = cameraIds.Distinct().ToList();
    if (ids.Count == 0) return [];
    return await db.CameraStates.Where(c => ids.Contains(c.CameraId))
      .ToDictionaryAsync(c => c.CameraId, c => c.Armed, ct);
  }

  public async Task<AnalyticsWatch> UpsertAnalyticsWatchAsync(AnalyticsWatch watch, CancellationToken ct)
  {
    await using var db = await dbFactory.CreateDbContextAsync(ct);

    var entity = await db.AnalyticsWatches.FindAsync([watch.CameraId], ct)
                 ?? db.AnalyticsWatches.Add(new DbAnalyticsWatch { CameraId = watch.CameraId }).Entity;

    entity.StreamName = watch.StreamName;
    entity.Enabled = watch.Enabled;
    entity.Classes = string.Join(',', watch.Classes);
    entity.MinConfidence = watch.MinConfidence;
    entity.SampleFps = (int)watch.SampleFps;
    entity.AttachDebugCrops = watch.AttachDebugCrops;
    entity.StoreEmbeddings = watch.StoreEmbeddings;
    // 0 means "not supplied" (proto3 scalars have no presence) — keep whatever is stored rather
    // than silently collapsing an existing timeout to zero.
    if (watch.TimeoutSeconds > 0) entity.TimeoutSeconds = (int)watch.TimeoutSeconds;

    await db.SaveChangesAsync(ct);
    return await ToAnalyticsWatchProtoAsync(entity, ct);
  }

  public async Task<bool> RemoveAnalyticsWatchAsync(string cameraId, CancellationToken ct)
  {
    await using var db = await dbFactory.CreateDbContextAsync(ct);
    var watch = await db.AnalyticsWatches.FindAsync([cameraId], ct);
    if (watch == null) return false;
    db.AnalyticsWatches.Remove(watch);
    await db.SaveChangesAsync(ct);
    return true;
  }

  // ── Analytics sources, aggregated per camera ────────────────────────────

  /// Every analytics source a camera has, in one pass. Five queries regardless of how many cameras
  /// are asked for -- the four tables that hold the configuration plus the filter counts -- because
  /// the caller renders all of them at once and per-camera round trips are what this replaces.
  ///
  /// Read-only on purpose: writes stay on the per-source RPCs, each of which carries its own side
  /// effects (cache invalidation, the camera-state-changed topic, the analytics control plane).
  ///
  /// The camera set comes from camera_setup, so a camera with no rows in any of the other tables
  /// still appears -- with every source off, which is the honest answer and a different one from
  /// "no such camera".
  public async Task<List<CameraAnalyticsSources>> GetCameraAnalyticsSourcesAsync(
    IReadOnlyCollection<string> cameraIds, CancellationToken ct)
  {
    await using var db = await dbFactory.CreateDbContextAsync(ct);

    var wanted = cameraIds.Distinct().ToList();
    var setupQuery = db.CameraSetups.AsQueryable();
    if (wanted.Count > 0) setupQuery = setupQuery.Where(c => wanted.Contains(c.CameraId));
    var setups = await setupQuery.OrderBy(c => c.CameraId).ToListAsync(ct);
    if (setups.Count == 0) return [];

    var ids = setups.Select(c => c.CameraId).ToList();

    var watches = await db.AnalyticsWatches.Where(w => ids.Contains(w.CameraId))
      .ToDictionaryAsync(w => w.CameraId, ct);
    var subs = await db.OnvifEventSubscriptions.Where(x => ids.Contains(x.CameraId))
      .ToDictionaryAsync(x => x.CameraId, ct);
    var filterCounts = await db.OnvifAlarmFilters.Where(f => ids.Contains(f.CameraId))
      .GroupBy(f => f.CameraId)
      .Select(g => new { CameraId = g.Key, Count = g.Count() })
      .ToDictionaryAsync(x => x.CameraId, x => x.Count, ct);
    var armed = await ArmedByCameraAsync(db, ids, ct);

    var result = new List<CameraAnalyticsSources>(setups.Count);
    foreach (var setup in setups)
    {
      var entry = new CameraAnalyticsSources
      {
        CameraId = setup.CameraId,
        OnvifMetadata = new OnvifMetadataSourceState { Accepted = !setup.OnvifMetadataDisabled },
      };

      // Armed is read only to fill the watch's own mirror of it; nothing here is about arming,
      // which is camera-wide and set from the monitor.
      if (watches.TryGetValue(setup.CameraId, out var watch))
        entry.Cv = ToAnalyticsWatchProto(watch, armed.GetValueOrDefault(setup.CameraId));

      // Absent row means the camera is not managed for ONVIF events at all -- which is not the
      // same as being managed and unsubscribed, and the tab shows the two differently.
      subs.TryGetValue(setup.CameraId, out var sub);
      entry.OnvifEvents = new OnvifEventsSourceState
      {
        Managed            = sub is not null,
        Subscribed         = sub?.Subscribed ?? false,
        PollTimeoutSeconds = sub?.PollTimeoutSeconds ?? 0,
        MessageLimit       = sub?.MessageLimit ?? 0,
        FilterCount        = filterCounts.GetValueOrDefault(setup.CameraId),
      };

      result.Add(entry);
    }
    return result;
  }

  private async Task<AnalyticsWatch> ToAnalyticsWatchProtoAsync(DbAnalyticsWatch row, CancellationToken ct)
    => ToAnalyticsWatchProto(row, await GetCameraArmedAsync(row.CameraId, ct));

  private static AnalyticsWatch ToAnalyticsWatchProto(DbAnalyticsWatch row, bool armed)
  {
    var proto = new AnalyticsWatch
    {
      CameraId         = row.CameraId,
      StreamName       = row.StreamName,
      Enabled          = row.Enabled,
      MinConfidence    = row.MinConfidence,
      SampleFps        = (uint)row.SampleFps,
      Armed            = armed,
      AttachDebugCrops = row.AttachDebugCrops,
      TimeoutSeconds   = (uint)row.TimeoutSeconds,
      StoreEmbeddings  = row.StoreEmbeddings,
    };
    proto.Classes.AddRange(row.Classes.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
    return proto;
  }

  // ── PTZ calibration (1:1 per camera) ──────────────────────────────────────

  public async Task<PtzCalibration?> GetPtzCalibrationAsync(string cameraId, CancellationToken ct)
  {
    await using var db = await dbFactory.CreateDbContextAsync(ct);
    var row = await db.PtzCalibrations.FindAsync([cameraId], ct);
    return row is null ? null : ToPtzCalibrationProto(row);
  }

  public async Task<PtzCalibration> UpsertPtzCalibrationAsync(PtzCalibration calibration, CancellationToken ct)
  {
    await using var db = await dbFactory.CreateDbContextAsync(ct);
    await using var tx = await db.Database.BeginTransactionAsync(ct);
    var entity = await db.PtzCalibrations.FindAsync([calibration.CameraId], ct)
                 ?? db.PtzCalibrations.Add(new DbPtzCalibration { CameraId = calibration.CameraId }).Entity;

    entity.PanDx = calibration.PanDx;
    entity.PanDy = calibration.PanDy;
    entity.TiltDx = calibration.TiltDx;
    entity.TiltDy = calibration.TiltDy;
    entity.Confidence = calibration.Confidence;
    entity.CalibratedAt = calibration.CalibratedAt?.ToDateTime() ?? DateTime.UtcNow;
    entity.Method = calibration.Method switch
    {
      PtzCalibrationMethod.PtzCalibrationWizard => "wizard",
      PtzCalibrationMethod.PtzCalibrationAuto => "auto",
      _ => "auto",
    };

    await db.SaveChangesAsync(ct);
    await BumpConfigRevisionsAsync(db, [calibration.CameraId], ct);
    await tx.CommitAsync(ct);
    return ToPtzCalibrationProto(entity);
  }

  public async Task<bool> RemovePtzCalibrationAsync(string cameraId, CancellationToken ct)
  {
    await using var db = await dbFactory.CreateDbContextAsync(ct);
    await using var tx = await db.Database.BeginTransactionAsync(ct);
    var row = await db.PtzCalibrations.FindAsync([cameraId], ct);
    if (row is null) return false;
    db.PtzCalibrations.Remove(row);
    await db.SaveChangesAsync(ct);
    await BumpConfigRevisionsAsync(db, [cameraId], ct);
    await tx.CommitAsync(ct);
    return true;
  }

  private static PtzCalibration ToPtzCalibrationProto(DbPtzCalibration row)
  {
    var method = row.Method.Equals("wizard", StringComparison.OrdinalIgnoreCase)
      ? PtzCalibrationMethod.PtzCalibrationWizard
      : PtzCalibrationMethod.PtzCalibrationAuto;
    return new PtzCalibration
    {
      CameraId   = row.CameraId,
      PanDx      = row.PanDx,
      PanDy      = row.PanDy,
      TiltDx     = row.TiltDx,
      TiltDy     = row.TiltDy,
      Confidence = row.Confidence,
      CalibratedAt = Google.Protobuf.WellKnownTypes.Timestamp.FromDateTime(
        DateTime.SpecifyKind(row.CalibratedAt, DateTimeKind.Utc)),
      Method = method,
    };
  }

  // ── Self-guidance policy (1:1 per camera, absent = off) ───────────────────

  public async Task<PtzTrackingPolicy?> GetPtzTrackingPolicyAsync(string cameraId, CancellationToken ct)
  {
    await using var db = await dbFactory.CreateDbContextAsync(ct);
    var row = await db.PtzTrackingPolicies.FindAsync([cameraId], ct);
    return row is null ? null : ToPtzTrackingPolicyProto(row);
  }

  public async Task<IReadOnlyList<PtzTrackingPolicy>> ListPtzTrackingPoliciesAsync(CancellationToken ct)
  {
    await using var db = await dbFactory.CreateDbContextAsync(ct);
    var rows = await db.PtzTrackingPolicies.AsNoTracking().ToListAsync(ct);
    return rows.Select(ToPtzTrackingPolicyProto).ToList();
  }

  public async Task<PtzTrackingPolicy> UpsertPtzTrackingPolicyAsync(
    PtzTrackingPolicy policy, CancellationToken ct)
  {
    await using var db = await dbFactory.CreateDbContextAsync(ct);
    await using var tx = await db.Database.BeginTransactionAsync(ct);
    var entity = await db.PtzTrackingPolicies.FindAsync([policy.CameraId], ct)
                 ?? db.PtzTrackingPolicies.Add(new DbPtzTrackingPolicy { CameraId = policy.CameraId }).Entity;

    entity.Enabled = policy.Enabled;
    entity.Kinds = Join(policy.Kinds);
    entity.Sources = Join(policy.Sources);
    // Left alone when the field is unset, rather than cleared. The master belongs to the binding
    // -- UpsertPtzSlaveBindingAsync writes it and RemovePtzSlaveBindingAsync clears it -- so a
    // caller editing what a camera follows must not be able to sever it from its master by simply
    // not mentioning one. Sending an empty string is how it is cleared deliberately.
    if (policy.HasMasterCameraId)
      entity.MasterCameraId = policy.MasterCameraId.Length > 0 ? policy.MasterCameraId : null;

    await db.SaveChangesAsync(ct);
    await BumpConfigRevisionsAsync(db, [policy.CameraId], ct);
    await tx.CommitAsync(ct);
    return ToPtzTrackingPolicyProto(entity);
  }

  // Stored as one text column each, like analytics_watch.classes: short lists, read whole, never
  // queried inside. Blanks are dropped rather than stored so an empty list has exactly one
  // representation, which is what makes "empty means any" unambiguous on the way back out.
  private static string Join(IEnumerable<string> values) =>
    string.Join(',', values.Select(v => v.Trim()).Where(v => v.Length > 0));

  private static PtzTrackingPolicy ToPtzTrackingPolicyProto(DbPtzTrackingPolicy row)
  {
    var proto = new PtzTrackingPolicy { CameraId = row.CameraId, Enabled = row.Enabled };
    proto.Kinds.AddRange(
      row.Kinds.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
    proto.Sources.AddRange(
      row.Sources.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
    if (!string.IsNullOrEmpty(row.MasterCameraId))
      proto.MasterCameraId = row.MasterCameraId;
    return proto;
  }

  // ── Master/slave binding (1:1 per slave, with its survey points) ───────────

  public async Task<PtzSlaveBinding?> GetPtzSlaveBindingAsync(string slaveCameraId, CancellationToken ct)
  {
    await using var db = await dbFactory.CreateDbContextAsync(ct);
    var row = await db.PtzSlaveBindings
      .Include(b => b.Points)
      .AsNoTracking()
      .FirstOrDefaultAsync(b => b.SlaveCameraId == slaveCameraId, ct);
    return row is null ? null : ToPtzSlaveBindingProto(row);
  }

  public async Task<IReadOnlyList<PtzSlaveBinding>> ListPtzSlaveBindingsAsync(CancellationToken ct)
  {
    await using var db = await dbFactory.CreateDbContextAsync(ct);
    var rows = await db.PtzSlaveBindings.Include(b => b.Points).AsNoTracking().ToListAsync(ct);
    return rows.Select(ToPtzSlaveBindingProto).ToList();
  }

  /// <summary>Replaces a slave's binding, survey included.</summary>
  /// <remarks>
  /// <para>
  /// The points are deleted and re-inserted rather than matched up one by one. Adding a point
  /// changes what every other point interpolates to, so the survey is only meaningful whole; and
  /// an ordinal is a position in a list the operator reorders, not an identity worth preserving.
  /// </para>
  /// <para>
  /// This also writes the master onto the camera's tracking policy, in the same transaction. The
  /// two are not independent: the policy's master_camera_id is what makes the tracking service run
  /// an aiming session instead of a self-guiding one, and a binding that named a master the policy
  /// did not would leave the camera guiding itself off its own picture -- with a survey sitting
  /// there looking as though it were in use. The operator names the master once, here, and the
  /// policy follows; a policy row is created switched off if there is none, because marking out a
  /// survey is not the same as deciding to start moving.
  /// </para>
  /// </remarks>
  public async Task<PtzSlaveBinding> UpsertPtzSlaveBindingAsync(
    PtzSlaveBinding binding, CancellationToken ct)
  {
    await using var db = await dbFactory.CreateDbContextAsync(ct);
    await using var tx = await db.Database.BeginTransactionAsync(ct);
    var entity = await db.PtzSlaveBindings
      .Include(b => b.Points)
      .FirstOrDefaultAsync(b => b.SlaveCameraId == binding.SlaveCameraId, ct);
    if (entity is null)
    {
      entity = new DbPtzSlaveBinding { SlaveCameraId = binding.SlaveCameraId };
      db.PtzSlaveBindings.Add(entity);
    }

    entity.MasterCameraId = binding.MasterCameraId;
    entity.Method = PtzSlaveBindingMethodNames.ToName(binding.Method);
    entity.CalibratedAt = binding.CalibratedAt?.ToDateTime() ?? DateTime.UtcNow;

    db.PtzSlaveBindingPoints.RemoveRange(entity.Points);
    entity.Points = binding.Points.Select((p, i) => new DbPtzSlaveBindingPoint
    {
      SlaveCameraId = binding.SlaveCameraId,
      Ordinal       = i,
      MasterX       = p.MasterX,
      MasterY       = p.MasterY,
      Pan           = p.HasPan ? p.Pan : null,
      Tilt          = p.HasTilt ? p.Tilt : null,
      PresetToken   = string.IsNullOrEmpty(p.PresetToken) ? null : p.PresetToken,
      PresetName    = string.IsNullOrEmpty(p.PresetName) ? null : p.PresetName,
    }).ToList();

    var policy = await db.PtzTrackingPolicies.FindAsync([binding.SlaveCameraId], ct)
                 ?? db.PtzTrackingPolicies.Add(
                      new DbPtzTrackingPolicy { CameraId = binding.SlaveCameraId }).Entity;
    policy.MasterCameraId = binding.MasterCameraId;

    await db.SaveChangesAsync(ct);
    await BumpConfigRevisionsAsync(db, [binding.SlaveCameraId], ct);
    await tx.CommitAsync(ct);
    return ToPtzSlaveBindingProto(entity);
  }

  /// <summary>Removes a slave's binding, and with it the policy's claim to a master.</summary>
  /// <remarks>
  /// Leaving master_camera_id behind would leave the tracking service trying to run an aiming
  /// session with nothing to aim by. Self-guidance itself is left alone: whether the camera should
  /// move at all is a separate decision from whose objects it moves for.
  /// </remarks>
  public async Task<bool> RemovePtzSlaveBindingAsync(string slaveCameraId, CancellationToken ct)
  {
    await using var db = await dbFactory.CreateDbContextAsync(ct);
    await using var tx = await db.Database.BeginTransactionAsync(ct);
    var row = await db.PtzSlaveBindings.FindAsync([slaveCameraId], ct);
    if (row is null) return false;
    db.PtzSlaveBindings.Remove(row);

    var policy = await db.PtzTrackingPolicies.FindAsync([slaveCameraId], ct);
    if (policy is not null)
      policy.MasterCameraId = null;

    await db.SaveChangesAsync(ct);
    await BumpConfigRevisionsAsync(db, [slaveCameraId], ct);
    await tx.CommitAsync(ct);
    return true;
  }

  private static PtzSlaveBinding ToPtzSlaveBindingProto(DbPtzSlaveBinding row)
  {
    var proto = new PtzSlaveBinding
    {
      SlaveCameraId  = row.SlaveCameraId,
      MasterCameraId = row.MasterCameraId,
      Method = PtzSlaveBindingMethodNames.FromName(row.Method),
      CalibratedAt = Google.Protobuf.WellKnownTypes.Timestamp.FromDateTime(
        DateTime.SpecifyKind(row.CalibratedAt, DateTimeKind.Utc)),
    };
    foreach (var p in row.Points.OrderBy(p => p.Ordinal))
    {
      var point = new PtzSlaveBindingPoint
      {
        MasterX     = p.MasterX,
        MasterY     = p.MasterY,
        PresetToken = p.PresetToken ?? string.Empty,
        PresetName  = p.PresetName ?? string.Empty,
      };
      if (p.Pan.HasValue) point.Pan = p.Pan.Value;
      if (p.Tilt.HasValue) point.Tilt = p.Tilt.Value;
      proto.Points.Add(point);
    }
    return proto;
  }
}
