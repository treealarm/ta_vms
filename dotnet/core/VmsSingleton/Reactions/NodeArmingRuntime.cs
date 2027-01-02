using Dapr.Messaging.PublishSubscribe;
using Grpc.Core;
using Vms.Cfg;

namespace VmsSingleton.Reactions;

/// <summary>One subject's current effective arming as the applied plan knows it.</summary>
public sealed record NodeArmingState(
  string ObjectId,
  string SourceKind,
  string SourceId,
  string PartKind,
  string PartToken,
  bool Armed,
  string Mode,
  string Source,
  string SourceObjectId,
  bool Bypassed,
  DateTime? BypassUntil,
  DateTime? LastExecutedBoundary,
  bool AlarmEnabled,
  string? TriggerOn);

/// <summary>One boundary reported as actually executed by the local VmsCfg.</summary>
public sealed record NodeArmingAppliedBoundary(
  string ObjectId,
  string SourceKind,
  string SourceId,
  string PartKind,
  string PartToken,
  DateTime At,
  bool Armed,
  string Mode,
  string Source,
  string SourceObjectId,
  bool Bypassed);

/// <summary>
/// Runs the Node's executable arming plan (plan 47e §2). The map computed the initial effective
/// arming and every bypass deadline; this runtime asks the local VmsCfg for the current plan,
/// drives due boundaries through it on a timer and before any fact is accepted, and keeps the
/// in-memory effective state the local rule handler evaluates. A new plan revision replaces the
/// previous transition set; the executed watermark lives in ta_cfg and survives restarts, so a
/// clock rollback never restores an expired exclusion.
/// </summary>
public interface INodeArmingStateSource
{
  ulong Revision { get; }
  Task<IReadOnlyDictionary<string, NodeArmingState>> GetStatesAsync(CancellationToken ct);
  event Action<IReadOnlyList<NodeArmingAppliedBoundary>>? BoundariesApplied;
}

public sealed class NodeArmingRuntime : BackgroundService, INodeArmingStateSource
{
  public const string PlanChangedTopic = "node-arming-plan-changed";

  private static readonly TimeSpan MaxSleep = TimeSpan.FromSeconds(60);
  private static readonly TimeSpan MinSleep = TimeSpan.FromSeconds(1);
  private const int MaxReloadsPerPass = 4;

  private readonly CfgService.CfgServiceClient _cfg;
  private readonly ILogger<NodeArmingRuntime> _logger;
  private readonly TimeProvider _time;
  private readonly SemaphoreSlim _gate = new(1, 1);
  private readonly SemaphoreSlim _wake = new(0, 1);

  private ulong _revision;
  private bool _loaded;
  private bool _dirty = true;
  private Dictionary<string, NodeArmingState> _subjects = new(StringComparer.Ordinal);
  private List<PendingTransition> _pending = [];
  private DateTime? _lastWallUtc;
  private long? _lastMonotonic;

  private sealed record PendingTransition(string ObjectId, DateTime At);

  public NodeArmingRuntime(
    CfgService.CfgServiceClient cfg,
    ILogger<NodeArmingRuntime> logger,
    TimeProvider? time = null)
  {
    _cfg = cfg ?? throw new ArgumentNullException(nameof(cfg));
    _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    _time = time ?? TimeProvider.System;
  }

  public ulong Revision => _revision;

  /// <summary>Raised after boundaries were applied, so local rules can re-evaluate active contacts.</summary>
  public event Action<IReadOnlyList<NodeArmingAppliedBoundary>>? BoundariesApplied;

  /// <summary>A newer plan revision was announced; reload before the next evaluation.</summary>
  public void NotifyPlanChanged()
  {
    Volatile.Write(ref _dirty, true);
    Wake();
  }

  private void Wake()
  {
    try { _wake.Release(); }
    catch (SemaphoreFullException) { }
  }

  /// <summary>
  /// Loads the current plan if needed, executes every boundary already due and returns the
  /// boundaries that just changed effective arming. Called before a fact is accepted and from the
  /// timer; concurrent callers are serialized so one boundary produces one execution.
  /// </summary>
  public async Task<IReadOnlyList<NodeArmingAppliedBoundary>> EnsureDueAsync(CancellationToken ct)
  {
    await _gate.WaitAsync(ct);
    IReadOnlyList<NodeArmingAppliedBoundary> applied;
    try
    {
      applied = await EnsureDueLockedAsync(ct);
    }
    finally
    {
      _gate.Release();
    }
    if (applied.Count > 0)
      BoundariesApplied?.Invoke(applied);
    return applied;
  }

  /// <summary>The current effective state of every subject after due boundaries are applied.</summary>
  public async Task<IReadOnlyDictionary<string, NodeArmingState>> GetStatesAsync(CancellationToken ct)
  {
    await EnsureDueAsync(ct);
    await _gate.WaitAsync(ct);
    try
    {
      return new Dictionary<string, NodeArmingState>(_subjects, StringComparer.Ordinal);
    }
    finally
    {
      _gate.Release();
    }
  }

  public async Task<NodeArmingState?> GetStateAsync(string objectId, CancellationToken ct)
  {
    await EnsureDueAsync(ct);
    await _gate.WaitAsync(ct);
    try
    {
      return _subjects.TryGetValue(objectId, out var state) ? state : null;
    }
    finally
    {
      _gate.Release();
    }
  }

  private async Task<IReadOnlyList<NodeArmingAppliedBoundary>> EnsureDueLockedAsync(CancellationToken ct)
  {
    var applied = new List<NodeArmingAppliedBoundary>();
    for (var attempt = 0; attempt < MaxReloadsPerPass; attempt++)
    {
      var now = _time.GetUtcNow().UtcDateTime;
      ObserveClock(now);

      if (!_loaded || Volatile.Read(ref _dirty))
        await ReloadLockedAsync(now, ct);

      var due = _pending.Where(t => t.At <= now).OrderBy(t => t.At).ToList();
      if (due.Count == 0)
        return applied;

      ApplyDueNodeArmingBoundariesResponse response;
      try
      {
        response = await _cfg.ApplyDueNodeArmingBoundariesAsync(
          new ApplyDueNodeArmingBoundariesRequest { PlanRevision = _revision },
          deadline: DateTime.UtcNow.AddSeconds(10), cancellationToken: ct);
      }
      catch (RpcException ex) when (ex.StatusCode == StatusCode.FailedPrecondition)
      {
        // The local VmsCfg has no plan service (a Site or an older Node): nothing to drive.
        _logger.LogWarning(ex,
          "Local VmsCfg refused to apply the arming plan; boundaries stay pending");
        return applied;
      }

      if (!response.Applied)
      {
        // A newer plan replaced the one this runtime holds: reload it and re-evaluate against
        // the new transition set rather than driving stale boundaries.
        _logger.LogInformation(
          "Arming plan revision {Revision} is no longer current; reloading", _revision);
        Volatile.Write(ref _dirty, true);
        continue;
      }

      foreach (var boundary in response.Boundaries)
      {
        var at = boundary.At.ToDateTime();
        applied.Add(new NodeArmingAppliedBoundary(
          boundary.ObjectId, boundary.SourceKind, boundary.SourceId, boundary.PartKind,
          boundary.PartToken, Utc(at), boundary.Armed, boundary.Mode, boundary.Source,
          boundary.SourceObjectId, boundary.Bypassed));
        ApplyToState(boundary);
      }
      _pending = _pending.Where(t => t.At > now).ToList();
      if (applied.Count > 0)
      {
        _logger.LogInformation(
          "Applied {Count} arming boundary(ies) for plan revision {Revision}",
          applied.Count, _revision);
      }
      return applied;
    }
    return applied;
  }

  private async Task ReloadLockedAsync(DateTime now, CancellationToken ct)
  {
    var response = await _cfg.GetNodeArmingPlanAsync(
      new GetNodeArmingPlanRequest(),
      deadline: DateTime.UtcNow.AddSeconds(10), cancellationToken: ct);
    _revision = response.Revision;
    var subjects = new Dictionary<string, NodeArmingState>(StringComparer.Ordinal);
    foreach (var subject in response.Subjects)
    {
      subjects[subject.ObjectId] = new NodeArmingState(
        subject.ObjectId,
        subject.SourceKind,
        subject.SourceId,
        subject.PartKind,
        subject.PartToken,
        subject.Armed,
        subject.Mode,
        subject.Source,
        subject.SourceObjectId,
        subject.Bypassed,
        subject.BypassUntil is not null ? Utc(subject.BypassUntil.ToDateTime()) : null,
        subject.LastExecutedBoundary is not null ? Utc(subject.LastExecutedBoundary.ToDateTime()) : null,
        subject.AlarmEnabled,
        string.IsNullOrEmpty(subject.TriggerOn) ? null : subject.TriggerOn);
    }
    var pending = response.Transitions
      .Where(t => !t.Executed)
      .Select(t => new PendingTransition(t.ObjectId, Utc(t.At.ToDateTime())))
      .OrderBy(t => t.At)
      .ToList();
    _subjects = subjects;
    _pending = pending;
    _loaded = true;
    Volatile.Write(ref _dirty, false);
    _logger.LogInformation(
      "Loaded arming plan revision {Revision}: {Subjects} subject(s), {Pending} pending boundary(ies)",
      _revision, _subjects.Count, _pending.Count);
  }

  private void ApplyToState(Vms.Cfg.NodeArmingBoundaryApplied boundary)
  {
    _subjects[boundary.ObjectId] = new NodeArmingState(
      boundary.ObjectId,
      boundary.SourceKind,
      boundary.SourceId,
      boundary.PartKind,
      boundary.PartToken,
      boundary.Armed,
      boundary.Mode,
      boundary.Source,
      boundary.SourceObjectId,
      boundary.Bypassed,
      null,
      Utc(boundary.At.ToDateTime()),
      _subjects.TryGetValue(boundary.ObjectId, out var existing) && existing.AlarmEnabled,
      _subjects.TryGetValue(boundary.ObjectId, out var existingForTrigger) ? existingForTrigger.TriggerOn : null);
  }

  private void ObserveClock(DateTime nowUtc)
  {
    var nowMonotonic = _time.GetTimestamp();
    if (_lastWallUtc is { } lastWall && _lastMonotonic is { } lastMonotonic)
    {
      var wallDelta = nowUtc - lastWall;
      var monotonicDelta = _time.GetElapsedTime(lastMonotonic, nowMonotonic);
      if ((wallDelta - monotonicDelta).Duration() > TimeSpan.FromSeconds(2))
      {
        _logger.LogWarning(
          "Clock jump of {Delta:F1}s detected; re-evaluating arming boundaries",
          (wallDelta - monotonicDelta).TotalSeconds);
      }
    }
    _lastWallUtc = nowUtc;
    _lastMonotonic = nowMonotonic;
  }

  protected override async Task ExecuteAsync(CancellationToken stoppingToken)
  {
    while (!stoppingToken.IsCancellationRequested)
    {
      try
      {
        await EnsureDueAsync(stoppingToken);
      }
      catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
      {
        return;
      }
      catch (Exception ex)
      {
        _logger.LogError(ex, "Node arming runtime tick failed");
      }

      try
      {
        await _wake.WaitAsync(NextSleep(), stoppingToken);
      }
      catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
      {
        return;
      }
    }
  }

  private TimeSpan NextSleep()
  {
    DateTime? next = null;
    foreach (var transition in _pending)
    {
      if (next is null || transition.At < next)
        next = transition.At;
    }
    if (next is null)
      return MaxSleep;
    var now = _time.GetUtcNow().UtcDateTime;
    var delay = next.Value - now;
    if (delay < MinSleep)
      return MinSleep;
    return delay > MaxSleep ? MaxSleep : delay;
  }

  private static DateTime Utc(DateTime value) => value.Kind switch
  {
    DateTimeKind.Utc => value,
    DateTimeKind.Local => value.ToUniversalTime(),
    _ => DateTime.SpecifyKind(value, DateTimeKind.Utc),
  };
}

/// <summary>Wakes the arming runtime when VmsCfg publishes that a newer plan was applied.</summary>
public sealed class NodeArmingPlanSignal(
  DaprPublishSubscribeClient pubSubClient,
  NodeArmingRuntime runtime,
  ILogger<NodeArmingPlanSignal> logger) : IHostedService, IDisposable
{
  private static readonly string PubSubName =
    Environment.GetEnvironmentVariable("PUBSUB_NAME")
    ?? throw new InvalidOperationException("Required environment variable 'PUBSUB_NAME' is not set");

  private readonly CancellationTokenSource _cts = new();

  public Task StartAsync(CancellationToken cancellationToken)
  {
    var options = new DaprSubscriptionOptions(
      new MessageHandlingPolicy(TimeSpan.FromSeconds(10), TopicResponseAction.Drop));
    _ = VmsLog.StreamingSubscriptions.KeepAsync(pubSubClient, PubSubName, options,
      [new(NodeArmingRuntime.PlanChangedTopic, HandleAsync)], logger, _cts.Token);
    return Task.CompletedTask;
  }

  private Task<TopicResponseAction> HandleAsync(TopicMessage message, CancellationToken _)
  {
    runtime.NotifyPlanChanged();
    return Task.FromResult(TopicResponseAction.Success);
  }

  public Task StopAsync(CancellationToken cancellationToken)
  {
    _cts.Cancel();
    return Task.CompletedTask;
  }

  public void Dispose() => _cts.Dispose();
}
