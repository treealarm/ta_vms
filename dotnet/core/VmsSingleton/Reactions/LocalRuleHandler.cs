using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using Vms.Fs;
using VmsJournal;
using VmsSingleton.EventRouting;

namespace VmsSingleton.Reactions;

/// <summary>
/// The Node's local rule handler (plan 47e §3.2): evaluates the compiled local reactions on the
/// facts accepted into the reactions journal, keeps local sensor/fire alarm conditions with their
/// start/end history and outbox rows (even without an assigned camera), re-evaluates active
/// contacts when effective arming changes, and executes the scheduled retain_recording actions
/// against the Node's own VmsFs. Every action is persisted under
/// <c>(trigger_id, subscription_id, revision, action_position, target)</c> before the call.
/// </summary>
public sealed class LocalRuleHandler : BackgroundService
{
  private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(1);
  private const int BatchSize = 100;

  private readonly LocalRuleStore _store;
  private readonly INodeArmingStateSource _arming;
  private readonly ILocalRuleContextProvider _context;
  private readonly ILocalRetainExecutor _retain;
  private readonly IReactionsSourceContextProvider _sourceContext;
  private readonly ILogger<LocalRuleHandler> _logger;
  private readonly TimeProvider _time;
  private readonly SemaphoreSlim _gate = new(1, 1);
  private readonly ConcurrentQueue<ReconcileTicket> _reconcile = new();
  private bool _initialReconciled;
  private ulong _reconciledRevision;

  private sealed record ReconcileTicket(
    string ObjectId, string SourceKind, string SourceId, string PartKind, string PartToken,
    DateTime At, bool Armed);

  public LocalRuleHandler(
    LocalRuleStore store,
    INodeArmingStateSource arming,
    ILocalRuleContextProvider context,
    ILocalRetainExecutor retain,
    IReactionsSourceContextProvider sourceContext,
    ILogger<LocalRuleHandler> logger,
    TimeProvider? time = null)
  {
    _store = store ?? throw new ArgumentNullException(nameof(store));
    _arming = arming ?? throw new ArgumentNullException(nameof(arming));
    _context = context ?? throw new ArgumentNullException(nameof(context));
    _retain = retain ?? throw new ArgumentNullException(nameof(retain));
    _sourceContext = sourceContext ?? throw new ArgumentNullException(nameof(sourceContext));
    _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    _time = time ?? TimeProvider.System;
    _arming.BoundariesApplied += OnBoundariesApplied;
  }

  private void OnBoundariesApplied(IReadOnlyList<NodeArmingAppliedBoundary> boundaries)
  {
    foreach (var boundary in boundaries)
    {
      if (!string.Equals(boundary.PartKind, "digital_input", StringComparison.Ordinal))
        continue;
      _reconcile.Enqueue(new ReconcileTicket(
        boundary.ObjectId, boundary.SourceKind, boundary.SourceId, boundary.PartKind,
        boundary.PartToken, Utc(boundary.At), boundary.Armed));
    }
  }

  protected override async Task ExecuteAsync(CancellationToken stoppingToken)
  {
    while (!stoppingToken.IsCancellationRequested)
    {
      try
      {
        await ProcessOnceAsync(stoppingToken);
      }
      catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
      {
        return;
      }
      catch (Exception ex)
      {
        _logger.LogError(ex, "Local rule handler tick failed");
      }

      try
      {
        await Task.Delay(PollInterval, _time, stoppingToken);
      }
      catch (OperationCanceledException)
      {
        return;
      }
    }
  }

  /// <summary>One bounded pass: reconcile changed arming, evaluate pending jobs, run pending actions.</summary>
  public async Task ProcessOnceAsync(CancellationToken ct)
  {
    await _gate.WaitAsync(ct);
    try
    {
      var jobs = await _store.GetPendingConditionJobsAsync(BatchSize, ct);
      var needReconcile = !_initialReconciled
        || _arming.Revision != _reconciledRevision
        || !_reconcile.IsEmpty;
      if (jobs.Count > 0 || needReconcile)
      {
        ReactionsSourceContext? source = null;
        try
        {
          source = await _sourceContext.GetAsync(ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
          throw;
        }
        catch (Exception ex)
        {
          _logger.LogWarning(ex, "Reading the link source context for local reactions failed");
        }

        LocalRuleContext? context = null;
        try
        {
          context = await _context.GetAsync(ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
          throw;
        }
        catch (Exception ex)
        {
          _logger.LogWarning(ex, "Reading the local rule context failed; evaluations stay pending");
        }

        var states = await _arming.GetStatesAsync(ct);
        if (context is not null)
        {
          await ReconcileArmingAsync(context, states, source, ct);

          foreach (var job in jobs)
          {
            ct.ThrowIfCancellationRequested();
            try
            {
              await ProcessJobAsync(job, context, states, source, ct);
              await _store.CompleteConditionJobAsync(job.JobId, null, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
              throw;
            }
            catch (Exception ex)
            {
              _logger.LogWarning(ex,
                "Evaluating reaction job {JobId} for fact '{DeliveryKey}' failed",
                job.JobId, job.DeliveryKey);
              await _store.CompleteConditionJobAsync(job.JobId, ex.Message, ct);
            }
          }
        }
      }

      await ExecutePendingActionsAsync(ct);
    }
    finally
    {
      _gate.Release();
    }
  }

  private async Task ReconcileArmingAsync(
    LocalRuleContext context,
    IReadOnlyDictionary<string, NodeArmingState> states,
    ReactionsSourceContext? source,
    CancellationToken ct)
  {
    var revision = _arming.Revision;
    var planChanged = revision != _reconciledRevision;
    if (states.Count == 0)
      return;

    if (!_initialReconciled || planChanged)
    {
      var stored = await _store.GetStoredInputConditionsAsync(ct);
      var byIdentity = states.Values
        .GroupBy(s => LocalMapPart.Identity(s.SourceKind, s.SourceId, s.PartKind, s.PartToken),
          StringComparer.Ordinal)
        .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
      var now = _time.GetUtcNow().UtcDateTime;
      foreach (var condition in stored)
      {
        var identity = LocalMapPart.Identity(
          condition.SourceKind, condition.SourceId, condition.PartKind, condition.PartToken);
        if (!byIdentity.TryGetValue(identity, out var state))
          continue;
        var contact = condition.PolarityKnown ? condition.Contact : null;
        var cause = $"plan:{revision}:{identity}:{contact}:{state.Armed}";
        await ReconcileSensorAsync(
          condition.SourceKind, condition.SourceId, condition.PartKind, condition.PartToken,
          contact, context.ObjectIdFor(
            condition.SourceKind, condition.SourceId, condition.PartKind, condition.PartToken),
          condition.SourceKind == "camera" ? condition.SourceId : string.Empty,
          state, now, cause, source, ct);
      }
      _initialReconciled = true;
      _reconciledRevision = revision;
    }

    if (_reconcile.Count == 0)
      return;

    var storedConditions = (await _store.GetStoredInputConditionsAsync(ct))
      .GroupBy(c => LocalMapPart.Identity(c.SourceKind, c.SourceId, c.PartKind, c.PartToken),
        StringComparer.Ordinal)
      .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
    var statesByIdentity = states.Values
      .GroupBy(s => LocalMapPart.Identity(s.SourceKind, s.SourceId, s.PartKind, s.PartToken),
        StringComparer.Ordinal)
      .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);

    while (_reconcile.TryDequeue(out var ticket))
    {
      var identity = LocalMapPart.Identity(
        ticket.SourceKind, ticket.SourceId, ticket.PartKind, ticket.PartToken);
      if (!storedConditions.TryGetValue(identity, out var condition))
        continue;
      var contextObjectId = context.ObjectIdFor(
        ticket.SourceKind, ticket.SourceId, ticket.PartKind, ticket.PartToken);
      var state = states.GetValueOrDefault(ticket.ObjectId)
        ?? states.GetValueOrDefault(contextObjectId)
        ?? statesByIdentity.GetValueOrDefault(identity);
      if (state is null)
        continue;
      var contact = condition.PolarityKnown ? condition.Contact : null;
      var cause = $"arm:{ticket.ObjectId}:{ticket.At:O}:{ticket.Armed}";
      await ReconcileSensorAsync(
        ticket.SourceKind, ticket.SourceId, ticket.PartKind, ticket.PartToken, contact,
        contextObjectId,
        string.Equals(ticket.SourceKind, "camera", StringComparison.Ordinal)
          ? ticket.SourceId : string.Empty,
        state, ticket.At, cause, source, ct);
    }
    _reconciledRevision = revision;
  }

  private async Task ReconcileSensorAsync(
    string sourceKind, string sourceId, string partKind, string partToken, string? contact,
    string objectId, string cameraId, NodeArmingState state, DateTime occurredAt, string causeKey,
    ReactionsSourceContext? source, CancellationToken ct)
  {
    var identity = LocalMapPart.Identity(sourceKind, sourceId, partKind, partToken);
    var alarmKey = $"sensor:{identity}";
    var alarm = await _store.GetAlarmAsync(alarmKey, ct);
    var open = alarm is { Active: true } ? OpenSensorAlarm.Active : OpenSensorAlarm.None;
    var move = SensorConditionRule.Decide(
      contact, state.AlarmEnabled, state.TriggerOn, state.Armed, open);
    if (move == SensorAlarmMove.None)
      return;

    await _store.RecordAlarmChangeAsync(new AlarmChange(
      alarmKey, sourceKind, sourceId, partKind, partToken, objectId, cameraId,
      "sensor", move == SensorAlarmMove.Raise, occurredAt, causeKey, contact, null),
      source, ct);
  }

  private async Task ProcessJobAsync(
    ConditionTransitionJob job,
    LocalRuleContext context,
    IReadOnlyDictionary<string, NodeArmingState> states,
    ReactionsSourceContext? source,
    CancellationToken ct)
  {
    var identity = LocalMapPart.Identity(job.SourceKind, job.SourceId, job.PartKind, job.PartToken);
    var objectId = context.ObjectIdFor(job.SourceKind, job.SourceId, job.PartKind, job.PartToken);
    var occurredAt = Utc(job.ObservedAt ?? _time.GetUtcNow().UtcDateTime);
    var cameraId = job.CameraId;
    var state = states.GetValueOrDefault(objectId)
      ?? states.Values.FirstOrDefault(s =>
        string.Equals(LocalMapPart.Identity(s.SourceKind, s.SourceId, s.PartKind, s.PartToken),
          identity, StringComparison.Ordinal));

    if (string.Equals(job.PartKind, "digital_input", StringComparison.Ordinal) && state is not null)
    {
      var contact = job.PolarityKnown ? job.Contact : null;
      await ReconcileSensorAsync(
        job.SourceKind, job.SourceId, job.PartKind, job.PartToken, contact, objectId,
        string.Equals(job.SourceKind, "camera", StringComparison.Ordinal)
          ? job.SourceId
          : cameraId,
        state, occurredAt, job.DeliveryKey, source, ct);
    }

    if (string.Equals(job.SourceKind, "fire_panel", StringComparison.Ordinal) &&
        string.Equals(job.PartKind, "zone", StringComparison.Ordinal) &&
        FirePanelRule.Observes(job.State))
    {
      var alarmKey = $"fire:{identity}";
      var alarm = await _store.GetAlarmAsync(alarmKey, ct);
      var desired = FirePanelRule.ForState(job.State);
      if (desired is null)
      {
        if (alarm is { Active: true })
        {
          await _store.RecordAlarmChangeAsync(new AlarmChange(
            alarmKey, job.SourceKind, job.SourceId, job.PartKind, job.PartToken, objectId,
            string.Empty, alarm.AlarmKind, false, occurredAt, job.DeliveryKey, null, job.State),
            source, ct);
        }
      }
      else if (alarm is not { Active: true } || !string.Equals(alarm.AlarmKind, desired.Kind, StringComparison.Ordinal))
      {
        if (alarm is { Active: true })
        {
          await _store.RecordAlarmChangeAsync(new AlarmChange(
            alarmKey, job.SourceKind, job.SourceId, job.PartKind, job.PartToken, objectId,
            string.Empty, alarm.AlarmKind, false, occurredAt, job.DeliveryKey + ":replace",
            null, job.State), source, ct);
        }
        await _store.RecordAlarmChangeAsync(new AlarmChange(
          alarmKey, job.SourceKind, job.SourceId, job.PartKind, job.PartToken, objectId,
          string.Empty, desired.Kind, true, occurredAt, job.DeliveryKey, null, job.State),
          source, ct);
      }
    }

    var facts = BuildEventFacts(job, context, objectId, occurredAt);
    if (facts is null)
      return;

    foreach (var reaction in context.Reactions)
    {
      if (!string.Equals(reaction.EventName, facts.EventName, StringComparison.Ordinal))
        continue;
      var snapshot = ToSnapshot(reaction);
      if (!SubscriptionMatcher.Matches(snapshot, facts, state?.Armed))
        continue;

      var inserts = new List<LocalActionInsert>();
      foreach (var action in snapshot.Actions)
      {
        foreach (var target in RetainActionRule.Plan(snapshot, facts, action))
        {
          inserts.Add(new LocalActionInsert(
            TriggerId: facts.Id,
            SubscriptionId: reaction.SubscriptionId,
            Revision: reaction.Version,
            ActionPosition: action.Position,
            Target: target.CameraId,
            DeliveryKey: target.Command.DeliveryKey,
            CausationId: job.DeliveryKey,
            EventId: target.Command.EventId,
            CameraId: target.CameraId,
            TimeoutSeconds: target.Command.TimeoutSeconds,
            RaiseAlarm: target.Command.RaiseAlarm,
            AlarmStartTs: Utc(target.Command.AlarmStartTs),
            Scope: LocalReactionScopes.Local,
            Outbox: new ReactionFactSnapshot(
              Kind: "reaction.action",
              DeliveryKey: target.Command.DeliveryKey,
              SourceKind: job.SourceKind,
              SourceId: job.SourceId,
              PartKind: job.PartKind,
              PartToken: job.PartToken,
              Contact: job.Contact,
              Active: null,
              Transition: "action",
              OccurredAt: facts.OccurredAt,
              ParametersJson: "{}",
              Scope: LocalReactionScopes.Local,
              SubscriptionId: reaction.SubscriptionId,
              RuleVersion: reaction.Version,
              State: "scheduled",
              ObjectId: facts.ObjectId,
              CameraId: target.CameraId)));
        }
      }
      if (inserts.Count == 0)
        continue;
      await _store.InsertLocalActionsAsync(
        reaction.SubscriptionId, reaction.CooldownMs, facts.ObjectId, inserts, source, ct);
    }
  }

  private async Task ExecutePendingActionsAsync(CancellationToken ct)
  {
    var actions = await _store.GetPendingActionsAsync(BatchSize, ct);
    foreach (var action in actions)
    {
      ct.ThrowIfCancellationRequested();
      var request = new RetainEventRequest
      {
        EventId = action.EventId,
        CameraId = action.CameraId,
        AlarmStartTs = Google.Protobuf.WellKnownTypes.Timestamp.FromDateTime(
          DateTime.SpecifyKind(action.AlarmStartTs, DateTimeKind.Utc)),
        TimeoutSeconds = (uint)action.TimeoutSeconds,
        RaiseAlarm = action.RaiseAlarm,
        DeliveryKey = action.DeliveryKey,
      };
      try
      {
        await _retain.RetainEventAsync(action.CameraId, request, ct);
        await _store.CompleteActionAsync(action, true, string.Empty, ct);
      }
      catch (OperationCanceledException) when (ct.IsCancellationRequested)
      {
        throw;
      }
      catch (Exception ex)
      {
        _logger.LogWarning(ex,
          "Local retain_recording action '{DeliveryKey}' for camera '{CameraId}' failed",
          action.DeliveryKey, action.CameraId);
        await _store.CompleteActionAsync(action, false, ex.Message, ct);
      }
    }
  }

  private static SubscriptionSnapshot ToSnapshot(LocalReaction reaction) => new(
    Id: reaction.SubscriptionId,
    Name: reaction.Name,
    EventName: reaction.EventName,
    Selector: new EventSelector(
      reaction.Selector.ObjectIds,
      reaction.Selector.CameraIds,
      reaction.Selector.Kinds,
      reaction.Selector.Tokens,
      reaction.Selector.Props,
      reaction.Selector.MinConfidence),
    ArmedCondition: reaction.ArmedCondition,
    CooldownMs: reaction.CooldownMs,
    Version: reaction.Version,
    Actions: reaction.Actions
      .OrderBy(a => a.Position)
      .Select(a => new ActionSpec(a.Position, a.Kind, a.Parameters))
      .ToList(),
    Scope: reaction.Scope);

  private static EventFacts? BuildEventFacts(
    ConditionTransitionJob job, LocalRuleContext context, string objectId, DateTime occurredAt)
  {
    var id = ReactionsStore.FactUuid(job.DeliveryKey).ToString("D");
    var props = new Dictionary<string, string>(StringComparer.Ordinal)
    {
      ["source_kind"] = job.SourceKind,
      ["source_id"] = job.SourceId,
      ["part_kind"] = job.PartKind,
      ["token"] = job.PartToken,
    };

    if (string.Equals(job.PartKind, "digital_input", StringComparison.Ordinal))
    {
      if (!job.PolarityKnown || job.Contact is not (SensorContacts.Open or SensorContacts.Closed))
        return null;
      props["camera_id"] = job.CameraId.Length > 0 ? job.CameraId : job.SourceId;
      props["polarity_known"] = "true";
      props["contact"] = job.Contact;
      props["observed_at"] = occurredAt.ToString("O", CultureInfo.InvariantCulture);
      return new EventFacts(
        id, objectId, LocalReactionEvents.Sensor, job.Contact, string.Empty, props, occurredAt);
    }

    if (string.Equals(job.SourceKind, "fire_panel", StringComparison.Ordinal) &&
        string.Equals(job.PartKind, "zone", StringComparison.Ordinal) &&
        !string.IsNullOrEmpty(job.State))
    {
      props["state"] = job.State;
      return new EventFacts(
        id, objectId, LocalReactionEvents.DeviceState, job.State, string.Empty, props, occurredAt);
    }

    return null;
  }

  private static DateTime Utc(DateTime value) => value.Kind switch
  {
    DateTimeKind.Utc => value,
    DateTimeKind.Local => value.ToUniversalTime(),
    _ => DateTime.SpecifyKind(value, DateTimeKind.Utc),
  };
}
