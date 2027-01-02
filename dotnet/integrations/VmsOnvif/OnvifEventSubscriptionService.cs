using System.Collections.Concurrent;
using System.Threading.Channels;
using EventServiceReference1;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using OnvifLib;
using Vms.Cfg;
using Vms.Fs;
using VmsLog;

namespace VmsOnvif;

public sealed record OnvifEventEntry(DateTime ReceivedAt, string Topic, string PayloadXml);

public sealed class OnvifEventSubscriptionService(
  CfgService.CfgServiceClient cfgClient,
  ServerPairRegistry registry,
  OnvifFilterCache filterCache,
  CameraArmedCache armedCache,
  ObservedTopicsStore observedTopics,
  VmsOnvif.Onvif.OnvifLiveEventForwarder liveEvents,
  AlarmEpisodeTracker episodes,
  string ownServerId,
  NodeConfigConsumerTracker consumerTracker,
  IOnvifLogger onvifLogger,
  ILogger<OnvifEventSubscriptionService> logger,
  NodeCameraAssignmentStopReporter? assignmentStops = null,
  NodeDevicePurgeStopReporter? devicePurgeStops = null,
  IOnvifOperationJournal? operationJournal = null) : BackgroundService
{
  private const int RingBufferSize = 250;
  private const int DeliveryAttempts = 3;
  private static readonly TimeSpan PeriodicRefreshInterval = TimeSpan.FromSeconds(30);
  private static readonly TimeSpan CfgTimeout = TimeSpan.FromSeconds(5);
  private static readonly TimeSpan FsTimeout = TimeSpan.FromSeconds(10);
  private static readonly TimeSpan RetryDelay = TimeSpan.FromMilliseconds(250);

  private readonly ConcurrentDictionary<string, (Queue<OnvifEventEntry> Queue, object Lock)>
    _eventBuffers = new();

  // One ordered queue per camera: start/renew/clear for the same condition must be decided in the
  // order the camera reported them, never reordered by parallel Task.Run workers (plan 47e §2.3).
  private readonly ConcurrentDictionary<string, Channel<PendingOnvifEvent>> _eventQueues = new();
  private readonly CancellationTokenSource _queueCts = new();
  private readonly IOnvifOperationJournal _journal =
    operationJournal ?? new NullOnvifOperationJournal();

  private sealed record PendingOnvifEvent(string Topic, string Payload);

  private readonly ConcurrentDictionary<string, CancellationTokenSource>
    _cameraCts = new();

  private readonly Channel<string> _configChangedChannel =
    Channel.CreateUnbounded<string>(new UnboundedChannelOptions { SingleReader = true });

  /// Ask for a full reconciliation now — used when an event says the node changed without naming
  /// cameras. The sentinel rides the same channel so the sweep and the event path stay serialised.
  public void NotifyAllCamerasChanged() => _configChangedChannel.Writer.TryWrite(AllCamerasSentinel);

  internal const string AllCamerasSentinel = "*";

  public void NotifyConfigChanged(string cameraId) =>
    _configChangedChannel.Writer.TryWrite(cameraId);

  public IReadOnlyList<OnvifEventEntry> GetRecentEvents(string cameraId)
  {
    if (!_eventBuffers.TryGetValue(cameraId, out var buf))
      return [];
    lock (buf.Lock)
      return [.. buf.Queue.Reverse()];
  }

  public IReadOnlyList<(string CameraId, OnvifEventEntry Entry)> GetAllRecentEvents()
  {
    var result = new List<(string, OnvifEventEntry)>();
    foreach (var (cameraId, buf) in _eventBuffers)
    {
      lock (buf.Lock)
        result.AddRange(buf.Queue.Select(e => (cameraId, e)));
    }
    result.Sort((a, b) => b.Item2.ReceivedAt.CompareTo(a.Item2.ReceivedAt));
    return result;
  }

  protected override async Task ExecuteAsync(CancellationToken stoppingToken)
  {
    // New launch reads the applied generation from the local VmsCfg database before the first
    // reconcile; confirmation is sent only after that reconcile finished under one generation.
    await consumerTracker.InitializeAsync(stoppingToken);
    await RefreshAllCamerasAsync(stoppingToken);
    await Task.WhenAll(
      PeriodicRefreshAsync(stoppingToken),
      ConfigChangedLoopAsync(stoppingToken));
  }

  private async Task PeriodicRefreshAsync(CancellationToken ct)
  {
    using var timer = new PeriodicTimer(PeriodicRefreshInterval);
    while (!ct.IsCancellationRequested)
    {
      try
      {
        await timer.WaitForNextTickAsync(ct);
        await RefreshAllCamerasAsync(ct);
      }
      catch (OperationCanceledException) { break; }
      catch (Exception ex) { logger.LogError(ex, "Periodic camera refresh failed"); }
    }
  }

  private async Task ConfigChangedLoopAsync(CancellationToken ct)
  {
    try
    {
      await foreach (var cameraId in _configChangedChannel.Reader.ReadAllAsync(ct))
      {
        if (cameraId == AllCamerasSentinel)
          await RefreshAllCamerasAsync(ct);
        else
          await RefreshCameraAsync(cameraId, ct, forceRestart: true);
      }
    }
    catch (OperationCanceledException) { }
  }

  private Task<bool> RefreshAllCamerasAsync(CancellationToken ct) =>
    consumerTracker.ReconcileAsync(ReconcileAllCamerasAsync, ct);

  private async Task<string?> ReconcileAllCamerasAsync(CancellationToken ct)
  {
    try
    {
      // Scoped to this node. ONVIF reaches a camera over the same local subnet RTSP does, so another
      // node's cameras are not merely someone else's business — they have no route from here, and
      // subscribing to them would produce nothing but connection timeouts.
      var devices = await CameraDevices.ListAsync(cfgClient, ownServerId, ct);
      var mine = new HashSet<string>(StringComparer.Ordinal);
      foreach (var device in devices)
      {
        mine.Add(device.Setup.CameraId);
        ApplyCameraSetup(device.Setup.CameraId, device.Setup, forceRestart: false);
      }

      // Anything still subscribed that the list no longer mentions has left this node — moved to
      // another server or deleted — and must be released here. Nothing else can notice: a camera
      // that is gone is simply absent, so iterating the list alone would hold its pull point open
      // forever, and after a move both nodes would be polling the same camera.
      foreach (var cameraId in _cameraCts.Keys.Where(id => !mine.Contains(id)).ToList())
      {
        logger.LogInformation(
          "Camera {CameraId} is no longer assigned to this node — dropping its ONVIF subscription", cameraId);
        StopCameraSubscription(cameraId);
      }
      if (assignmentStops is not null)
        await assignmentStops.ConfirmPendingAsync(ct);
      if (devicePurgeStops is not null)
        await devicePurgeStops.ConfirmPendingAsync(ct);
      return null;
    }
    catch (Exception ex)
    {
      logger.LogError(ex, "Failed to list cameras for ONVIF subscriptions");
      return ex.Message;
    }
  }

  /// Re-reads one camera. Only the config-changed path needs this — the periodic sweep works off
  /// the list it has already fetched.
  private Task<bool> RefreshCameraAsync(
    string cameraId, CancellationToken ct, bool forceRestart = false) =>
    consumerTracker.ReconcileAsync(
      token => ReconcileCameraAsync(cameraId, token, forceRestart), ct);

  private async Task<string?> ReconcileCameraAsync(
    string cameraId, CancellationToken ct, bool forceRestart)
  {
    try
    {
      var device = await CameraDevices.GetAsync(cfgClient, cameraId, ct);

      // The event names a node, but a camera that moved away is announced to the node it left as
      // well — so being addressed is not proof of ownership, and it is re-checked against the camera
      // itself. Applied blindly, a camera moved between nodes would end up polled from both.
      var mine = device is not null
        && string.Equals(device.Setup.ServerId, ownServerId, StringComparison.OrdinalIgnoreCase);
      ApplyCameraSetup(cameraId, mine ? device!.Setup : null, forceRestart);
      if (!mine && assignmentStops is not null)
        await assignmentStops.ConfirmPendingAsync(ct, [cameraId]);
      if (!mine && devicePurgeStops is not null)
        await devicePurgeStops.ConfirmPendingAsync(ct, [cameraId]);
      return null;
    }
    catch (Exception ex)
    {
      logger.LogError(ex, "Failed to refresh camera {CameraId} ONVIF subscription", cameraId);
      return ex.Message;
    }
  }

  /// Brings the camera's subscription in line with its config. setup is null when the camera is
  /// gone or unreadable, which stops the subscription just like ONVIF events being switched off.
  private void ApplyCameraSetup(string cameraId, CameraSetup? setup, bool forceRestart)
  {
    try
    {
      bool hasOnvif = setup?.OnvifEventsEnabled == true
        && setup.OnvifConn != null
        && !string.IsNullOrEmpty(setup.OnvifConn.Ip)
        && setup.OnvifConn.Port > 0;

      if (!hasOnvif)
      {
        StopCameraSubscription(cameraId);
        return;
      }

      if (forceRestart)
        StopCameraSubscription(cameraId);

      if (_cameraCts.ContainsKey(cameraId))
        return;

      var cts = new CancellationTokenSource();
      if (_cameraCts.TryAdd(cameraId, cts))
        _ = RunCameraSubscriptionAsync(cameraId, setup!, cts);
      else
        cts.Dispose();
    }
    catch (Exception ex)
    {
      logger.LogError(ex, "Failed to apply ONVIF subscription state for camera {CameraId}", cameraId);
    }
  }

  private void StopCameraSubscription(string cameraId)
  {
    if (_cameraCts.TryRemove(cameraId, out var cts))
    {
      cts.Cancel();
      cts.Dispose();
    }
  }

  private async Task RunCameraSubscriptionAsync(
    string cameraId, CameraSetup setup, CancellationTokenSource cts)
  {
    var ct = cts.Token;
    var ip   = setup.OnvifConn!.Ip;
    var port = setup.OnvifConn.Port;
    var user = setup.Cred?.User ?? string.Empty;
    var pass = setup.Cred?.Pass ?? string.Empty;

    logger.LogInformation(
      "Starting ONVIF event subscription for {CameraId} ({Ip}:{Port})", cameraId, ip, port);

    await observedTopics.LoadAsync(cameraId, ct);

    while (!ct.IsCancellationRequested)
    {
      OnvifLib.EventService1? eventSvc = null;
      try
      {
        var camera = Camera.Create(ip, port, user, pass, logger: onvifLogger);
        eventSvc = await camera.GetEventService();
        if (eventSvc == null)
        {
          logger.LogWarning(
            "Camera {CameraId}: ONVIF event service unavailable, retrying in 30s", cameraId);
          await Task.Delay(TimeSpan.FromSeconds(30), ct);
          continue;
        }

        eventSvc.PullTimeout = TimeSpan.FromSeconds(setup.OnvifPollTimeoutSeconds > 0 ? setup.OnvifPollTimeoutSeconds : 5);
        eventSvc.MessageLimit = setup.OnvifMessageLimit > 0 ? setup.OnvifMessageLimit : 1024;

        eventSvc.OnEventReceived += messages => OnEventsReceived(cameraId, messages ?? []);
        await eventSvc.StartReceivingAsync();
        await Task.Delay(Timeout.Infinite, ct);
      }
      catch (OperationCanceledException) { break; }
      catch (Exception ex)
      {
        logger.LogError(ex,
          "ONVIF subscription error for {CameraId}, retrying in 15s", cameraId);
        try { await Task.Delay(TimeSpan.FromSeconds(15), ct); }
        catch (OperationCanceledException) { break; }
      }
      finally
      {
        if (eventSvc != null)
        {
          // DisposeAsync, not Dispose: it stops the loop, waits for it, and only then releases the
          // pull point over the still-open subscription manager. A synchronous close would race the
          // loop and leave the camera holding a pull point it will not get back — the bench's
          // "at most 10 pull points" refusal after a few restarts.
          try { await eventSvc.DisposeAsync(); } catch { }
        }
      }
    }

    // Only this run's own entry. A restart removes ours and installs a newer one while this loop is
    // still winding down; removing by key alone would take the newer run's token out of the map,
    // and nothing could ever stop it — it would keep its pull point for the life of the process,
    // which is how a camera reached its cap and refused every subscription after it.
    _cameraCts.TryRemove(new KeyValuePair<string, CancellationTokenSource>(cameraId, cts));
    logger.LogInformation("ONVIF event subscription stopped for {CameraId}", cameraId);
  }

  private void OnEventsReceived(string cameraId, NotificationMessageHolderType[] messages)
  {
    if (messages.Length == 0) return;

    foreach (var msg in messages)
    {
      var topic = ExtractTopicText(msg.Topic);
      var payload = msg.Message?.OuterXml ?? string.Empty;

      // Trace: a camera can announce several topics a second, and the same events are what the
      // ONVIF events panel shows. At Debug this was the largest single source in the logs.
      logger.LogTrace("Camera {CameraId}: ONVIF event received — topic='{Topic}'", cameraId, topic);

      var record = new OnvifEventEntry(DateTime.UtcNow, topic, payload);

      var buf = _eventBuffers.GetOrAdd(cameraId, _ => (new Queue<OnvifEventEntry>(), new object()));
      lock (buf.Lock)
      {
        buf.Queue.Enqueue(record);
        while (buf.Queue.Count > RingBufferSize)
          buf.Queue.Dequeue();
      }

      observedTopics.Record(cameraId, topic);


      // "Initialized" messages are a state snapshot the camera replays on every (re-)subscribe,
      // not a new state transition — skip alarm triggering to avoid duplicate alarms on resubscribe,
      // and skip the live banner for the same reason.
      if (msg.Message?.GetAttribute("PropertyOperation") == "Initialized")
      {
        logger.LogTrace(
          "Camera {CameraId}: skipping alarm check for 'Initialized' snapshot — topic='{Topic}'", cameraId, topic);
        continue;
      }

      EnqueueEvent(cameraId, topic, payload);
    }
  }

  private void EnqueueEvent(string cameraId, string topic, string payload)
  {
    var queue = _eventQueues.GetOrAdd(cameraId, id =>
    {
      var channel = Channel.CreateUnbounded<PendingOnvifEvent>(
        new UnboundedChannelOptions { SingleReader = true, SingleWriter = false });
      _ = ProcessEventsAsync(id, channel);
      return channel;
    });
    queue.Writer.TryWrite(new PendingOnvifEvent(topic, payload));
  }

  private async Task ProcessEventsAsync(string cameraId, Channel<PendingOnvifEvent> queue)
  {
    try
    {
      await foreach (var pending in queue.Reader.ReadAllAsync(_queueCts.Token))
        await HandleEventAsync(cameraId, pending.Topic, pending.Payload);
    }
    catch (OperationCanceledException) when (_queueCts.IsCancellationRequested)
    {
    }
  }

  /// One event, decided once. Subscribing is what decides whether events enter the system at all;
  /// the camera's alarm filters decide only what is worth keeping a clip for. Those used to be the
  /// same decision, so a single filter silently made the camera go quiet about everything else —
  /// and the thing doing the silencing carries a recording duration, which is a retention concept
  /// with no business governing a stream.
  ///
  /// So every event is forwarded, tagged with whether it matched, and retention is what the match
  /// still gates — together with arming, because retention writes to disk. Showing an operator what
  /// the camera just said does not, so a disarmed camera still gets its banners.
  private async Task HandleEventAsync(string cameraId, string topic, string payload)
  {
    try
    {
      List<OnvifAlarmFilter> filters;
      using (var cfgCts = new CancellationTokenSource(CfgTimeout))
        filters = await filterCache.GetAsync(cameraId, cfgCts.Token);

      logger.LogTrace(
        "Camera {CameraId}: checking {Count} filter(s) against topic='{Topic}'",
        cameraId, filters.Count, topic);

      var matched = filters.FirstOrDefault(f =>
        topic.Contains(f.FilterText, StringComparison.OrdinalIgnoreCase) &&
        (string.IsNullOrEmpty(f.TextFilter) ||
         payload.Contains(f.TextFilter, StringComparison.OrdinalIgnoreCase)));

      // Parsed once and reused by everything below — the banner, the clearing-edge check and the
      // episode key all need it, and the XML is the only per-event cost of any size here.
      var parsed = VmsOnvif.Onvif.OnvifEventPayload.Parse(payload);

      // Unconditional: a camera announces topics you cannot guess, and seeing them is how you
      // learn what to write a filter for. `matched` travels with the event so the monitor can
      // still tell what the operator declared worth noticing from what the camera merely said.
      liveEvents.Forward(cameraId, topic, parsed.Active, matched != null);

      // Nothing declared means nothing to retain — forwarding above is the whole effect.
      if (filters.Count == 0) return;

      if (matched == null)
      {
        logger.LogTrace(
          "Camera {CameraId}: no filter matched topic='{Topic}' (filters: {Filters})",
          cameraId, topic, string.Join(", ", filters.Select(f =>
            string.IsNullOrEmpty(f.TextFilter) ? $"'{f.FilterText}'" : $"'{f.FilterText}'+'{f.TextFilter}'")));
        return;
      }

      using var armedCts = new CancellationTokenSource(CfgTimeout);
      var armed = await armedCache.GetAsync(cameraId, armedCts.Token);
      if (!armed)
      {
        logger.LogTrace(
          "Camera {CameraId}: filter '{Filter}' matched but camera is not armed — skipping retention",
          cameraId, matched.FilterText);
        return;
      }

      // A property event carries its own state, and the clearing edge is not an alarm: motion
      // stopping must not start recording. It closes the episode so the next start opens a new one.
      var timeout = TimeSpan.FromSeconds(Math.Max(1, matched.TimeoutSeconds));
      var episodeKey = EpisodeKey(cameraId, matched.FilterText, topic, parsed.SourceKey);

      if (!parsed.Active)
      {
        episodes.Clear(episodeKey);
        logger.LogTrace(
          "Camera {CameraId}: filter '{Filter}' matched a clearing edge — episode closed",
          cameraId, matched.FilterText);
        return;
      }

      // Repeats of a condition that is already alarming cost nothing here: the episode is extended
      // in memory, and the archive's window is renewed only as it approaches its end.
      var decision = episodes.Evaluate(episodeKey, timeout, DateTime.UtcNow);
      if (!decision.Send)
        return;

      if (decision.IsNewEpisode)
      {
        logger.LogInformation(
          "Camera {CameraId}: ONVIF alarm triggered by filter '{Filter}'",
          cameraId, matched.FilterText);
      }
      else
      {
        logger.LogTrace(
          "Camera {CameraId}: extending alarm episode {EventId}", cameraId, decision.EventId);
      }

      var timeoutSeconds = (uint)Math.Max(1, matched.TimeoutSeconds);
      var alarmStart = decision.LastSentAt.ToUniversalTime();
      var operation = new OnvifRetentionOperation(
        DeliveryKey: decision.DeliveryKey,
        CameraId: cameraId,
        EventId: decision.EventId,
        AlarmStartTs: alarmStart,
        TimeoutSeconds: timeoutSeconds,
        FilterText: matched.FilterText,
        Topic: topic,
        SourceKey: parsed.SourceKey,
        EpisodeUuid: decision.EpisodeUuid,
        LastSentAt: decision.LastSentAt.ToUniversalTime(),
        Decision: decision.IsNewEpisode ? "start" : "renew",
        ParametersJson:
          $"{{\"filter_text\":{System.Text.Json.JsonSerializer.Serialize(matched.FilterText)}," +
          $"\"topic\":{System.Text.Json.JsonSerializer.Serialize(topic)}," +
          $"\"source_key\":{System.Text.Json.JsonSerializer.Serialize(parsed.SourceKey)}," +
          $"\"timeout_seconds\":{timeoutSeconds}}}");

      // Plan 47e §2.3: persist the accepted operation before sending it. A journal failure returns
      // to the source for a retry with the same key; an operation is never sent unrecorded.
      var accepted = await AcceptOperationWithRetryAsync(operation);
      if (!accepted)
      {
        logger.LogError(
          "Camera {CameraId}: ONVIF retention operation '{DeliveryKey}' was not accepted by the " +
          "ingress journal; RetainEvent is not sent", cameraId, decision.DeliveryKey);
        return;
      }

      var req = new RetainEventRequest
      {
        // Stable for the life of the episode, so VmsFs extends the retention window it already has
        // instead of opening a new one for every announcement of the same motion.
        EventId        = decision.EventId,
        CameraId       = cameraId,
        AlarmStartTs   = Timestamp.FromDateTime(alarmStart),
        TimeoutSeconds = timeoutSeconds,
        // The camera's own words for what happened. An episode that records only "something on this
        // camera" cannot be told from a tamper alarm once several filters are armed at once.
        Trigger        = topic,
        // One key per start and per renewal: a lost response retries this same request instead
        // of opening another alarm, and the renewal keeps its own identity.
        DeliveryKey    = decision.DeliveryKey,
      };

      // No lookup of the camera's server: this instance only ever subscribes to its own node's
      // cameras, so the archive that must retain the footage is its own node's VmsFs.
      var status = await RetainEventWithRetryAsync(req);
      if (status is null || status.Status == Vms.Fs.OperationStatus.Types.Status.PermanentFailure)
      {
        await _journal.CompleteAsync(
          decision.DeliveryKey, "failed", status?.Message ?? "retain failed", CancellationToken.None);
        return;
      }
      await _journal.CompleteAsync(
        decision.DeliveryKey, "done", status.Message, CancellationToken.None);
      logger.LogInformation(
        "Camera {CameraId}: RetainEvent returned {Status}", cameraId, status.Status);
    }
    catch (Exception ex)
    {
      logger.LogError(ex, "HandleEventAsync failed for {CameraId}", cameraId);
    }
  }

  private Task<bool> AcceptOperationWithRetryAsync(OnvifRetentionOperation operation) =>
    OnvifDelivery.AcceptWithRetryAsync(_journal, operation, logger);

  private Task<Vms.Fs.OperationStatus?> RetainEventWithRetryAsync(RetainEventRequest request) =>
    OnvifDelivery.RetainEventWithRetryAsync(
      async () =>
      {
        var fsClient = registry.GetFsClient();
        var fsOpts = new CallOptions(deadline: DateTime.UtcNow.Add(FsTimeout));
        return await fsClient.RetainEventAsync(request, fsOpts);
      },
      request.CameraId, logger);

  /// What makes two events "the same condition": the camera, the filter that matched, the topic,
  /// and the event's own Source items — the last of these is what tells two channels of a
  /// multi-channel encoder apart when they share a topic.
  private static string EpisodeKey(string cameraId, string filterText, string topic, string sourceKey)
    => $"{cameraId}|{filterText}|{topic}|{sourceKey}";

  private static string ExtractTopicText(TopicExpressionType? topic)
  {
    if (topic?.Any == null) return string.Empty;
    return string.Join(" ", topic.Any.Select(n => n.InnerText ?? n.OuterXml ?? string.Empty)).Trim();
  }

  public override async Task StopAsync(CancellationToken cancellationToken)
  {
    foreach (var cts in _cameraCts.Values)
    {
      cts.Cancel();
      cts.Dispose();
    }
    _cameraCts.Clear();
    _queueCts.Cancel();
    foreach (var queue in _eventQueues.Values)
      queue.Writer.TryComplete();
    _eventQueues.Clear();
    await base.StopAsync(cancellationToken);
  }
}
