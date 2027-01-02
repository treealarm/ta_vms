using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Google.Protobuf.WellKnownTypes;
using Npgsql;
using Vms.Reactions;
using VmsJournal;

namespace VmsSingleton.Reactions;

/// <summary>
/// Repository of the Node's local reactions database. Every acceptance is one transaction: the
/// ingress fact/operation, the condition state and transition it implies, the evaluation job and
/// the 47g outbox row commit together or not at all. A database failure propagates to the gRPC
/// boundary (Unavailable) so the source retries the same delivery key; nothing is acknowledged
/// before the commit.
/// </summary>
public sealed class ReactionsStore(NpgsqlDataSource dataSource, TimeProvider time)
{
  private readonly NpgsqlDataSource _dataSource = dataSource;
  private readonly TimeProvider _time = time;

  public async Task<AcceptFactResponse> AcceptFactAsync(
    AcceptFactRequest request, ReactionsSourceContext? context, CancellationToken ct)
  {
    var key = Require(request.DeliveryKey, "delivery_key");
    var sourceKind = Require(request.SourceKind, "source_kind");
    var sourceId = Require(request.SourceId, "source_id");
    var partKind = Require(request.PartKind, "part_kind");
    var partToken = request.PartToken ?? string.Empty;
    if (request.SnapshotRevision < 0)
      throw new ArgumentException("snapshot_revision must not be negative", nameof(request));
    var parameters = NormalizeJson(request.ParametersJson.ToByteArray());
    var stateValue = string.IsNullOrEmpty(request.State) ? null : request.State;
    var now = _time.GetUtcNow().UtcDateTime;
    var observedAt = request.ObservedAt?.ToDateTime() ?? now;

    await using var conn = await _dataSource.OpenConnectionAsync(ct);
    await using var tx = await conn.BeginTransactionAsync(ct);

    await using (var insertFact = new NpgsqlCommand("""
      INSERT INTO ingress_fact
        (delivery_key, source_kind, source_id, part_kind, part_token, contact, active,
         initialized, polarity_known, previous, observed_at, epoch, seq, generation,
         config_revision, parameters, received_at, snapshot_revision, state)
      VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11, $12, $13, $14, $15, $16::jsonb, $17,
              $18, $19)
      ON CONFLICT (delivery_key) DO NOTHING
      RETURNING delivery_key;
      """, conn, tx))
    {
      insertFact.Parameters.AddWithValue(key);
      insertFact.Parameters.AddWithValue(sourceKind);
      insertFact.Parameters.AddWithValue(sourceId);
      insertFact.Parameters.AddWithValue(partKind);
      insertFact.Parameters.AddWithValue(partToken);
      insertFact.Parameters.AddWithValue((object?)request.Contact ?? DBNull.Value);
      insertFact.Parameters.AddWithValue(request.HasActive ? request.Active : DBNull.Value);
      insertFact.Parameters.AddWithValue(request.Initialized);
      insertFact.Parameters.AddWithValue(request.PolarityKnown);
      insertFact.Parameters.AddWithValue(string.IsNullOrEmpty(request.Previous)
        ? DBNull.Value : request.Previous);
      insertFact.Parameters.AddWithValue(observedAt);
      insertFact.Parameters.AddWithValue(request.Epoch ?? string.Empty);
      insertFact.Parameters.AddWithValue(request.Seq);
      insertFact.Parameters.AddWithValue(string.IsNullOrEmpty(request.Generation)
        ? DBNull.Value : request.Generation);
      insertFact.Parameters.AddWithValue(request.ConfigRevision);
      insertFact.Parameters.AddWithValue(parameters);
      insertFact.Parameters.AddWithValue(now);
      insertFact.Parameters.AddWithValue(request.SnapshotRevision);
      insertFact.Parameters.AddWithValue((object?)stateValue ?? DBNull.Value);
      var inserted = await insertFact.ExecuteScalarAsync(ct);
      if (inserted is null)
      {
        await tx.CommitAsync(ct);
        return new AcceptFactResponse
        {
          Accepted = true,
          Duplicate = true,
          Transition = "none",
        };
      }
    }

    await using (var ensureState = new NpgsqlCommand("""
      INSERT INTO condition_state (source_kind, source_id, part_kind, part_token)
      VALUES ($1, $2, $3, $4)
      ON CONFLICT (source_kind, source_id, part_kind, part_token) DO NOTHING;
      """, conn, tx))
    {
      ensureState.Parameters.AddWithValue(sourceKind);
      ensureState.Parameters.AddWithValue(sourceId);
      ensureState.Parameters.AddWithValue(partKind);
      ensureState.Parameters.AddWithValue(partToken);
      await ensureState.ExecuteNonQueryAsync(ct);
    }

    string? oldContact = null;
    bool? oldActive = null;
    string? oldState = null;
    string lastEpoch;
    long lastSeq;
    long lastSnapshotRevision;
    var retiredEpochs = new List<string>();
    await using (var lockState = new NpgsqlCommand("""
      SELECT contact, active, state, last_epoch, last_seq, retired_epochs, last_snapshot_revision
      FROM condition_state
      WHERE source_kind = $1 AND source_id = $2 AND part_kind = $3 AND part_token = $4
      FOR UPDATE;
      """, conn, tx))
    {
      lockState.Parameters.AddWithValue(sourceKind);
      lockState.Parameters.AddWithValue(sourceId);
      lockState.Parameters.AddWithValue(partKind);
      lockState.Parameters.AddWithValue(partToken);
      await using var reader = await lockState.ExecuteReaderAsync(ct);
      await reader.ReadAsync(ct);
      oldContact = reader.IsDBNull(0) ? null : reader.GetString(0);
      oldActive = reader.IsDBNull(1) ? null : reader.GetBoolean(1);
      oldState = reader.IsDBNull(2) ? null : reader.GetString(2);
      lastEpoch = reader.GetString(3);
      lastSeq = reader.GetInt64(4);
      retiredEpochs = ((string[])reader.GetValue(5)).ToList();
      lastSnapshotRevision = reader.GetInt64(6);
    }

    var incomingEpoch = request.Epoch ?? string.Empty;
    var isSnapshot = request.SnapshotRevision > 0;
    // A change of epoch is ordered by the set of epochs already left behind, never by comparing
    // epoch UUIDs; a late message from a retired epoch is stale. Within one epoch events order by
    // seq and snapshots by their separate revision, so a snapshot without seq never touches seq.
    var epochChanged = !string.Equals(lastEpoch, incomingEpoch, StringComparison.Ordinal);
    bool stale;
    if (epochChanged)
      stale = retiredEpochs.Contains(incomingEpoch, StringComparer.Ordinal);
    else if (isSnapshot)
      stale = request.Seq > 0 || request.SnapshotRevision <= lastSnapshotRevision;
    else
      stale = request.Seq > 0 && lastSeq > 0 && request.Seq <= lastSeq;

    var newContact = request.HasContact ? request.Contact : oldContact;
    var newActive = request.HasActive ? (bool?)request.Active : oldActive;
    var newState = string.IsNullOrEmpty(request.State) ? oldState : request.State;
    string transition;
    if (stale)
      transition = "stale";
    else if (oldActive != newActive && newActive.HasValue)
      transition = newActive.Value ? "started" : "ended";
    else if (!string.Equals(oldContact, newContact, StringComparison.Ordinal) ||
             !string.Equals(oldState, newState, StringComparison.Ordinal))
      transition = "changed";
    else
      transition = "none";

    if (transition is not "stale")
    {
      if (epochChanged && lastEpoch.Length > 0 && !retiredEpochs.Contains(lastEpoch, StringComparer.Ordinal))
        retiredEpochs.Add(lastEpoch);
      var epochChangedAt = epochChanged && lastEpoch.Length > 0 ? observedAt : (DateTime?)null;
      if (isSnapshot)
        lastSnapshotRevision = request.SnapshotRevision;
      else
        lastSeq = request.Seq;

      await using var updateState = new NpgsqlCommand("""
        UPDATE condition_state
        SET contact = $5, active = $6, state = $7, initialized = $8, polarity_known = $9,
            last_delivery_key = $10, last_observed_at = $11, last_epoch = $12, last_seq = $13,
            retired_epochs = $14, epoch_changed_at = COALESCE($15::timestamptz, epoch_changed_at),
            last_snapshot_revision = $16, updated_at = $17
        WHERE source_kind = $1 AND source_id = $2 AND part_kind = $3 AND part_token = $4;
        """, conn, tx);
      updateState.Parameters.AddWithValue(sourceKind);
      updateState.Parameters.AddWithValue(sourceId);
      updateState.Parameters.AddWithValue(partKind);
      updateState.Parameters.AddWithValue(partToken);
      updateState.Parameters.AddWithValue((object?)newContact ?? DBNull.Value);
      updateState.Parameters.AddWithValue((object?)newActive ?? DBNull.Value);
      updateState.Parameters.AddWithValue((object?)newState ?? DBNull.Value);
      updateState.Parameters.AddWithValue(request.Initialized);
      updateState.Parameters.AddWithValue(request.PolarityKnown);
      updateState.Parameters.AddWithValue(key);
      updateState.Parameters.AddWithValue(observedAt);
      updateState.Parameters.AddWithValue(epochChanged ? incomingEpoch : lastEpoch);
      updateState.Parameters.AddWithValue(lastSeq);
      updateState.Parameters.AddWithValue(retiredEpochs.ToArray());
      updateState.Parameters.AddWithValue((object?)epochChangedAt ?? DBNull.Value);
      updateState.Parameters.AddWithValue(lastSnapshotRevision);
      updateState.Parameters.AddWithValue(now);
      await updateState.ExecuteNonQueryAsync(ct);
    }

    var jobIds = new List<string>();
    if (transition is not "none" and not "stale")
    {
      await using (var transitionCmd = new NpgsqlCommand("""
        INSERT INTO reaction_transition
          (delivery_key, source_kind, source_id, part_kind, part_token,
           from_contact, to_contact, from_active, to_active, from_state, to_state, transition,
           created_at)
        VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11, $12, $13);
        """, conn, tx))
      {
        transitionCmd.Parameters.AddWithValue(key);
        transitionCmd.Parameters.AddWithValue(sourceKind);
        transitionCmd.Parameters.AddWithValue(sourceId);
        transitionCmd.Parameters.AddWithValue(partKind);
        transitionCmd.Parameters.AddWithValue(partToken);
        transitionCmd.Parameters.AddWithValue((object?)oldContact ?? DBNull.Value);
        transitionCmd.Parameters.AddWithValue((object?)newContact ?? DBNull.Value);
        transitionCmd.Parameters.AddWithValue((object?)oldActive ?? DBNull.Value);
        transitionCmd.Parameters.AddWithValue((object?)newActive ?? DBNull.Value);
        transitionCmd.Parameters.AddWithValue((object?)oldState ?? DBNull.Value);
        transitionCmd.Parameters.AddWithValue((object?)newState ?? DBNull.Value);
        transitionCmd.Parameters.AddWithValue(transition);
        transitionCmd.Parameters.AddWithValue(now);
        await transitionCmd.ExecuteNonQueryAsync(ct);
      }

      var jobId = Guid.NewGuid();
      var jobParameters = JsonSerializer.Serialize(new
      {
        transition,
        contact = newContact,
        active = newActive,
        state = newState,
        snapshot = isSnapshot,
        previous = string.IsNullOrEmpty(request.Previous) ? null : request.Previous,
        observed_at = observedAt.ToString("O"),
      });
      await using var insertJob = new NpgsqlCommand("""
        INSERT INTO reaction_job
          (job_id, delivery_key, job_kind, subject_id, object_id, camera_id, parameters,
           created_at, updated_at)
        VALUES ($1, $2, 'condition.transition', $3, $4, $5, $6::jsonb, $7, $7);
        """, conn, tx);
      insertJob.Parameters.AddWithValue(jobId);
      insertJob.Parameters.AddWithValue(key);
      insertJob.Parameters.AddWithValue(sourceId);
      insertJob.Parameters.AddWithValue($"{sourceKind}:{sourceId}/{partKind}:{partToken}");
      insertJob.Parameters.AddWithValue(
        string.Equals(sourceKind, "camera", StringComparison.Ordinal) ? sourceId : string.Empty);
      insertJob.Parameters.AddWithValue(jobParameters);
      insertJob.Parameters.AddWithValue(now);
      await insertJob.ExecuteNonQueryAsync(ct);
      jobIds.Add(jobId.ToString("D"));
    }

    var snapshot = new ReactionFactSnapshot(
      Kind: "device.fact",
      DeliveryKey: key,
      SourceKind: sourceKind,
      SourceId: sourceId,
      PartKind: partKind,
      PartToken: partToken,
      Contact: newContact,
      Active: newActive,
      Transition: transition,
      OccurredAt: now,
      ParametersJson: parameters,
      State: newState,
      CameraId: string.Equals(sourceKind, "camera", StringComparison.Ordinal) ? sourceId : null);
    await ReactionsOutbox.WriteReactionAsync(
      conn, tx, context, snapshot, DeterministicFactUuid(key), 1, now, ct);

    await tx.CommitAsync(ct);
    var response = new AcceptFactResponse
    {
      Accepted = true,
      Duplicate = false,
      Transition = transition,
    };
    response.JobIds.AddRange(jobIds);
    return response;
  }

  public async Task<AcceptRetentionOperationResponse> AcceptRetentionOperationAsync(
    AcceptRetentionOperationRequest request, ReactionsSourceContext? context, CancellationToken ct)
  {
    var key = Require(request.DeliveryKey, "delivery_key");
    var cameraId = Require(request.CameraId, "camera_id");
    var eventId = Require(request.EventId, "event_id");
    if (!Guid.TryParse(request.EpisodeUuid, out var episodeUuid) || episodeUuid == Guid.Empty)
      throw new ArgumentException("episode_uuid must be a UUID", nameof(request));
    var decision = Require(request.Decision, "decision");
    if (decision is not ("start" or "renew"))
      throw new ArgumentException("decision must be start or renew", nameof(request));
    var now = _time.GetUtcNow().UtcDateTime;
    var alarmStart = request.AlarmStartTs?.ToDateTime() ?? now;
    var lastSentAt = request.LastSentAt?.ToDateTime() ?? now;
    var timeout = request.TimeoutSeconds == 0 ? 30 : request.TimeoutSeconds;
    var rawParameters = NormalizeJson(request.ParametersJson.ToByteArray());
    var operationParameters = JsonSerializer.Serialize(new
    {
      episode_uuid = episodeUuid.ToString("D"),
      last_sent_at = lastSentAt.ToString("O"),
      decision,
      filter_text = request.FilterText ?? string.Empty,
      topic = request.Topic ?? string.Empty,
      source_key = request.SourceKey ?? string.Empty,
      timeout_seconds = timeout,
      alarm_start_ts = alarmStart.ToString("O"),
      parameters = rawParameters,
    });

    await using var conn = await _dataSource.OpenConnectionAsync(ct);
    await using var tx = await conn.BeginTransactionAsync(ct);

    await using (var insertOperation = new NpgsqlCommand("""
      INSERT INTO ingress_operation
        (delivery_key, operation_kind, subject_id, object_id, occurred_at, parameters, received_at)
      VALUES ($1, 'onvif.retain_recording', $2, $3, $4, $5::jsonb, $6)
      ON CONFLICT (delivery_key) DO NOTHING
      RETURNING delivery_key;
      """, conn, tx))
    {
      insertOperation.Parameters.AddWithValue(key);
      insertOperation.Parameters.AddWithValue(cameraId);
      insertOperation.Parameters.AddWithValue(eventId);
      insertOperation.Parameters.AddWithValue(alarmStart);
      insertOperation.Parameters.AddWithValue(operationParameters);
      insertOperation.Parameters.AddWithValue(now);
      var inserted = await insertOperation.ExecuteScalarAsync(ct);
      if (inserted is null)
      {
        string existingJob = string.Empty;
        await using var findJob = new NpgsqlCommand("""
          SELECT job_id::text FROM reaction_job
          WHERE delivery_key = $1 AND job_kind = 'onvif.retain_recording'
          ORDER BY created_at LIMIT 1;
          """, conn, tx);
        findJob.Parameters.AddWithValue(key);
        existingJob = await findJob.ExecuteScalarAsync(ct) as string ?? string.Empty;
        await tx.CommitAsync(ct);
        return new AcceptRetentionOperationResponse
        {
          Accepted = true,
          Duplicate = true,
          JobId = existingJob,
        };
      }
    }

    var jobId = Guid.NewGuid();
    await using (var insertJob = new NpgsqlCommand("""
      INSERT INTO reaction_job
        (job_id, delivery_key, job_kind, subject_id, object_id, camera_id, episode_uuid,
         last_sent_at, decision, parameters, created_at, updated_at)
      VALUES ($1, $2, 'onvif.retain_recording', $3, $4, $3, $5, $6, $7, $8::jsonb, $9, $9);
      """, conn, tx))
    {
      insertJob.Parameters.AddWithValue(jobId);
      insertJob.Parameters.AddWithValue(key);
      insertJob.Parameters.AddWithValue(cameraId);
      insertJob.Parameters.AddWithValue(eventId);
      insertJob.Parameters.AddWithValue(episodeUuid);
      insertJob.Parameters.AddWithValue(lastSentAt);
      insertJob.Parameters.AddWithValue(decision);
      insertJob.Parameters.AddWithValue(operationParameters);
      insertJob.Parameters.AddWithValue(now);
      await insertJob.ExecuteNonQueryAsync(ct);
    }

    var snapshot = new ReactionFactSnapshot(
      Kind: "onvif.retention",
      DeliveryKey: key,
      SourceKind: "onvif",
      SourceId: cameraId,
      PartKind: "alarm",
      PartToken: eventId,
      Contact: null,
      Active: decision == "start" ? true : null,
      Transition: decision,
      OccurredAt: now,
      ParametersJson: operationParameters);
    await ReactionsOutbox.WriteReactionAsync(
      conn, tx, context, snapshot, DeterministicFactUuid(key), 1, now, ct);

    await tx.CommitAsync(ct);
    return new AcceptRetentionOperationResponse
    {
      Accepted = true,
      Duplicate = false,
      JobId = jobId.ToString("D"),
    };
  }

  public async Task<bool> CompleteOperationAsync(
    string deliveryKey, string outcome, string detail, CancellationToken ct)
  {
    if (string.IsNullOrWhiteSpace(deliveryKey))
      throw new ArgumentException("delivery_key is required");
    var status = outcome switch
    {
      "done" => "done",
      "failed" => "failed",
      _ => throw new ArgumentException("outcome must be done or failed", nameof(outcome)),
    };
    await using var conn = await _dataSource.OpenConnectionAsync(ct);
    await using var command = new NpgsqlCommand("""
      UPDATE reaction_job
      SET status = $2, attempts = attempts + 1,
          last_error = CASE WHEN $2 = 'failed' THEN $3 ELSE last_error END,
          updated_at = now()
      WHERE delivery_key = $1 AND job_kind = 'onvif.retain_recording';
      """, conn);
    command.Parameters.AddWithValue(deliveryKey);
    command.Parameters.AddWithValue(status);
    command.Parameters.AddWithValue(detail ?? string.Empty);
    return await command.ExecuteNonQueryAsync(ct) > 0;
  }

  /// <summary>The deterministic journal fact UUID of one reaction fact delivery key.</summary>
  public static Guid FactUuid(string deliveryKey) => DeterministicFactUuid(deliveryKey);

  private static Guid DeterministicFactUuid(string deliveryKey)
  {
    var hash = MD5.HashData(Encoding.UTF8.GetBytes($"reaction.fact|{deliveryKey}"));
    return new Guid(hash);
  }

  private static string Require(string? value, string name) =>
    string.IsNullOrWhiteSpace(value)
      ? throw new ArgumentException($"{name} is required")
      : value.Trim();

  private static string NormalizeJson(byte[] payload)
  {
    if (payload.Length == 0)
      return "{}";
    try
    {
      using var document = JsonDocument.Parse(payload);
      if (document.RootElement.ValueKind != JsonValueKind.Object)
        throw new ArgumentException("parameters_json must be a JSON object");
      return Encoding.UTF8.GetString(payload);
    }
    catch (JsonException ex)
    {
      throw new ArgumentException($"parameters_json is not valid JSON: {ex.Message}", ex);
    }
  }
}
