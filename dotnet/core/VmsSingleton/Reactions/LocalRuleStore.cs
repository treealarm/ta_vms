using System.Text.Json;
using Npgsql;
using VmsJournal;

namespace VmsSingleton.Reactions;

public sealed record ConditionTransitionJob(
  Guid JobId,
  string DeliveryKey,
  string SourceKind,
  string SourceId,
  string PartKind,
  string PartToken,
  string CameraId,
  string? Contact,
  bool? Active,
  string? State,
  bool PolarityKnown,
  DateTime? ObservedAt,
  string Transition,
  JsonElement Parameters);

public sealed record StoredAlarmState(
  string AlarmKey,
  string AlarmKind,
  bool Active,
  DateTime? StartedAt);

/// <summary>One alarm condition start or end to persist and announce as history.</summary>
public sealed record AlarmChange(
  string AlarmKey,
  string SourceKind,
  string SourceId,
  string PartKind,
  string PartToken,
  string ObjectId,
  string CameraId,
  string AlarmKind,
  bool Started,
  DateTime OccurredAt,
  string CauseKey,
  string? Contact,
  string? State);

public sealed record StoredInputCondition(
  string SourceKind,
  string SourceId,
  string PartKind,
  string PartToken,
  string? Contact,
  bool PolarityKnown);

public sealed record LocalActionInsert(
  string TriggerId,
  string SubscriptionId,
  int Revision,
  int ActionPosition,
  string Target,
  string DeliveryKey,
  string CausationId,
  string EventId,
  string CameraId,
  int TimeoutSeconds,
  bool RaiseAlarm,
  DateTime AlarmStartTs,
  string Scope,
  ReactionFactSnapshot Outbox);

public sealed record PendingLocalAction(
  string TriggerId,
  string SubscriptionId,
  int Revision,
  int ActionPosition,
  string Target,
  string DeliveryKey,
  string EventId,
  string CameraId,
  int TimeoutSeconds,
  bool RaiseAlarm,
  DateTime AlarmStartTs,
  string Scope,
  int Attempts);

/// <summary>
/// Repository of the local rule handler's state in the Node's reactions database: condition jobs,
/// alarm conditions/history/outbox, per-subscription cooldown and the pending retain_recording
/// actions keyed by <c>(trigger_id, subscription_id, revision, action_position, target)</c>.
/// Every change writes the local row, its history and the 47g outbox row in one transaction.
/// </summary>
public sealed class LocalRuleStore(NpgsqlDataSource dataSource, TimeProvider time)
{
  public const int MaxAttempts = 5;
  private readonly NpgsqlDataSource _dataSource = dataSource;
  private readonly TimeProvider _time = time;

  public async Task<IReadOnlyList<ConditionTransitionJob>> GetPendingConditionJobsAsync(
    int limit, CancellationToken ct)
  {
    await using var conn = await _dataSource.OpenConnectionAsync(ct);
    await using var cmd = new NpgsqlCommand("""
      SELECT j.job_id, j.delivery_key, f.source_kind, f.source_id, f.part_kind, f.part_token,
             j.camera_id, f.contact, f.active, f.state, f.polarity_known, f.observed_at,
             COALESCE(j.parameters->>'transition', 'changed'), j.parameters::text
      FROM reaction_job j
      JOIN ingress_fact f ON f.delivery_key = j.delivery_key
      WHERE j.job_kind = 'condition.transition' AND j.status = 'pending'
      ORDER BY j.created_at, j.job_id
      LIMIT $1;
      """, conn);
    cmd.Parameters.AddWithValue(limit);
    var result = new List<ConditionTransitionJob>();
    await using var reader = await cmd.ExecuteReaderAsync(ct);
    while (await reader.ReadAsync(ct))
    {
      var parametersJson = reader.GetString(13);
      using var doc = JsonDocument.Parse(parametersJson);
      result.Add(new ConditionTransitionJob(
        reader.GetGuid(0),
        reader.GetString(1),
        reader.GetString(2),
        reader.GetString(3),
        reader.GetString(4),
        reader.GetString(5),
        reader.GetString(6),
        reader.IsDBNull(7) ? null : reader.GetString(7),
        reader.IsDBNull(8) ? null : reader.GetBoolean(8),
        reader.IsDBNull(9) ? null : reader.GetString(9),
        reader.GetBoolean(10),
        reader.IsDBNull(11) ? null : reader.GetDateTime(11),
        reader.GetString(12),
        doc.RootElement.Clone()));
    }
    return result;
  }

  public async Task CompleteConditionJobAsync(Guid jobId, string? error, CancellationToken ct)
  {
    await using var conn = await _dataSource.OpenConnectionAsync(ct);
    await using var cmd = new NpgsqlCommand("""
      UPDATE reaction_job
      SET attempts = attempts + 1,
          status = CASE
            WHEN $2::text IS NULL THEN 'done'
            WHEN attempts + 1 >= $3 THEN 'failed'
            ELSE 'pending'
          END,
          last_error = COALESCE($2::text, last_error),
          updated_at = now()
      WHERE job_id = $1;
      """, conn);
    cmd.Parameters.AddWithValue(jobId);
    cmd.Parameters.AddWithValue((object?)error ?? DBNull.Value);
    cmd.Parameters.AddWithValue(MaxAttempts);
    await cmd.ExecuteNonQueryAsync(ct);
  }

  public async Task<StoredAlarmState?> GetAlarmAsync(string alarmKey, CancellationToken ct)
  {
    await using var conn = await _dataSource.OpenConnectionAsync(ct);
    await using var cmd = new NpgsqlCommand("""
      SELECT alarm_key, alarm_kind, active, started_at
      FROM reaction_alarm WHERE alarm_key = $1;
      """, conn);
    cmd.Parameters.AddWithValue(alarmKey);
    await using var reader = await cmd.ExecuteReaderAsync(ct);
    if (!await reader.ReadAsync(ct))
      return null;
    return new StoredAlarmState(
      reader.GetString(0),
      reader.GetString(1),
      reader.GetBoolean(2),
      reader.IsDBNull(3) ? null : reader.GetDateTime(3));
  }

  public async Task RecordAlarmChangeAsync(
    AlarmChange change, ReactionsSourceContext? source, CancellationToken ct)
  {
    var now = _time.GetUtcNow().UtcDateTime;
    var transition = change.Started ? "started" : "ended";
    var factKey = $"alarm:{change.AlarmKey}:{transition}:{change.CauseKey}";
    var parametersJson = JsonSerializer.Serialize(new
    {
      alarm_key = change.AlarmKey,
      alarm_kind = change.AlarmKind,
      object_id = change.ObjectId,
      camera_id = change.CameraId,
      state = change.State,
      cause_key = change.CauseKey,
    });
    var snapshot = new ReactionFactSnapshot(
      Kind: "alarm.fact",
      DeliveryKey: factKey,
      SourceKind: change.SourceKind,
      SourceId: change.SourceId,
      PartKind: change.PartKind,
      PartToken: change.PartToken,
      Contact: change.Contact,
      Active: change.Started,
      Transition: transition,
      OccurredAt: change.OccurredAt,
      ParametersJson: parametersJson,
      Scope: LocalReactionScopes.Local,
      AlarmKey: change.AlarmKey,
      AlarmKind: change.AlarmKind,
      State: transition,
      ObjectId: change.ObjectId,
      CameraId: change.CameraId);

    await using var conn = await _dataSource.OpenConnectionAsync(ct);
    await using var tx = await conn.BeginTransactionAsync(ct);

    await using (var upsert = new NpgsqlCommand("""
      INSERT INTO reaction_alarm
        (alarm_key, source_kind, source_id, part_kind, part_token, object_id, camera_id,
         alarm_kind, active, started_at, ended_at, updated_at)
      VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9,
              CASE WHEN $9 THEN $10::timestamptz ELSE NULL END,
              CASE WHEN $9 THEN NULL ELSE $10::timestamptz END, $11)
      ON CONFLICT (alarm_key) DO UPDATE SET
        source_kind = EXCLUDED.source_kind,
        source_id = EXCLUDED.source_id,
        part_kind = EXCLUDED.part_kind,
        part_token = EXCLUDED.part_token,
        object_id = EXCLUDED.object_id,
        camera_id = EXCLUDED.camera_id,
        alarm_kind = EXCLUDED.alarm_kind,
        active = EXCLUDED.active,
        started_at = CASE WHEN EXCLUDED.active THEN EXCLUDED.started_at
                          ELSE reaction_alarm.started_at END,
        ended_at = CASE WHEN EXCLUDED.active THEN NULL ELSE EXCLUDED.ended_at END,
        updated_at = EXCLUDED.updated_at;
      """, conn, tx))
    {
      upsert.Parameters.AddWithValue(change.AlarmKey);
      upsert.Parameters.AddWithValue(change.SourceKind);
      upsert.Parameters.AddWithValue(change.SourceId);
      upsert.Parameters.AddWithValue(change.PartKind);
      upsert.Parameters.AddWithValue(change.PartToken);
      upsert.Parameters.AddWithValue(change.ObjectId);
      upsert.Parameters.AddWithValue(change.CameraId);
      upsert.Parameters.AddWithValue(change.AlarmKind);
      upsert.Parameters.AddWithValue(change.Started);
      upsert.Parameters.AddWithValue(change.OccurredAt);
      upsert.Parameters.AddWithValue(now);
      await upsert.ExecuteNonQueryAsync(ct);
    }

    await using (var history = new NpgsqlCommand("""
      INSERT INTO reaction_history
        (fact_key, alarm_key, kind, source_kind, source_id, part_kind, part_token, alarm_kind,
         object_id, camera_id, occurred_at, payload, recorded_at)
      VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11, $12::jsonb, $13)
      ON CONFLICT (fact_key) DO NOTHING
      RETURNING fact_key;
      """, conn, tx))
    {
      history.Parameters.AddWithValue(factKey);
      history.Parameters.AddWithValue(change.AlarmKey);
      history.Parameters.AddWithValue(change.Started ? "alarm.started" : "alarm.ended");
      history.Parameters.AddWithValue(change.SourceKind);
      history.Parameters.AddWithValue(change.SourceId);
      history.Parameters.AddWithValue(change.PartKind);
      history.Parameters.AddWithValue(change.PartToken);
      history.Parameters.AddWithValue(change.AlarmKind);
      history.Parameters.AddWithValue(change.ObjectId);
      history.Parameters.AddWithValue(change.CameraId);
      history.Parameters.AddWithValue(change.OccurredAt);
      history.Parameters.AddWithValue(parametersJson);
      history.Parameters.AddWithValue(now);
      var inserted = await history.ExecuteScalarAsync(ct);
      if (inserted is not null)
      {
        await ReactionsOutbox.WriteReactionAsync(
          conn, tx, source, snapshot, ReactionsStore.FactUuid(factKey), 1, change.OccurredAt, ct);
      }
    }

    await tx.CommitAsync(ct);
  }

  public async Task<IReadOnlyList<StoredInputCondition>> GetStoredInputConditionsAsync(
    CancellationToken ct)
  {
    await using var conn = await _dataSource.OpenConnectionAsync(ct);
    await using var cmd = new NpgsqlCommand("""
      SELECT source_kind, source_id, part_kind, part_token, contact, polarity_known
      FROM condition_state
      WHERE part_kind = 'digital_input'
      ORDER BY source_kind, source_id, part_kind, part_token;
      """, conn);
    var result = new List<StoredInputCondition>();
    await using var reader = await cmd.ExecuteReaderAsync(ct);
    while (await reader.ReadAsync(ct))
    {
      result.Add(new StoredInputCondition(
        reader.GetString(0),
        reader.GetString(1),
        reader.GetString(2),
        reader.GetString(3),
        reader.IsDBNull(4) ? null : reader.GetString(4),
        reader.GetBoolean(5)));
    }
    return result;
  }

  /// <summary>
  /// Persists the pending actions of one matched subscription and, when this trigger has no rows
  /// yet, enforces the persisted cooldown. Returns the number of actions newly inserted.
  /// </summary>
  public async Task<int> InsertLocalActionsAsync(
    string subscriptionId,
    int cooldownMs,
    string sourceObjectId,
    IReadOnlyList<LocalActionInsert> inserts,
    ReactionsSourceContext? source,
    CancellationToken ct)
  {
    if (inserts.Count == 0)
      return 0;
    var now = _time.GetUtcNow().UtcDateTime;
    var triggerId = inserts[0].TriggerId;
    var revision = inserts[0].Revision;

    await using var conn = await _dataSource.OpenConnectionAsync(ct);
    await using var tx = await conn.BeginTransactionAsync(ct);

    var existing = await HasTriggerActionsAsync(
      conn, tx, triggerId, subscriptionId, revision, ct);
    if (!existing)
    {
      if (cooldownMs > 0)
      {
        await using var lockCooldown = new NpgsqlCommand("""
          SELECT last_fired_at FROM reaction_cooldown
          WHERE subscription_id = $1 AND source_object_id = $2
          FOR UPDATE;
          """, conn, tx);
        lockCooldown.Parameters.AddWithValue(subscriptionId);
        lockCooldown.Parameters.AddWithValue(sourceObjectId);
        var last = await lockCooldown.ExecuteScalarAsync(ct);
        if (last is DateTime lastFired && now - lastFired < TimeSpan.FromMilliseconds(cooldownMs))
        {
          await tx.CommitAsync(ct);
          return 0;
        }
      }
    }

    var insertedCount = 0;
    foreach (var action in inserts)
    {
      var historyKey = $"action:{action.TriggerId}:{action.SubscriptionId}:{action.Revision}:" +
        $"{action.ActionPosition}:{action.Target}";
      var parametersJson = JsonSerializer.Serialize(new
      {
        event_id = action.EventId,
        camera_id = action.CameraId,
        timeout_seconds = action.TimeoutSeconds,
        raise_alarm = action.RaiseAlarm,
        alarm_start_ts = action.AlarmStartTs.ToString("O"),
      });

      await using (var insert = new NpgsqlCommand("""
        INSERT INTO reaction_action
          (trigger_id, subscription_id, revision, action_position, target, delivery_key,
           causation_id, event_id, camera_id, timeout_seconds, raise_alarm, alarm_start_ts,
           scope, status, attempts, last_error, created_at, updated_at)
        VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11, $12, $13, 'pending', 0, '', $14, $14)
        ON CONFLICT (trigger_id, subscription_id, revision, action_position, target) DO NOTHING
        RETURNING target;
        """, conn, tx))
      {
        insert.Parameters.AddWithValue(action.TriggerId);
        insert.Parameters.AddWithValue(action.SubscriptionId);
        insert.Parameters.AddWithValue(action.Revision);
        insert.Parameters.AddWithValue(action.ActionPosition);
        insert.Parameters.AddWithValue(action.Target);
        insert.Parameters.AddWithValue(action.DeliveryKey);
        insert.Parameters.AddWithValue(action.CausationId);
        insert.Parameters.AddWithValue(action.EventId);
        insert.Parameters.AddWithValue(action.CameraId);
        insert.Parameters.AddWithValue(action.TimeoutSeconds);
        insert.Parameters.AddWithValue(action.RaiseAlarm);
        insert.Parameters.AddWithValue(action.AlarmStartTs);
        insert.Parameters.AddWithValue(action.Scope);
        insert.Parameters.AddWithValue(now);
        var inserted = await insert.ExecuteScalarAsync(ct);
        if (inserted is null)
          continue;
      }
      insertedCount++;

      await using (var history = new NpgsqlCommand("""
        INSERT INTO reaction_history
          (fact_key, alarm_key, kind, source_kind, source_id, part_kind, part_token,
           object_id, camera_id, subscription_id, rule_version, scope, occurred_at, payload,
           recorded_at)
        VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11, $12, $13, $14::jsonb, $15)
        ON CONFLICT (fact_key) DO NOTHING;
        """, conn, tx))
      {
        history.Parameters.AddWithValue(historyKey);
        history.Parameters.AddWithValue(action.Outbox.AlarmKey ?? string.Empty);
        history.Parameters.AddWithValue("reaction.action");
        history.Parameters.AddWithValue(action.Outbox.SourceKind);
        history.Parameters.AddWithValue(action.Outbox.SourceId);
        history.Parameters.AddWithValue(action.Outbox.PartKind);
        history.Parameters.AddWithValue(action.Outbox.PartToken);
        history.Parameters.AddWithValue(action.Outbox.ObjectId ?? string.Empty);
        history.Parameters.AddWithValue(action.CameraId);
        history.Parameters.AddWithValue(action.SubscriptionId);
        history.Parameters.AddWithValue(action.Revision);
        history.Parameters.AddWithValue(action.Scope);
        history.Parameters.AddWithValue(action.Outbox.OccurredAt);
        history.Parameters.AddWithValue(parametersJson);
        history.Parameters.AddWithValue(now);
        await history.ExecuteNonQueryAsync(ct);
      }

      var snapshot = action.Outbox with
      {
        ParametersJson = parametersJson,
        DeliveryKey = historyKey,
        Scope = action.Scope,
        SubscriptionId = action.SubscriptionId,
        RuleVersion = action.Revision,
        State = "scheduled",
        CameraId = action.CameraId,
      };
      await ReactionsOutbox.WriteReactionAsync(
        conn, tx, source, snapshot, ReactionsStore.FactUuid(historyKey), 1,
        snapshot.OccurredAt, ct);
    }

    if (insertedCount > 0)
    {
      await using var upsertCooldown = new NpgsqlCommand("""
        INSERT INTO reaction_cooldown (subscription_id, source_object_id, last_fired_at)
        VALUES ($1, $2, $3)
        ON CONFLICT (subscription_id, source_object_id)
        DO UPDATE SET last_fired_at = EXCLUDED.last_fired_at;
        """, conn, tx);
      upsertCooldown.Parameters.AddWithValue(subscriptionId);
      upsertCooldown.Parameters.AddWithValue(sourceObjectId);
      upsertCooldown.Parameters.AddWithValue(now);
      await upsertCooldown.ExecuteNonQueryAsync(ct);
    }

    await tx.CommitAsync(ct);
    return insertedCount;
  }

  private static async Task<bool> HasTriggerActionsAsync(
    NpgsqlConnection conn, NpgsqlTransaction tx, string triggerId, string subscriptionId,
    int revision, CancellationToken ct)
  {
    await using var cmd = new NpgsqlCommand("""
      SELECT EXISTS (
        SELECT 1 FROM reaction_action
        WHERE trigger_id = $1 AND subscription_id = $2 AND revision = $3);
      """, conn, tx);
    cmd.Parameters.AddWithValue(triggerId);
    cmd.Parameters.AddWithValue(subscriptionId);
    cmd.Parameters.AddWithValue(revision);
    return (bool)(await cmd.ExecuteScalarAsync(ct))!;
  }

  public async Task<IReadOnlyList<PendingLocalAction>> GetPendingActionsAsync(
    int limit, CancellationToken ct)
  {
    await using var conn = await _dataSource.OpenConnectionAsync(ct);
    await using var cmd = new NpgsqlCommand("""
      SELECT trigger_id, subscription_id, revision, action_position, target, delivery_key,
             event_id, camera_id, timeout_seconds, raise_alarm, alarm_start_ts, scope, attempts
      FROM reaction_action
      WHERE status = 'pending'
      ORDER BY created_at, trigger_id, action_position
      LIMIT $1;
      """, conn);
    cmd.Parameters.AddWithValue(limit);
    var result = new List<PendingLocalAction>();
    await using var reader = await cmd.ExecuteReaderAsync(ct);
    while (await reader.ReadAsync(ct))
    {
      result.Add(new PendingLocalAction(
        reader.GetString(0),
        reader.GetString(1),
        reader.GetInt32(2),
        reader.GetInt32(3),
        reader.GetString(4),
        reader.GetString(5),
        reader.GetString(6),
        reader.GetString(7),
        reader.GetInt32(8),
        reader.GetBoolean(9),
        DateTime.SpecifyKind(reader.GetDateTime(10), DateTimeKind.Utc),
        reader.GetString(11),
        reader.GetInt32(12)));
    }
    return result;
  }

  public async Task CompleteActionAsync(
    PendingLocalAction action, bool success, string error, CancellationToken ct)
  {
    await using var conn = await _dataSource.OpenConnectionAsync(ct);
    await using var cmd = new NpgsqlCommand("""
      UPDATE reaction_action
      SET attempts = attempts + 1,
          status = CASE
            WHEN $6 THEN 'done'
            WHEN attempts + 1 >= $7 THEN 'failed'
            ELSE 'pending'
          END,
          last_error = CASE WHEN $6 THEN last_error ELSE $8 END,
          updated_at = now()
      WHERE trigger_id = $1 AND subscription_id = $2 AND revision = $3
        AND action_position = $4 AND target = $5;
      """, conn);
    cmd.Parameters.AddWithValue(action.TriggerId);
    cmd.Parameters.AddWithValue(action.SubscriptionId);
    cmd.Parameters.AddWithValue(action.Revision);
    cmd.Parameters.AddWithValue(action.ActionPosition);
    cmd.Parameters.AddWithValue(action.Target);
    cmd.Parameters.AddWithValue(success);
    cmd.Parameters.AddWithValue(MaxAttempts);
    cmd.Parameters.AddWithValue(error ?? string.Empty);
    await cmd.ExecuteNonQueryAsync(ct);
  }
}
