using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;
using VmsMap.Clients;
using VmsMap.Db;
using VmsMap.Domain;
using VmsMap.Domain.Arming;
using VmsMap.Domain.Context;

namespace VmsMap.Adapter
{
  /// <summary>Everything a raise needs to know about the condition being reported.</summary>
  public sealed record RaiseAlarmSpec(
    Guid ObjectId,
    string Source,
    string DedupKey,
    string? Severity = null,
    DateTime? ExpectedEndTs = null,
    Guid? SourceEventId = null,
    string? Trigger = null,
    Guid? SubscriptionId = null);

  public enum AlarmMove
  {
    /// <summary>The transition happened and was written.</summary>
    Applied,
    /// <summary>The alarm was already in the state the caller asked for; nothing changed.</summary>
    Unchanged,
    /// <summary>The transition is forbidden from the row's current state.</summary>
    Refused,
    NotFound,
  }

  public sealed record AlarmOutcome(AlarmMove Move, DBAlarm? Alarm, string? Reason = null);

  /// <summary>
  /// The operator's alarm entity: raise, return to normal, acknowledge and close, each one
  /// transaction that takes the map's locks first, locks the alarm row, then writes the object's
  /// state and the lifecycle event.
  /// </summary>
  /// <remarks>
  /// The row is the single truth for what may happen next; the table in
  /// <c>docs/plans/square-merge/m2.4c-alarms.md</c> is its transition table. Two rules shape the
  /// code: an acknowledgement never clears <c>ALARM</c> — the physical condition is still there —
  /// and <c>ALARM</c> comes off only when no open alarm on the object still has an active
  /// condition.
  /// <para>
  /// Acknowledging a live condition on an armed node is allowed, but requires a comment: the
  /// arming lives in two other services and cannot be serialised with this transaction, so the
  /// check is a UX gate rather than a lock. The comment is what makes the acknowledgement a
  /// decision instead of a reflex; a disarmed node or a cleared condition needs no such note.
  /// </para>
  /// </remarks>
  public sealed class AlarmStore
  {
    public const string RaisedEvent = "alarm_raised";
    public const string AcknowledgedEvent = "alarm_acknowledged";
    public const string ReturnedEvent = "alarm_returned";
    public const string ClosedEvent = "alarm_closed";

    private const string SystemActor = "system";

    private readonly VmsMapDbContext _db;
    private readonly ObjectStateWriter _states;
    private readonly EventsWriter _events;
    private readonly IAlarmDefinitionsSource _definitions;
    private readonly EffectiveArmingResolver _arming;
    private readonly ContextScopeQuery _scope;
    private readonly ILogger<AlarmStore> _logger;
    private readonly DeviceHistoryGate _history;

    public AlarmStore(
      VmsMapDbContext db,
      ObjectStateWriter states,
      EventsWriter events,
      IAlarmDefinitionsSource definitions,
      EffectiveArmingResolver arming,
      ContextScopeQuery scope,
      ILogger<AlarmStore> logger,
      DeviceHistoryGate? history = null)
    {
      _db = db ?? throw new ArgumentNullException(nameof(db));
      _states = states ?? throw new ArgumentNullException(nameof(states));
      _events = events ?? throw new ArgumentNullException(nameof(events));
      _definitions = definitions ?? throw new ArgumentNullException(nameof(definitions));
      _arming = arming ?? throw new ArgumentNullException(nameof(arming));
      _scope = scope ?? throw new ArgumentNullException(nameof(scope));
      _logger = logger ?? throw new ArgumentNullException(nameof(logger));
      _history = history ?? new DeviceHistoryGate(db);
    }

    // ── Reads ────────────────────────────────────────────────────────────────────────────────────

    public async Task<DBAlarm?> FindAsync(Guid id, CancellationToken ct) =>
      await _db.Alarms.AsNoTracking().FirstOrDefaultAsync(a => a.id == id, ct);

    /// <summary>
    /// The open alarms raised after <paramref name="after"/>, newest first. Keyset, not offset: the
    /// open branch is ordered by (raised_at, id) and served by ix_alarms_open.
    /// </summary>
    public Task<List<DBAlarm>> OpenPageAsync(
      DateTime? after, Guid? afterId, int limit, CancellationToken ct)
    {
      var query = _db.Alarms.AsNoTracking()
        .Where(a => a.status != AlarmStatus.Closed);

      if (after is not null && afterId is not null)
      {
        query = query.Where(a =>
          a.raised_at < after.Value
          || (a.raised_at == after.Value && a.id.CompareTo(afterId.Value) < 0));
      }

      return query
        .OrderByDescending(a => a.raised_at)
        .ThenByDescending(a => a.id)
        .Take(limit)
        .ToListAsync(ct);
    }

    /// <summary>
    /// The alarms closed since <paramref name="since"/>, newest close first, by (closed_at, id) and
    /// ix_alarms_closed_at. A separate cursor from the open branch: one index does not serve both.
    /// </summary>
    public Task<List<DBAlarm>> ClosedPageAsync(
      DateTime since, DateTime? after, Guid? afterId, int limit, CancellationToken ct)
    {
      var query = _db.Alarms.AsNoTracking()
        .Where(a => a.status == AlarmStatus.Closed
                    && a.closed_at != null
                    && a.closed_at >= since);

      if (after is not null && afterId is not null)
      {
        query = query.Where(a =>
          a.closed_at < after.Value
          || (a.closed_at == after.Value && a.id.CompareTo(afterId.Value) < 0));
      }

      return query
        .OrderByDescending(a => a.closed_at)
        .ThenByDescending(a => a.id)
        .Take(limit)
        .ToListAsync(ct);
    }

    /// <summary>
    /// The open alarms of one node's context, newest first. The area is
    /// <see cref="ContextScopeQuery"/>'s and the caller's visibility is applied inside the same
    /// query, before the keyset predicate and the limit — a page is short because the accessible
    /// part is short, not because the first rows happened to be hidden.
    /// </summary>
    public Task<List<DBAlarm>> OpenContextPageAsync(
      Guid nodeId,
      bool includeDescendants,
      bool includeDevices,
      NodeScope visible,
      DateTime? after,
      Guid? afterId,
      int limit,
      CancellationToken ct) =>
      ContextPageAsync(
        closed: false, nodeId, includeDescendants, includeDevices, visible,
        since: null, after, afterId, limit, ct);

    /// <summary>The same page from the closed branch, within the closed window.</summary>
    public Task<List<DBAlarm>> ClosedContextPageAsync(
      Guid nodeId,
      bool includeDescendants,
      bool includeDevices,
      NodeScope visible,
      DateTime since,
      DateTime? after,
      Guid? afterId,
      int limit,
      CancellationToken ct) =>
      ContextPageAsync(
        closed: true, nodeId, includeDescendants, includeDevices, visible,
        since, after, afterId, limit, ct);

    private async Task<List<DBAlarm>> ContextPageAsync(
      bool closed,
      Guid nodeId,
      bool includeDescendants,
      bool includeDevices,
      NodeScope visible,
      DateTime? since,
      DateTime? after,
      Guid? afterId,
      int limit,
      CancellationToken ct)
    {
      if (!_db.Database.IsRelational())
        return await ContextPageInMemoryAsync(
          closed, nodeId, includeDescendants, includeDevices, visible,
          since, after, afterId, limit, ct);

      var scope = _scope.BuildScope(nodeId, includeDescendants, includeDevices);
      var parameters = scope.Parameters.ToList();

      var statusClause = closed
        ? "a.status = 'closed' AND a.closed_at IS NOT NULL AND a.closed_at >= @alarm_since"
        : "a.status <> 'closed'";
      if (closed)
        parameters.Add(new NpgsqlParameter("alarm_since", since!.Value));

      var rightsClause = visible.Kind switch
      {
        NodeScopeKind.Include => AddVisible(parameters, visible, "alarm_visible"),
        NodeScopeKind.Exclude => AddHidden(parameters, visible, "alarm_hidden"),
        _ => string.Empty,
      };

      var timeColumn = closed ? "a.closed_at" : "a.raised_at";
      var keysetClause = string.Empty;
      if (after is not null && afterId is not null)
      {
        keysetClause = $"AND ({timeColumn} < @alarm_after"
                       + $" OR ({timeColumn} = @alarm_after AND a.id < @alarm_after_id))";
        parameters.Add(new NpgsqlParameter("alarm_after", after.Value));
        parameters.Add(new NpgsqlParameter("alarm_after_id", afterId.Value));
      }
      parameters.Add(new NpgsqlParameter("alarm_limit", limit));

      var sql = $"""
        {scope.Cte}
        SELECT a.* FROM alarms a
         WHERE a.object_id IN (SELECT id FROM scope)
           AND {statusClause}
           {rightsClause}
           {keysetClause}
         ORDER BY {timeColumn} DESC, a.id DESC
         LIMIT @alarm_limit;
        """;

      return await _db.Alarms
        .FromSqlRaw(sql, parameters.Cast<object>().ToArray())
        .AsNoTracking()
        .ToListAsync(ct);
    }

    private async Task<List<DBAlarm>> ContextPageInMemoryAsync(
      bool closed,
      Guid nodeId,
      bool includeDescendants,
      bool includeDevices,
      NodeScope visible,
      DateTime? since,
      DateTime? after,
      Guid? afterId,
      int limit,
      CancellationToken ct)
    {
      var ids = await _scope.ResolveAsync(nodeId, includeDescendants, includeDevices, ct);
      if (visible.Kind == NodeScopeKind.Include)
        ids.IntersectWith(visible.Ids);
      else if (visible.Kind == NodeScopeKind.Exclude)
        ids.ExceptWith(visible.Ids);

      if (ids.Count == 0)
        return [];

      var query = _db.Alarms.AsNoTracking().Where(a => ids.Contains(a.object_id));

      if (closed)
      {
        query = query.Where(a => a.status == AlarmStatus.Closed
                                 && a.closed_at != null
                                 && a.closed_at >= since!.Value);
        if (after is not null && afterId is not null)
        {
          query = query.Where(a =>
            a.closed_at < after.Value
            || (a.closed_at == after.Value && a.id.CompareTo(afterId.Value) < 0));
        }
        return await query
          .OrderByDescending(a => a.closed_at)
          .ThenByDescending(a => a.id)
          .Take(limit)
          .ToListAsync(ct);
      }

      query = query.Where(a => a.status != AlarmStatus.Closed);
      if (after is not null && afterId is not null)
      {
        query = query.Where(a =>
          a.raised_at < after.Value
          || (a.raised_at == after.Value && a.id.CompareTo(afterId.Value) < 0));
      }
      return await query
        .OrderByDescending(a => a.raised_at)
        .ThenByDescending(a => a.id)
        .Take(limit)
        .ToListAsync(ct);
    }

    private static string AddVisible(
      List<NpgsqlParameter> parameters, NodeScope visible, string name)
    {
      parameters.Add(new NpgsqlParameter(name, visible.Ids.ToArray()));
      return $"AND a.object_id = ANY(@{name})";
    }

    private static string AddHidden(
      List<NpgsqlParameter> parameters, NodeScope visible, string name)
    {
      parameters.Add(new NpgsqlParameter(name, visible.Ids.ToArray()));
      return $"AND NOT (a.object_id = ANY(@{name}))";
    }

    /// <summary>The effective arming of the node an alarm stands on, for the ack gate.</summary>
    public async Task<bool> IsArmedAsync(Guid objectId, CancellationToken ct)
    {
      var arming = await _arming.ResolveAsync(Utils.ConvertGuidToObjectId(objectId), ct);
      return arming?.Armed ?? false;
    }

    // ── Transitions ──────────────────────────────────────────────────────────────────────────────

    public async Task<AlarmOutcome> RaiseAsync(RaiseAlarmSpec spec, CancellationToken ct)
    {
      // Resolved before the transaction opens: the cache reads VmsCfg over the network when it is
      // stale, and a network call must not happen while the map's advisory locks are held.
      // A fault has no definition: its severity comes from the adapter, and the call runs inside
      // the snapshot transaction where a network read must not happen.
      var definition = spec.Source is AlarmSource.Fault or AlarmSource.Fire
        ? null
        : await _definitions.FindAsync(spec.Source, ct);

      var begin = await BeginAsync(spec.ObjectId, ct);
      await using var tx = begin.Tx;
      if (!begin.Allowed)
      {
        await CommitAsync(tx, ct);
        return new AlarmOutcome(AlarmMove.NotFound, null);
      }

      // The operation key, for a raise that came from the event router: one delivery of one
      // action raises one alarm, even if an operator has closed that alarm since. The open-alarm
      // dedup below is about the condition; this is about the operation, and its window must not
      // end when the operator deals with the row — the router's repeat may arrive after that.
      // Retention is excluded: it reuses the episode's id for every renewal, which must still move
      // the projected end.
      if (spec.Source == AlarmSource.Subscription && spec.SourceEventId is not null)
      {
        var applied = await _db.Alarms
          .Where(a => a.object_id == spec.ObjectId
                      && a.dedup_key == spec.DedupKey
                      && a.source_event_id == spec.SourceEventId)
          .OrderByDescending(a => a.raised_at)
          .FirstOrDefaultAsync(ct);
        if (applied is not null)
        {
          await CommitAsync(tx, ct);
          return new AlarmOutcome(AlarmMove.Unchanged, applied);
        }
      }

      var existing = await LockOpenAsync(spec.ObjectId, spec.DedupKey, ct);
      if (existing is not null)
      {
        // A returned alarm comes back. A fault whose condition was cleared but whose status is
        // not returned is the same repair: the normal transition always sets returned, so this
        // keeps a stale row from hiding a live absence.
        var comesBack = existing.status == AlarmStatus.Returned
          || (existing.source == AlarmSource.Fault && !existing.condition_active);
        if (!comesBack)
        {
          // Still active or acknowledged: the condition never went away. A retention renewal may
          // move the projected end; nothing else about the alarm changes and no second event is
          // written.
          if (spec.ExpectedEndTs is not null && spec.ExpectedEndTs != existing.expected_end_ts)
          {
            existing.expected_end_ts = spec.ExpectedEndTs;
            await _db.SaveChangesAsync(ct);
          }

          await CommitAsync(tx, ct);
          return new AlarmOutcome(AlarmMove.Unchanged, existing);
        }

        // It came back. The row keeps its id and its history; a returned alarm that was never
        // closed becomes active again.
        existing.status = AlarmStatus.Active;
        existing.condition_active = true;
        existing.cleared_at = null;
        if (spec.ExpectedEndTs is not null)
          existing.expected_end_ts = spec.ExpectedEndTs;

        await _db.SaveChangesAsync(ct);
        if (existing.source is not (AlarmSource.Fault or AlarmSource.Fire))
          await SetAlarmStateAsync(existing.object_id, ct);
        if (spec.Source != AlarmSource.Retention)
          await WriteEventAsync(existing, RaisedEvent, existing.severity, spec.Trigger, ct,
            ("source_event_id", spec.SourceEventId?.ToString()));

        await CommitAsync(tx, ct);
        return new AlarmOutcome(AlarmMove.Applied, existing);
      }

      if (definition is null && spec.Source is not (AlarmSource.Fault or AlarmSource.Fire))
      {
        _logger.LogWarning(
          "Raising a {Source} alarm for {ObjectId} without a definition; using severity '{Severity}'",
          spec.Source, spec.ObjectId, AlarmSeverity.Warning);
      }

      var alarm = new DBAlarm
      {
        id = Guid.NewGuid(),
        object_id = spec.ObjectId,
        // The definition is the source's own: a raise cannot name another. A subscription-sourced
        // alarm also names the subscription that fired it — the router knows which one it was.
        definition_id = definition is null ? null : Guid.Parse(definition.Id),
        subscription_id = spec.SubscriptionId,
        source = spec.Source,
        dedup_key = spec.DedupKey,
        condition_active = true,
        status = AlarmStatus.Active,
        severity = spec.Severity
          ?? definition?.Severity
          ?? AlarmSeverity.Warning,
        raised_at = DateTime.UtcNow,
        expected_end_ts = spec.ExpectedEndTs,
        source_event_id = spec.SourceEventId,
      };

      _db.Alarms.Add(alarm);
      await _db.SaveChangesAsync(ct);

      if (spec.Source is not (AlarmSource.Fault or AlarmSource.Fire))
        await SetAlarmStateAsync(alarm.object_id, ct);

      // Retention keeps its legacy `alarm` event, which the journal has always shown; a second
      // alarm_raised next to it would be the same fact twice.
      if (spec.Source != AlarmSource.Retention)
        await WriteEventAsync(alarm, RaisedEvent, alarm.severity, spec.Trigger, ct,
          ("source_event_id", spec.SourceEventId?.ToString()));

      await CommitAsync(tx, ct);
      return new AlarmOutcome(AlarmMove.Applied, alarm);
    }

    /// <summary>
    /// The condition went away: an active alarm becomes <c>returned</c> (waiting for an operator)
    /// or, under auto_on_normal, <c>closed</c>; an acknowledged one closes.
    /// </summary>
    public async Task<AlarmOutcome> NormalAsync(
      Guid objectId, string dedupKey, CancellationToken ct)
    {
      // The whole (tiny) list is cached; reading it now keeps the network out of the transaction.
      var definitions = await _definitions.ListAsync(ct);

      var begin = await BeginAsync(objectId, ct);
      await using var tx = begin.Tx;
      if (!begin.Allowed)
      {
        await CommitAsync(tx, ct);
        return new AlarmOutcome(AlarmMove.NotFound, null);
      }

      var alarm = await LockOpenAsync(objectId, dedupKey, ct);
      if (alarm is null || !alarm.condition_active)
      {
        await CommitAsync(tx, ct);
        return alarm is null
          ? new AlarmOutcome(AlarmMove.Unchanged, null)
          : new AlarmOutcome(AlarmMove.Unchanged, alarm);
      }

      if (alarm.source == AlarmSource.Fault)
      {
        await CommitAsync(tx, ct);
        return new AlarmOutcome(
          AlarmMove.Refused, alarm, "a fault is normalized through NormalFaultAsync");
      }

      if (alarm.source == AlarmSource.Fire)
      {
        await CommitAsync(tx, ct);
        return new AlarmOutcome(
          AlarmMove.Refused, alarm, "a fire alarm is normalized through NormalFireAsync");
      }

      var now = DateTime.UtcNow;

      switch (alarm.status)
      {
        case AlarmStatus.Active:
          alarm.condition_active = false;
          alarm.cleared_at = now;

          var definition = alarm.definition_id is { } id
            ? definitions.FirstOrDefault(d =>
                string.Equals(d.Id, id.ToString(), StringComparison.Ordinal))
            : null;

          if (definition?.AckPolicy == AlarmAckPolicy.AutoOnNormal)
          {
            alarm.status = AlarmStatus.Closed;
            alarm.closed_at = now;
            alarm.close_reason = AlarmCloseReason.AutoReturnedToNormal;
            alarm.closed_by = SystemActor;
            await _db.SaveChangesAsync(ct);
            await WriteEventAsync(alarm, ClosedEvent, null, null, ct,
              ("close_reason", alarm.close_reason),
              ("close_comment", null));
          }
          else
          {
            alarm.status = AlarmStatus.Returned;
            await _db.SaveChangesAsync(ct);
            await WriteEventAsync(alarm, ReturnedEvent, null, null, ct);
          }
          break;

        case AlarmStatus.Acknowledged:
          // The operator dealt with it and the condition has now cleared as well.
          alarm.status = AlarmStatus.Closed;
          alarm.condition_active = false;
          alarm.cleared_at ??= now;
          alarm.closed_at = now;
          alarm.close_reason = AlarmCloseReason.ReturnedToNormal;
          alarm.closed_by = alarm.acknowledged_by ?? SystemActor;
          await _db.SaveChangesAsync(ct);
          await WriteEventAsync(alarm, ClosedEvent, null, null, ct,
            ("close_reason", alarm.close_reason),
            ("close_comment", null));
          break;

        default:
          await CommitAsync(tx, ct);
          return new AlarmOutcome(AlarmMove.Unchanged, alarm);
      }

      await SyncObjectAlarmStateAsync(alarm.object_id, ct);

      await CommitAsync(tx, ct);
      return new AlarmOutcome(AlarmMove.Applied, alarm);
    }

    /// <summary>
    /// The part reports again: the fault's condition is gone, but the alarm stays open. A fault is
    /// latched — an operator resets it — and it has no definition to read, so this transition takes
    /// the same transaction and locks as <see cref="NormalAsync"/> without the definitions load. It
    /// runs inside the snapshot transaction, where a network call must not happen.
    /// </summary>
    public async Task<AlarmOutcome> NormalFaultAsync(
      Guid objectId, string dedupKey, CancellationToken ct)
    {
      var begin = await BeginAsync(objectId, ct);
      await using var tx = begin.Tx;
      if (!begin.Allowed)
      {
        await CommitAsync(tx, ct);
        return new AlarmOutcome(AlarmMove.NotFound, null);
      }

      var alarm = await LockOpenAsync(objectId, dedupKey, ct);
      if (alarm is null)
      {
        await CommitAsync(tx, ct);
        return new AlarmOutcome(AlarmMove.Unchanged, null);
      }

      if (alarm.source != AlarmSource.Fault)
      {
        await CommitAsync(tx, ct);
        return new AlarmOutcome(AlarmMove.Refused, alarm, "this alarm is not a fault");
      }

      if (!alarm.condition_active)
      {
        await CommitAsync(tx, ct);
        return new AlarmOutcome(AlarmMove.Unchanged, alarm);
      }

      alarm.condition_active = false;
      alarm.cleared_at = DateTime.UtcNow;
      // Acknowledged or active, the row is not closed: a fault waits for an operator's reset.
      alarm.status = AlarmStatus.Returned;
      await _db.SaveChangesAsync(ct);
      await WriteEventAsync(alarm, ReturnedEvent, null, null, ct);

      await CommitAsync(tx, ct);
      return new AlarmOutcome(AlarmMove.Applied, alarm);
    }

    /// <summary>
    /// The panel reports quiet: the fire condition is gone, but the alarm is not closed. A fire
    /// alarm is latched by the panel; the operator closes the VMS record. It runs after the
    /// snapshot transaction, so it takes its own.
    /// </summary>
    public async Task<AlarmOutcome> NormalFireAsync(
      Guid objectId, string dedupKey, CancellationToken ct)
    {
      var begin = await BeginAsync(objectId, ct);
      await using var tx = begin.Tx;
      if (!begin.Allowed)
      {
        await CommitAsync(tx, ct);
        return new AlarmOutcome(AlarmMove.NotFound, null);
      }

      var alarm = await LockOpenAsync(objectId, dedupKey, ct);
      if (alarm is null)
      {
        await CommitAsync(tx, ct);
        return new AlarmOutcome(AlarmMove.Unchanged, null);
      }

      if (alarm.source != AlarmSource.Fire)
      {
        await CommitAsync(tx, ct);
        return new AlarmOutcome(AlarmMove.Refused, alarm, "this alarm is not a fire alarm");
      }

      if (!alarm.condition_active)
      {
        await CommitAsync(tx, ct);
        return new AlarmOutcome(AlarmMove.Unchanged, alarm);
      }

      alarm.condition_active = false;
      alarm.cleared_at = DateTime.UtcNow;
      // The panel may have reset its condition; VMS still waits for the operator to close it.
      alarm.status = AlarmStatus.Returned;
      await _db.SaveChangesAsync(ct);
      await WriteEventAsync(alarm, ReturnedEvent, null, null, ct);

      await CommitAsync(tx, ct);
      return new AlarmOutcome(AlarmMove.Applied, alarm);
    }

    public async Task<AlarmOutcome> AcknowledgeAsync(
      Guid alarmId, string actor, string? comment, CancellationToken ct)
    {
      // The arming is resolved before the row is locked: it comes from three other services, and
      // the plan calls this gate a UX check rather than a lock. The row is re-checked below, so a
      // condition that cleared in between simply takes the path it now deserves.
      var known = await _db.Alarms.AsNoTracking().FirstOrDefaultAsync(a => a.id == alarmId, ct);
      if (known is null)
        return new AlarmOutcome(AlarmMove.NotFound, null);
      var armed = known is { status: AlarmStatus.Active, condition_active: true }
        && known.source != AlarmSource.Fault
        && await IsArmedAsync(known.object_id, ct);

      var begin = await BeginAsync(known.object_id, ct);
      await using var tx = begin.Tx;
      if (!begin.Allowed)
      {
        await CommitAsync(tx, ct);
        return new AlarmOutcome(AlarmMove.NotFound, null);
      }

      var alarm = await LockAsync(alarmId, ct);
      if (alarm is null)
      {
        await CommitAsync(tx, ct);
        return new AlarmOutcome(AlarmMove.NotFound, null);
      }

      if (alarm.status == AlarmStatus.Closed)
      {
        await CommitAsync(tx, ct);
        return new AlarmOutcome(AlarmMove.Refused, alarm, "the alarm is closed");
      }

      if (alarm.status == AlarmStatus.Acknowledged)
      {
        await CommitAsync(tx, ct);
        return new AlarmOutcome(AlarmMove.Unchanged, alarm);
      }

      // A fault whose condition cleared waits for a reset, not for an acknowledgement: the
      // acknowledgement would close it and skip the operator's reset record.
      if (alarm.source == AlarmSource.Fault && alarm.status == AlarmStatus.Returned)
      {
        await CommitAsync(tx, ct);
        return new AlarmOutcome(
          AlarmMove.Refused, alarm, "the fault is reset, not acknowledged");
      }

      var now = DateTime.UtcNow;

      if (alarm.status == AlarmStatus.Active)
      {
        // A live condition on an armed node may be acknowledged — an acknowledgement is "I have
        // seen it", not "make it go away" — but the comment makes that a decision rather than a
        // reflex. Disarming, or a condition that already cleared, needs no such note.
        if (alarm.condition_active && armed && string.IsNullOrWhiteSpace(comment))
        {
          await CommitAsync(tx, ct);
          return new AlarmOutcome(
            AlarmMove.Refused, alarm,
            "the condition is active and the node is armed; a comment is required");
        }

        alarm.status = AlarmStatus.Acknowledged;
        alarm.acknowledged_at = now;
        alarm.acknowledged_by = actor;
        alarm.ack_comment = comment;
        await _db.SaveChangesAsync(ct);

        await WriteEventAsync(alarm, AcknowledgedEvent, null, null, ct,
          ("acknowledged_by", actor),
          ("comment", comment));

        await CommitAsync(tx, ct);
        return new AlarmOutcome(AlarmMove.Applied, alarm);
      }

      // Returned: the condition is already gone, so the acknowledgement finishes the alarm.
      alarm.status = AlarmStatus.Closed;
      alarm.acknowledged_at = now;
      alarm.acknowledged_by = actor;
      alarm.ack_comment = comment;
      alarm.closed_at = now;
      alarm.close_reason = AlarmCloseReason.AcknowledgedAfterNormal;
      alarm.closed_by = actor;
      await _db.SaveChangesAsync(ct);

      await WriteEventAsync(alarm, AcknowledgedEvent, null, null, ct,
        ("acknowledged_by", actor),
        ("comment", comment));
      await WriteEventAsync(alarm, ClosedEvent, null, null, ct,
        ("close_reason", alarm.close_reason),
        ("close_comment", null));

      await CommitAsync(tx, ct);
      return new AlarmOutcome(AlarmMove.Applied, alarm);
    }

    /// <summary>
    /// An operator closing an alarm whose condition is already gone — or one on a part the device
    /// no longer reports. Any other active condition may not be closed by hand: that would
    /// suppress an alarm that is still true. The reason says whether the alarm was real.
    /// </summary>
    public async Task<AlarmOutcome> CloseAsync(
      Guid alarmId, string actor, string reason, string? comment, CancellationToken ct)
    {
      var objectId = await _db.Alarms.AsNoTracking()
        .Where(a => a.id == alarmId)
        .Select(a => (Guid?)a.object_id)
        .FirstOrDefaultAsync(ct);
      if (objectId is null)
        return new AlarmOutcome(AlarmMove.NotFound, null);

      var begin = await BeginAsync(objectId.Value, ct);
      await using var tx = begin.Tx;
      if (!begin.Allowed)
      {
        await CommitAsync(tx, ct);
        return new AlarmOutcome(AlarmMove.NotFound, null);
      }

      var alarm = await LockAsync(alarmId, ct);
      if (alarm is null)
      {
        await CommitAsync(tx, ct);
        return new AlarmOutcome(AlarmMove.NotFound, null);
      }

      if (alarm.status == AlarmStatus.Closed)
      {
        await CommitAsync(tx, ct);
        return new AlarmOutcome(AlarmMove.Unchanged, alarm);
      }

      if (alarm.source == AlarmSource.Fault)
      {
        // A fault is reset, not closed: its condition is the part's absence, so it may be reset
        // only once the part reports again, and the comment records who decided it was over.
        if (alarm.condition_active)
        {
          await CommitAsync(tx, ct);
          return new AlarmOutcome(
            AlarmMove.Refused, alarm, "the fault is still present; it cannot be reset");
        }

        if (string.IsNullOrWhiteSpace(comment))
        {
          await CommitAsync(tx, ct);
          return new AlarmOutcome(
            AlarmMove.Refused, alarm, "a comment is required to reset a fault");
        }

        alarm.status = AlarmStatus.Closed;
        alarm.closed_at = DateTime.UtcNow;
        alarm.close_reason = AlarmCloseReason.Reset;
        alarm.close_comment = comment;
        alarm.closed_by = actor;
        await _db.SaveChangesAsync(ct);

        // A fault never wrote ALARM: there is no state to sync.
        await WriteEventAsync(alarm, ClosedEvent, null, null, ct,
          ("close_reason", alarm.close_reason),
          ("close_comment", comment));

        await CommitAsync(tx, ct);
        return new AlarmOutcome(AlarmMove.Applied, alarm);
      }

      if (alarm.condition_active)
      {
        // A part that vanished from its device's manifest cannot clear its condition by itself;
        // an operator resolves that fault by hand. The comment is the record of what they decided.
        if (!await IsPartAbsentAsync(alarm.object_id, ct))
        {
          await CommitAsync(tx, ct);
          return new AlarmOutcome(
            AlarmMove.Refused, alarm, "the condition is active; it cannot be closed by hand");
        }

        if (string.IsNullOrWhiteSpace(comment))
        {
          await CommitAsync(tx, ct);
          return new AlarmOutcome(
            AlarmMove.Refused, alarm,
            "the device no longer reports this part; a comment is required to close its alarm");
        }

        alarm.condition_active = false;
        alarm.cleared_at ??= DateTime.UtcNow;
      }

      alarm.status = AlarmStatus.Closed;
      alarm.closed_at = DateTime.UtcNow;
      alarm.close_reason = reason;
      alarm.close_comment = comment;
      alarm.closed_by = actor;
      await _db.SaveChangesAsync(ct);

      // A returned alarm already lost ALARM when its condition cleared; one closed on an absent
      // part still holds it, and that is the transition this call removes. Idempotent either way.
      // A fire alarm never wrote ALARM, so it has no state to sync.
      if (alarm.source != AlarmSource.Fire)
        await SyncObjectAlarmStateAsync(alarm.object_id, ct);

      await WriteEventAsync(alarm, ClosedEvent, null, null, ct,
        ("close_reason", alarm.close_reason),
        ("close_comment", comment));

      await CommitAsync(tx, ct);
      return new AlarmOutcome(AlarmMove.Applied, alarm);
    }

    // ── Internals ────────────────────────────────────────────────────────────────────────────────

    // The map's locks are taken even when the caller already opened the transaction: an outer
    // transaction does not imply an outer lock. Everything below may take them again — an advisory
    // lock is re-entrant inside its transaction — but nothing takes them in reverse.
    private sealed record AlarmTransaction(IDbContextTransaction? Tx, bool Allowed);

    private async Task<AlarmTransaction> BeginAsync(Guid objectId, CancellationToken ct)
    {
      IDbContextTransaction? tx = null;
      if (_db.Database.IsRelational() && _db.Database.CurrentTransaction is null)
        tx = await _db.Database.BeginTransactionAsync(ct);

      // The device lock is the first of the map's order. A device in the trash has no live node,
      // so a late transition is dropped before it takes the state and alarm locks or writes rows.
      var allowed = await _history.AllowAsync(objectId, ct);
      if (allowed)
        await MapLocks.AcquireAllAsync(_db, ct);
      return new AlarmTransaction(tx, allowed);
    }

    private static Task CommitAsync(IDbContextTransaction? tx, CancellationToken ct) =>
      tx is null ? Task.CompletedTask : tx.CommitAsync(ct);

    private async Task<DBAlarm?> LockAsync(Guid id, CancellationToken ct)
    {
      if (!_db.Database.IsRelational())
        return await _db.Alarms.FirstOrDefaultAsync(a => a.id == id, ct);

      return await _db.Alarms
        .FromSqlInterpolated($"SELECT * FROM alarms WHERE id = {id} FOR UPDATE")
        .FirstOrDefaultAsync(ct);
    }

    private async Task<DBAlarm?> LockOpenAsync(Guid objectId, string dedupKey, CancellationToken ct)
    {
      if (!_db.Database.IsRelational())
        return await _db.Alarms.FirstOrDefaultAsync(
          a => a.object_id == objectId
               && a.dedup_key == dedupKey
               && a.status != AlarmStatus.Closed, ct);

      return await _db.Alarms
        .FromSqlInterpolated($"""
          SELECT * FROM alarms
          WHERE object_id = {objectId} AND dedup_key = {dedupKey} AND status <> 'closed'
          FOR UPDATE
          """)
        .FirstOrDefaultAsync(ct);
    }

    private async Task SetAlarmStateAsync(Guid objectId, CancellationToken ct) =>
      await _states.ChangeAsync(
        Utils.ConvertGuidToObjectId(objectId),
        add: [CameraStateWriter.Alarm],
        remove: [CameraStateWriter.Norm],
        ct);

    /// <summary>
    /// Takes <c>ALARM</c> off the node when nothing is alarming it any more. A camera goes back to
    /// NORM; a part keeps its sensor state and only loses ALARM. A fault is not a condition alarm:
    /// it never wrote ALARM, so it neither keeps it nor takes it away.
    /// </summary>
    private async Task SyncObjectAlarmStateAsync(Guid objectId, CancellationToken ct)
    {
      await _db.SaveChangesAsync(ct);

      var stillAlarming = await _db.Alarms.AsNoTracking()
        .AnyAsync(a => a.object_id == objectId
                       && a.source != AlarmSource.Fault
                       && a.source != AlarmSource.Fire
                       && a.status != AlarmStatus.Closed
                       && a.condition_active, ct);
      if (stillAlarming)
        return;

      var isCamera = await _db.DeviceNodes.AsNoTracking()
        .AnyAsync(n => n.object_id == objectId
                       && n.part_kind == DeviceObjectId.DevicePart, ct);

      await _states.ChangeAsync(
        Utils.ConvertGuidToObjectId(objectId),
        add: isCamera ? [CameraStateWriter.Norm] : [],
        remove: [CameraStateWriter.Alarm],
        ct);
    }

    private async Task<string?> CameraIdAsync(Guid objectId, CancellationToken ct) =>
      await _db.DeviceNodes.AsNoTracking()
        .Where(n => n.object_id == objectId)
        .Select(n => n.source_id)
        .FirstOrDefaultAsync(ct);

    /// <summary>
    /// Whether the alarm stands on a part its device no longer reports. A camera that answered is
    /// present, so only a part row can be absent; a node that is not a device at all is not.
    /// </summary>
    private async Task<bool> IsPartAbsentAsync(Guid objectId, CancellationToken ct)
    {
      var node = await _db.DeviceNodes.AsNoTracking()
        .Where(n => n.object_id == objectId)
        .Select(n => new { n.part_kind, n.present })
        .FirstOrDefaultAsync(ct);

      return node is not null
        && !string.Equals(node.part_kind, DeviceObjectId.DevicePart, StringComparison.Ordinal)
        && !node.present;
    }

    private async Task WriteEventAsync(
      DBAlarm alarm,
      string eventName,
      string? param0,
      string? param1,
      CancellationToken ct,
      params (string Name, string? Value)[] props)
    {
      var cameraId = await CameraIdAsync(alarm.object_id, ct);

      var extra = new List<ObjExtraPropertyDTO>
      {
        Text("alarm_id", alarm.id.ToString()),
      };
      if (cameraId is not null)
        extra.Add(Text("camera_id", cameraId));

      foreach (var (name, value) in props)
        extra.Add(Text(name, value));

      await _events.WriteAsync([
        new EventDTO
        {
          id = Guid.NewGuid().ToString(),
          object_id = Utils.ConvertGuidToObjectId(alarm.object_id),
          event_name = eventName,
          event_priority = 0,
          timestamp = DateTime.UtcNow,
          param0 = param0,
          param1 = param1,
          extra_props = extra,
        }
      ], ct);
    }

    private static ObjExtraPropertyDTO Text(string name, string? value) => new()
    {
      prop_name = name,
      str_val = value ?? string.Empty,
    };
  }
}
