using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using VmsMap.Adapter;
using VmsMap.Clients;
using VmsMap.Db;
using VmsMap.Domain;
using VmsJournal;

namespace VmsMap.Journal;

/// <summary>Wakes the projection worker right after a batch is committed to the inbox.</summary>
public sealed class OutboundProjectionSignal
{
  private readonly SemaphoreSlim _signal = new(0, 1);

  public void Notify()
  {
    try { _signal.Release(); }
    catch (SemaphoreFullException) { /* signals coalesce */ }
  }

  public async Task WaitAsync(TimeSpan timeout, CancellationToken ct)
  {
    try
    {
      await _signal.WaitAsync(timeout, ct).ConfigureAwait(false);
    }
    catch (OperationCanceledException)
    {
    }
  }
}

public sealed class OutboundProjectionSchemaException(string message) : Exception(message);

/// <summary>
/// Applies accepted inbox facts to the map's projection: retention episodes through the one
/// verified AlarmService entry and the accepted journal copy, with the inbox mark in the same
/// transaction. A failing fact stops only its own stream for the rest of the pass; other streams
/// and local recording continue.
/// </summary>
public sealed class OutboundProjectionService(
  OutboundInboxStore store,
  IServiceScopeFactory scopes,
  ILogger<OutboundProjectionService> logger)
{
  private const string RetentionEpisodeKind = "retention.episode";
  private const string RetentionTombstoneKind = "retention.tombstone";
  private const string SourceOutageKind = "source.outage";
  private const string SourceOutageTombstoneKind = "source.outage.tombstone";
  private const string ReactionFactKind = JournalFactKinds.ReactionFact;

  public async Task<int> ProcessPendingAsync(CancellationToken ct)
  {
    var pending = await store.ListPendingAsync(200, ct);
    if (pending.Count == 0)
      return 0;

    var processed = 0;
    var failedStreams = new HashSet<string>(StringComparer.Ordinal);
    foreach (var fact in pending)
    {
      ct.ThrowIfCancellationRequested();
      var streamKey = $"{fact.MembershipId}\n{fact.Producer}\n{fact.Receiver}\n{fact.Partition}";
      if (failedStreams.Contains(streamKey))
        continue;
      try
      {
        if (await ProcessFactAsync(fact, ct))
          processed++;
      }
      catch (OperationCanceledException) when (ct.IsCancellationRequested)
      {
        throw;
      }
      catch (OutboundProjectionSchemaException ex)
      {
        logger.LogWarning(ex,
          "Outbound projection schema error on stream {Stream}: {Detail}", streamKey, ex.Message);
        await store.MarkStreamSchemaErrorAsync(fact, ex.Message, ct);
        failedStreams.Add(streamKey);
      }
      catch (Exception ex)
      {
        logger.LogWarning(ex,
          "Outbound projection failed for fact {Kind} {Uuid} revision {Revision} on stream {Stream}; retrying later",
          fact.FactKind, fact.FactUuid, fact.FactRevision, streamKey);
        failedStreams.Add(streamKey);
      }
    }
    return processed;
  }

  private async Task<bool> ProcessFactAsync(PendingFact fact, CancellationToken ct)
  {
    using var scope = scopes.CreateScope();
    var db = scope.ServiceProvider.GetRequiredService<VmsMapDbContext>();
    var alarms = scope.ServiceProvider.GetRequiredService<AlarmService>();
    var cameraNodes = scope.ServiceProvider.GetRequiredService<CameraNodeService>();
    var catalog = scope.ServiceProvider.GetRequiredService<ICameraCatalog>();
    var devices = scope.ServiceProvider.GetRequiredService<IDeviceCatalog>();
    var alarmStore = fact.FactKind == ReactionFactKind
      ? scope.ServiceProvider.GetRequiredService<AlarmStore>() : null;
    var eventsWriter = fact.FactKind == ReactionFactKind
      ? scope.ServiceProvider.GetRequiredService<EventsWriter>() : null;

    var preview = await db.AcceptedFacts.AsNoTracking().FirstOrDefaultAsync(
      f => f.origin == fact.Origin && f.fact_kind == fact.FactKind &&
           f.fact_uuid == fact.FactUuid && f.fact_revision == fact.FactRevision, ct);
    if (preview is null || preview.processed_at is not null)
      return false;

    RetentionEpisodeSnapshot? retention = null;
    CameraInfo? camera = null;
    var assignmentCurrent = true;
    var sessionLive = false;
    if (fact.FactKind == RetentionEpisodeKind)
    {
      retention = JournalSnapshots.DeserializeRetention(preview.payload);
      camera = await catalog.GetAsync(retention.CameraId, ct);
      if (preview.assignment_revision > 0)
      {
        var device = await devices.GetAsync(retention.CameraId, ct);
        var currentRevision = device?.Camera?.AssignmentRevision ?? 0;
        if (currentRevision > (ulong)Math.Max(0, preview.assignment_revision))
          assignmentCurrent = false;
      }
    }
    if (fact.FactKind is RetentionEpisodeKind or ReactionFactKind)
    {
      sessionLive = preview.source_session_number > 0 &&
                    preview.source_session_number == preview.delivery_session_number &&
                    await store.IsSessionLiveAsync(
                      preview.stream_membership_id, (ulong)preview.delivery_session_number, ct);
    }

    // EnsureDeviceAsync owns its transaction; run it before this fact's transaction opens so the
    // node exists even if the projection later retries.
    if (fact.FactKind == RetentionEpisodeKind && camera is not null)
      await cameraNodes.EnsureCameraAsync(camera, ct);

    var relational = db.Database.IsRelational();
    await using var tx = relational
      ? await db.Database.BeginTransactionAsync(ct)
      : null;

    var row = relational
      ? await db.AcceptedFacts.FromSqlInterpolated($"""
          SELECT * FROM accepted_fact
          WHERE origin = {fact.Origin} AND fact_kind = {fact.FactKind}
            AND fact_uuid = {fact.FactUuid} AND fact_revision = {fact.FactRevision}
          FOR UPDATE
          """).FirstOrDefaultAsync(ct)
      : await db.AcceptedFacts.FirstOrDefaultAsync(
        f => f.origin == fact.Origin && f.fact_kind == fact.FactKind &&
             f.fact_uuid == fact.FactUuid && f.fact_revision == fact.FactRevision, ct);
    if (row is null || row.processed_at is not null)
    {
      if (tx is not null)
        await tx.CommitAsync(ct);
      return false;
    }

    var result = await ProjectAsync(
      db, alarms, alarmStore, eventsWriter, cameraNodes, fact, row, retention, camera,
      assignmentCurrent, sessionLive, relational, ct);

    row.processed_at = DateTime.UtcNow;
    row.processing_result = result;
    row.processing_error = "";
    await db.SaveChangesAsync(ct);
    if (tx is not null)
      await tx.CommitAsync(ct);
    return true;
  }

  private async Task<string> ProjectAsync(
    VmsMapDbContext db,
    AlarmService alarms,
    AlarmStore? alarmStore,
    EventsWriter? eventsWriter,
    CameraNodeService cameraNodes,
    PendingFact fact,
    DBAcceptedFact row,
    RetentionEpisodeSnapshot? retention,
    CameraInfo? camera,
    bool assignmentCurrent,
    bool sessionLive,
    bool relational,
    CancellationToken ct)
  {
    switch (fact.FactKind)
    {
      case RetentionEpisodeKind:
      {
        if (retention is null)
          throw new OutboundProjectionSchemaException("retention snapshot was not decoded");
        if (await IsTombstonedAsync(db, RetentionEpisodeKind, fact.FactUuid, ct))
          return "tombstoned";

        var existing = relational
          ? await db.RetentionEpisodes.FromSqlInterpolated($"""
              SELECT * FROM retention_episode WHERE event_uuid = {fact.FactUuid} FOR UPDATE
              """).FirstOrDefaultAsync(ct)
          : await db.RetentionEpisodes.FirstOrDefaultAsync(e => e.event_uuid == fact.FactUuid, ct);

        if (existing is not null)
        {
          if (retention.Revision < existing.revision)
            return "stale_revision";
          if (retention.Revision == existing.revision)
          {
            return existing.origin == fact.Origin && existing.payload_sha256 == row.payload_sha256
              ? "duplicate"
              : "content_conflict";
          }
        }

        if (existing is null)
        {
          existing = new DBRetentionEpisode
          {
            event_uuid = fact.FactUuid,
            event_id = retention.EventId,
            camera_id = Guid.Parse(retention.CameraId),
            stream_name = retention.StreamName,
            alarm_start_ts = JournalSnapshots.NormalizeUtc(retention.AlarmStartTs),
            alarm_end_ts = JournalSnapshots.NormalizeUtc(retention.AlarmEndTs),
            expected_end_ts = JournalSnapshots.NormalizeUtc(retention.ExpectedEndTs),
            object_id = retention.ObjectId,
            trigger = retention.Trigger,
            raise_alarm = retention.RaiseAlarm,
            revision = retention.Revision,
            origin = fact.Origin,
            payload_sha256 = row.payload_sha256,
            source_occurred_at = JournalSnapshots.NormalizeUtc(row.occurred_at),
            source_session_number = row.source_session_number,
            assignment_revision = row.assignment_revision,
            updated_at = DateTime.UtcNow,
          };
          db.RetentionEpisodes.Add(existing);
        }
        else
        {
          existing.event_id = retention.EventId;
          existing.camera_id = Guid.Parse(retention.CameraId);
          existing.stream_name = retention.StreamName;
          existing.alarm_start_ts = JournalSnapshots.NormalizeUtc(retention.AlarmStartTs);
          existing.alarm_end_ts = JournalSnapshots.NormalizeUtc(retention.AlarmEndTs);
          existing.expected_end_ts = JournalSnapshots.NormalizeUtc(retention.ExpectedEndTs);
          existing.object_id = retention.ObjectId;
          existing.trigger = retention.Trigger;
          existing.raise_alarm = retention.RaiseAlarm;
          existing.revision = retention.Revision;
          existing.origin = fact.Origin;
          existing.payload_sha256 = row.payload_sha256;
          existing.source_occurred_at = JournalSnapshots.NormalizeUtc(row.occurred_at);
          existing.source_session_number = row.source_session_number;
          existing.assignment_revision = row.assignment_revision;
          existing.updated_at = DateTime.UtcNow;
        }
        await db.SaveChangesAsync(ct);

        if (camera is null)
          return "camera_unknown";

        var allowLive = sessionLive && assignmentCurrent && retention.RaiseAlarm;
        var episode = new RetentionEpisode(
          JournalSnapshots.NormalizeUtc(retention.AlarmStartTs),
          JournalSnapshots.NormalizeUtc(retention.ExpectedEndTs),
          retention.StreamName,
          retention.Trigger,
          retention.EventUuid,
          retention.RaiseAlarm);
        await alarms.RecordVerifiedAsync(retention.CameraId, episode, allowLive, ct);
        return allowLive ? "applied" : "applied_history";
      }
      case RetentionTombstoneKind:
      {
        var tombstone = JournalSnapshots.DeserializeTombstone(row.payload);
        await RecordTombstoneAsync(db, RetentionEpisodeKind, fact.FactUuid, tombstone.Result,
          fact.Origin, row, ct);
        var episode = await db.RetentionEpisodes
          .FirstOrDefaultAsync(e => e.event_uuid == fact.FactUuid, ct);
        if (episode is not null)
          db.RetentionEpisodes.Remove(episode);
        await db.SaveChangesAsync(ct);
        return "tombstoned";
      }
      case SourceOutageKind:
      {
        var snapshot = JournalSnapshots.DeserializeOutage(row.payload);
        if (await IsTombstonedAsync(db, SourceOutageKind, fact.FactUuid, ct))
          return "tombstoned";
        var existing = relational
          ? await db.SourceOutages.FromSqlInterpolated($"""
              SELECT * FROM source_outage WHERE outage_uid = {fact.FactUuid} FOR UPDATE
              """).FirstOrDefaultAsync(ct)
          : await db.SourceOutages.FirstOrDefaultAsync(o => o.outage_uid == fact.FactUuid, ct);
        if (existing is not null)
        {
          if (snapshot.Revision < existing.revision)
            return "stale_revision";
          if (snapshot.Revision == existing.revision)
          {
            return existing.origin == fact.Origin && existing.payload_sha256 == row.payload_sha256
              ? "duplicate"
              : "content_conflict";
          }
        }
        if (existing is null)
        {
          existing = new DBSourceOutage
          {
            outage_uid = fact.FactUuid,
            camera_id = Guid.Parse(snapshot.CameraId),
            stream_name = snapshot.StreamName ?? "",
            started_ts = JournalSnapshots.NormalizeUtc(snapshot.StartedTs),
            ended_ts = snapshot.EndedTs is { } ended
              ? JournalSnapshots.NormalizeUtc(ended) : null,
            cause = snapshot.Cause,
            state = snapshot.State,
            filled_ms = snapshot.FilledMs,
            attempts = snapshot.Attempts,
            message = snapshot.Message,
            revision = snapshot.Revision,
            origin = fact.Origin,
            payload_sha256 = row.payload_sha256,
            source_occurred_at = JournalSnapshots.NormalizeUtc(row.occurred_at),
            source_session_number = row.source_session_number,
            assignment_revision = row.assignment_revision,
            updated_at = DateTime.UtcNow,
          };
          db.SourceOutages.Add(existing);
        }
        else
        {
          existing.camera_id = Guid.Parse(snapshot.CameraId);
          existing.stream_name = snapshot.StreamName ?? "";
          existing.started_ts = JournalSnapshots.NormalizeUtc(snapshot.StartedTs);
          existing.ended_ts = snapshot.EndedTs is { } ended
            ? JournalSnapshots.NormalizeUtc(ended) : null;
          existing.cause = snapshot.Cause;
          existing.state = snapshot.State;
          existing.filled_ms = snapshot.FilledMs;
          existing.attempts = snapshot.Attempts;
          existing.message = snapshot.Message;
          existing.revision = snapshot.Revision;
          existing.origin = fact.Origin;
          existing.payload_sha256 = row.payload_sha256;
          existing.source_occurred_at = JournalSnapshots.NormalizeUtc(row.occurred_at);
          existing.source_session_number = row.source_session_number;
          existing.assignment_revision = row.assignment_revision;
          existing.updated_at = DateTime.UtcNow;
        }
        await db.SaveChangesAsync(ct);
        return "applied";
      }
      case SourceOutageTombstoneKind:
      {
        var tombstone = JournalSnapshots.DeserializeTombstone(row.payload);
        await RecordTombstoneAsync(db, SourceOutageKind, fact.FactUuid, tombstone.Result,
          fact.Origin, row, ct);
        var outage = await db.SourceOutages
          .FirstOrDefaultAsync(o => o.outage_uid == fact.FactUuid, ct);
        if (outage is not null)
          db.SourceOutages.Remove(outage);
        await db.SaveChangesAsync(ct);
        return "tombstoned";
      }
      case JournalFactKinds.ReactionFact:
        return await ProjectReactionAsync(
          db, alarmStore, eventsWriter, fact, row, sessionLive, ct);
      default:
        throw new OutboundProjectionSchemaException($"unknown fact kind '{fact.FactKind}'");
    }
  }

  /// <summary>
  /// Projects one Node reaction observation (plan 47e §3.2): history is always kept, while the
  /// current condition state and the alarm rows change only for a fresh live-session fact whose
  /// stream sequence is not older than what the condition already holds. A historical replay or a
  /// late transition therefore never overwrites a live contact or an operator acknowledgement.
  /// </summary>
  private static async Task<string> ProjectReactionAsync(
    VmsMapDbContext db,
    AlarmStore? alarmStore,
    EventsWriter? eventsWriter,
    PendingFact fact,
    DBAcceptedFact row,
    bool sessionLive,
    CancellationToken ct)
  {
    var snapshot = JournalSnapshots.DeserializeReaction(row.payload);
    if (string.IsNullOrWhiteSpace(snapshot.DeliveryKey))
      throw new OutboundProjectionSchemaException("reaction fact snapshot has no delivery_key");

    var occurredAt = snapshot.OccurredAt == default
      ? (DateTime?)null : JournalSnapshots.NormalizeUtc(snapshot.OccurredAt);
    var historyExists = await db.ReactionHistory.AsNoTracking().AnyAsync(
      h => h.membership_id == fact.MembershipId && h.fact_uuid == fact.FactUuid &&
           h.fact_revision == fact.FactRevision, ct);
    if (!historyExists)
    {
      db.ReactionHistory.Add(new DBReactionHistory
      {
        membership_id = fact.MembershipId,
        fact_uuid = fact.FactUuid,
        fact_revision = fact.FactRevision,
        fact_key = snapshot.DeliveryKey,
        kind = snapshot.Kind,
        transition = snapshot.Transition,
        source_kind = snapshot.SourceKind,
        source_id = snapshot.SourceId,
        part_kind = snapshot.PartKind,
        part_token = snapshot.PartToken ?? string.Empty,
        contact = snapshot.Contact,
        active = snapshot.Active,
        state = snapshot.State,
        alarm_key = snapshot.AlarmKey,
        alarm_kind = snapshot.AlarmKind,
        object_id = snapshot.ObjectId ?? string.Empty,
        camera_id = snapshot.CameraId ?? string.Empty,
        subscription_id = snapshot.SubscriptionId,
        rule_version = snapshot.RuleVersion,
        scope = snapshot.Scope ?? string.Empty,
        occurred_at = occurredAt,
        source_session_number = (long)row.source_session_number,
        delivery_session_number = (long)row.delivery_session_number,
        fresh = sessionLive,
        payload = string.IsNullOrWhiteSpace(snapshot.ParametersJson) ? "{}" : snapshot.ParametersJson,
        recorded_at = DateTime.UtcNow,
      });
    }

    var isDevice = snapshot.Kind == "device.fact";
    var isAlarm = snapshot.Kind == "alarm.fact";
    if (!sessionLive || (!isDevice && !isAlarm))
    {
      await db.SaveChangesAsync(ct);
      return "recorded_history";
    }

    var condition = await db.ReactionConditions.FirstOrDefaultAsync(
      c => c.source_kind == snapshot.SourceKind && c.source_id == snapshot.SourceId &&
           c.part_kind == snapshot.PartKind && c.part_token == snapshot.PartToken, ct);
    if (condition is not null && condition.source_sequence > row.last_seq)
    {
      // A late transition from the same live session must not overwrite a newer live contact.
      await db.SaveChangesAsync(ct);
      return "recorded_history";
    }
    var isNewCondition = condition is null;
    var oldContact = condition?.contact;
    var oldActive = condition?.active;
    var oldState = condition?.state;
    Guid? nodeObjectId = null;
    if (isDevice)
    {
      nodeObjectId = await ResolveDeviceObjectIdAsync(db, snapshot, ct);
      if (isNewCondition)
      {
        condition = new DBReactionCondition
        {
          source_kind = snapshot.SourceKind,
          source_id = snapshot.SourceId,
          part_kind = snapshot.PartKind,
          part_token = snapshot.PartToken ?? string.Empty,
        };
        db.ReactionConditions.Add(condition);
      }
    }
    else if (isNewCondition)
    {
      condition = new DBReactionCondition
      {
        source_kind = snapshot.SourceKind,
        source_id = snapshot.SourceId,
        part_kind = snapshot.PartKind,
        part_token = snapshot.PartToken ?? string.Empty,
      };
      db.ReactionConditions.Add(condition);
    }
    if (!string.IsNullOrWhiteSpace(snapshot.ObjectId))
      condition!.object_id = snapshot.ObjectId!;
    else if (nodeObjectId is not null)
      condition!.object_id = nodeObjectId.Value.ToString("D");
    if (!string.IsNullOrWhiteSpace(snapshot.CameraId))
      condition!.camera_id = snapshot.CameraId!;
    condition!.source_sequence = row.last_seq;
    condition.source_session_number = (long)row.source_session_number;
    condition.observed_at = occurredAt;
    condition.updated_at = DateTime.UtcNow;

    if (isDevice)
    {
      condition.contact = snapshot.Contact;
      condition.active = snapshot.Active;
      if (snapshot.State is not null)
        condition.state = snapshot.State;
      if (eventsWriter is not null && nodeObjectId is not null)
      {
        await WriteDeviceJournalAsync(
          eventsWriter, snapshot, nodeObjectId.Value, occurredAt,
          isNewCondition, oldContact, oldActive, oldState, ct);
      }
    }
    else
    {
      var started = string.Equals(snapshot.State, "started", StringComparison.Ordinal) ||
                    string.Equals(snapshot.Transition, "started", StringComparison.Ordinal);
      condition.alarm_active = started;
      condition.alarm_kind = snapshot.AlarmKind ?? string.Empty;
      if (alarmStore is null)
        throw new OutboundProjectionSchemaException("alarm store is not available for a reaction alarm");
      await ApplyReactionAlarmAsync(alarmStore, snapshot, started, ct);
    }

    await db.SaveChangesAsync(ct);
    return "applied";
  }

  private static async Task<Guid?> ResolveDeviceObjectIdAsync(
    VmsMapDbContext db, ReactionFactSnapshot snapshot, CancellationToken ct)
  {
    var token = snapshot.PartToken ?? string.Empty;
    var row = await db.DeviceNodes.AsNoTracking()
      .Where(n => n.source_kind == snapshot.SourceKind
                  && n.source_id == snapshot.SourceId
                  && n.part_kind == snapshot.PartKind
                  && n.part_token == token)
      .Select(n => new { n.object_id })
      .FirstOrDefaultAsync(ct);
    return row?.object_id;
  }

  /// <summary>
  /// Projects one fresh live device fact into the map journal (plan 47e §3.3): the Site keeps
  /// operational subscriptions for new facts while connected. A historical replay never reaches
  /// this method, and the event carries the original fact time — not the projection time — so a
  /// retention window is measured from what happened.
  /// </summary>
  private static async Task WriteDeviceJournalAsync(
    EventsWriter events,
    ReactionFactSnapshot snapshot,
    Guid objectId,
    DateTime? occurredAt,
    bool isNewCondition,
    string? oldContact,
    bool? oldActive,
    string? oldState,
    CancellationToken ct)
  {
    var token = snapshot.PartToken ?? string.Empty;
    var timestamp = occurredAt ?? DateTime.UtcNow;
    var cameraId = !string.IsNullOrWhiteSpace(snapshot.CameraId)
      ? snapshot.CameraId!
      : string.Equals(snapshot.SourceKind, "camera", StringComparison.Ordinal)
        ? snapshot.SourceId
        : string.Empty;

    EventDTO? evt = null;
    var partKind = snapshot.PartKind;
    if (string.Equals(partKind, "digital_input", StringComparison.Ordinal) &&
        snapshot.Contact is SensorContacts.Open or SensorContacts.Closed &&
        (isNewCondition || !string.Equals(oldContact, snapshot.Contact, StringComparison.Ordinal)))
    {
      evt = new EventDTO
      {
        id = EventIds.ForReaction(snapshot.DeliveryKey, "sensor"),
        object_id = objectId.ToString("D"),
        event_name = "sensor",
        event_priority = 0,
        timestamp = timestamp,
        param0 = snapshot.Contact,
        extra_props =
        [
          Text("source_kind", snapshot.SourceKind),
          Text("source_id", snapshot.SourceId),
          Text("camera_id", cameraId.Length > 0 ? cameraId : snapshot.SourceId),
          Text("part_kind", partKind),
          Text("token", token),
          Text("polarity_known", "true"),
          Text("contact", snapshot.Contact),
          Text("observed_at", timestamp.ToString("O", CultureInfo.InvariantCulture)),
        ],
      };
    }
    else if (string.Equals(partKind, "relay", StringComparison.Ordinal) &&
             snapshot.Active is { } active &&
             (isNewCondition || oldActive != active))
    {
      evt = new EventDTO
      {
        id = EventIds.ForReaction(snapshot.DeliveryKey, "relay"),
        object_id = objectId.ToString("D"),
        event_name = "relay",
        event_priority = 0,
        timestamp = timestamp,
        param0 = active ? "active" : "inactive",
        extra_props =
        [
          Text("source_kind", snapshot.SourceKind),
          Text("source_id", snapshot.SourceId),
          Text("camera_id", cameraId.Length > 0 ? cameraId : snapshot.SourceId),
          Text("part_kind", partKind),
          Text("token", token),
          Text("polarity_known", "true"),
          Text("active", active ? "true" : "false"),
          Text("observed_at", timestamp.ToString("O", CultureInfo.InvariantCulture)),
        ],
      };
    }
    else if (!string.IsNullOrWhiteSpace(snapshot.State) &&
             (isNewCondition || !string.Equals(oldState, snapshot.State, StringComparison.Ordinal)))
    {
      evt = new EventDTO
      {
        id = EventIds.ForReaction(snapshot.DeliveryKey, "device_state"),
        object_id = objectId.ToString("D"),
        event_name = "device_state",
        event_priority = 0,
        timestamp = timestamp,
        param0 = snapshot.State,
        extra_props =
        [
          Text("source_kind", snapshot.SourceKind),
          Text("source_id", snapshot.SourceId),
          Text("part_kind", partKind),
          Text("token", token),
          Text("state", snapshot.State),
        ],
      };
    }

    if (evt is not null)
      await events.WriteAsync([evt], ct);
  }

  private static ObjExtraPropertyDTO Text(string name, string value) => new()
  {
    prop_name = name,
    str_val = value,
  };

  private static async Task ApplyReactionAlarmAsync(
    AlarmStore alarms, ReactionFactSnapshot snapshot, bool started, CancellationToken ct)
  {
    if (!Guid.TryParse(snapshot.ObjectId, out var objectId) || objectId == Guid.Empty)
      return;
    var alarmKind = snapshot.AlarmKind ?? string.Empty;
    if (string.Equals(alarmKind, "sensor", StringComparison.Ordinal))
    {
      var dedupKey = SensorAlarmService.DedupKey(
        snapshot.SourceKind, snapshot.SourceId, snapshot.PartKind, snapshot.PartToken);
      if (started)
      {
        await alarms.RaiseAsync(new RaiseAlarmSpec(
          ObjectId: objectId,
          Source: AlarmSource.Sensor,
          DedupKey: dedupKey,
          Trigger: snapshot.Contact ?? SensorConditionRule.ArmedWithActiveCondition), ct);
      }
      else
      {
        await alarms.NormalAsync(objectId, dedupKey, ct);
      }
      return;
    }

    var category = alarmKind switch
    {
      FirePanelRule.AlarmKind => FirePanelStates.FireAlarm,
      FirePanelRule.PrealarmKind => FirePanelStates.FirePrealarm,
      FirePanelRule.FaultKind => FirePanelStates.FireFault,
      _ => null,
    };
    if (category is null)
      return;
    var condition = FirePanelRule.ForState(category);
    if (condition is null)
      return;
    var fireDedup = FirePanelRule.DedupKey(condition, objectId);
    if (started)
    {
      await alarms.RaiseAsync(new RaiseAlarmSpec(
        ObjectId: objectId,
        Source: AlarmSource.Fire,
        DedupKey: fireDedup,
        Severity: condition.Critical ? AlarmSeverity.Critical : AlarmSeverity.Warning,
        Trigger: condition.Trigger), ct);
    }
    else
    {
      await alarms.NormalFireAsync(objectId, fireDedup, ct);
    }
  }

  private static async Task<bool> IsTombstonedAsync(
    VmsMapDbContext db, string targetKind, Guid targetUuid, CancellationToken ct) =>
    await db.JournalTombstones.AsNoTracking().AnyAsync(
      t => t.target_kind == targetKind && t.target_uuid == targetUuid, ct);

  private static async Task RecordTombstoneAsync(
    VmsMapDbContext db, string targetKind, Guid targetUuid, string result, string origin,
    DBAcceptedFact row, CancellationToken ct)
  {
    var existing = await db.JournalTombstones.FirstOrDefaultAsync(
      t => t.target_kind == targetKind && t.target_uuid == targetUuid, ct);
    if (existing is null)
    {
      db.JournalTombstones.Add(new DBJournalTombstone
      {
        target_kind = targetKind,
        target_uuid = targetUuid,
        result = result,
        origin = origin,
        source_sequence = row.last_seq,
        recorded_at = DateTime.UtcNow,
      });
    }
    else
    {
      existing.result = result;
      existing.origin = origin;
      existing.source_sequence = row.last_seq;
      existing.recorded_at = DateTime.UtcNow;
    }
  }
}

/// <summary>
/// Runs pending projections after each durable inbox commit and periodically as a backstop.
/// </summary>
public sealed class OutboundProjectionWorker(
  OutboundProjectionService projections,
  OutboundProjectionSignal signal,
  ILogger<OutboundProjectionWorker> logger) : BackgroundService
{
  private static readonly TimeSpan IdleInterval = TimeSpan.FromSeconds(1);

  protected override async Task ExecuteAsync(CancellationToken stoppingToken)
  {
    while (!stoppingToken.IsCancellationRequested)
    {
      try
      {
        await projections.ProcessPendingAsync(stoppingToken);
      }
      catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
      {
        return;
      }
      catch (Exception ex)
      {
        logger.LogWarning(ex, "Outbound projection pass failed");
      }
      await signal.WaitAsync(IdleInterval, stoppingToken);
    }
  }
}
