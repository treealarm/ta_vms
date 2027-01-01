using VmsLog;
using System.Collections.Concurrent;
using Grpc.Core;
using Vms.Analytics;
using Vms.Cfg;
using Vms.Control;
using Vms.Fs;
using Vms.Logger;
using Vms.Onvif;

namespace web_srv;

public sealed record LoggerTarget(string LoggerId, bool IsLocal, string? ServerId = null)
{
  /// <summary>A stable diagnostic key that tells a Site logger from a Node logger carrying the
  /// same app id.</summary>
  public string SourceKey => IsLocal ? $"site:{LoggerId}" : $"node:{ServerId}:{LoggerId}";
}

public sealed record FsFanOutResult<T>(
  string FsId, FsService.FsServiceClient Client, T Value, string? ServerId = null);

/// <summary>
/// Why a fan-out call to one FS instance did not produce a value. The kind is the outcome the
/// HTTP layer maps to: a legitimate "not on this source" (NotFound) is not an outage, a bad
/// request is not an outage either, and only a genuine transport/server failure marks the source
/// for cooldown.
/// </summary>
public enum FsFanOutFailureKind
{
  /// <summary>The source answered that the requested item is not in its archive (gRPC NotFound).</summary>
  Absent,
  /// <summary>The source could not be reached or failed with a transport/server error.</summary>
  Unavailable,
  /// <summary>The source was not contacted because a recent failure is still in cooldown.</summary>
  SkippedByCooldown,
  /// <summary>The source rejected the request itself (gRPC InvalidArgument): a 400, not an outage.</summary>
  RequestError,
  /// <summary>The call was cancelled at the source without the caller cancelling its token.</summary>
  Cancelled,
}

/// <summary>One FS instance that did not contribute to a fan-out answer, and why.</summary>
public sealed record FsFanOutFailure(string FsId, string Reason, FsFanOutFailureKind Kind)
{
  /// <summary>Kept as a readable name; true only for a source skipped without being contacted.</summary>
  public bool SkippedByCooldown => Kind == FsFanOutFailureKind.SkippedByCooldown;

  /// <summary>False only for an explicit NotFound: the source answered, it just has nothing.</summary>
  public bool AffectsCompleteness => Kind != FsFanOutFailureKind.Absent;
}

/// <summary>
/// A fan-out answer: what came back and what did not. An empty Results with a completeness-affecting
/// failure is an incomplete answer, never proof that the archive holds nothing.
/// </summary>
public sealed record FsFanOutBatch<T>(
  IReadOnlyList<FsFanOutResult<T>> Results,
  IReadOnlyList<FsFanOutFailure> Failures)
{
  public bool Complete => Failures.All(f => !f.AffectsCompleteness);
}

public class ServerPairRegistry(
  CfgService.CfgServiceClient cfg,
  ILogger<ServerPairRegistry> logger,
  IServiceInvokerFactory invokers,
  AnalyticsAvailability? analyticsAvailability = null)
  : IAnalyticsDirectory
{
  private static readonly TimeSpan FanOutTimeout = TimeSpan.FromSeconds(3);
  private static readonly TimeSpan UnreachableCooldown = TimeSpan.FromSeconds(30);
  private readonly AnalyticsAvailability _analytics =
    analyticsAvailability ?? AnalyticsAvailability.FromEnvironment();

  // One refresh must not hang the background loop or leave readiness undecided: the call carries
  // both a gRPC deadline and a linked token, so a silent or stalled VmsCfg ends the attempt.
  public TimeSpan RefreshBudget { get; set; } = TimeSpan.FromSeconds(5);

  // volatile: ServerPairInitializer replaces these references every refresh while request threads
  // read them without any lock. All maps are built locally and published together only after a
  // successful ListMediaServers call; a failed refresh keeps the previous working registry.
  private volatile IReadOnlyDictionary<string, string>? _serverToFs;
  private volatile IReadOnlyDictionary<string, string>? _serverToOnvif;
  private volatile IReadOnlyDictionary<string, string>? _serverToLogger;
  private volatile IReadOnlyDictionary<string, string>? _serverToAnalytics;
  private volatile string? _lastInitError;
  private volatile int _serverCount;
  // Instances that recently failed a fan-out call — skipped for UnreachableCooldown so a
  // configured-but-dead FS doesn't cost every request the full FanOutTimeout.
  private readonly ConcurrentDictionary<string, DateTime> _unreachableSince = new();

  /// <summary>False until the server↔FS map has been read from VmsCfg at least once.</summary>
  public bool IsInitialized => _serverToFs is not null;

  /// <summary>
  /// Ready when the registry loaded at least once and the latest refresh succeeded. An empty
  /// registry (zero active servers) is ready and answers empty lists; an unreachable VmsCfg is not
  /// ready and dependent requests get an explicit 503 instead of looking like an empty store.
  /// </summary>
  public bool IsReady => IsInitialized && _lastInitError is null;

  /// <summary>The number of active server rows in the last successful answer.</summary>
  public int ServerCount => _serverCount;

  /// <summary>True once VmsCfg has answered with zero active servers: a valid empty store.</summary>
  public bool IsEmptyStore => IsInitialized && _lastInitError is null && _serverCount == 0;

  /// <summary>Why the last initialization attempt failed, for the health endpoint. Null once it succeeded.</summary>
  public string? LastInitError => _lastInitError;

  public async Task InitAsync(CancellationToken ct = default)
  {
    using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
    budget.CancelAfter(RefreshBudget);
    var options = new CallOptions(
      deadline: DateTime.UtcNow.Add(RefreshBudget), cancellationToken: budget.Token);
    try
    {
      var resp = await cfg.ListMediaServersAsync(new ListMediaServersRequest(), options).ResponseAsync;
      var serverToFs = resp.Servers
        .Where(s => !string.IsNullOrWhiteSpace(s.FsId))
        .ToDictionary(s => s.ServerId, s => s.FsId, StringComparer.OrdinalIgnoreCase);
      var serverToOnvif = resp.Servers
        .Where(s => !string.IsNullOrWhiteSpace(s.OnvifId))
        .ToDictionary(s => s.ServerId, s => s.OnvifId, StringComparer.OrdinalIgnoreCase);
      var serverToLogger = resp.Servers
        .Where(s => !string.IsNullOrWhiteSpace(s.LoggerId))
        .ToDictionary(s => s.ServerId, s => s.LoggerId, StringComparer.OrdinalIgnoreCase);
      var serverToAnalytics = resp.Servers
        .Where(s => !string.IsNullOrWhiteSpace(s.AnalyticsId))
        .ToDictionary(s => s.ServerId, s => s.AnalyticsId, StringComparer.OrdinalIgnoreCase);
      _serverToFs = serverToFs;
      _serverToOnvif = serverToOnvif;
      _serverToLogger = serverToLogger;
      _serverToAnalytics = serverToAnalytics;
      _serverCount = resp.Servers.Count(s => !string.IsNullOrWhiteSpace(s.ServerId));
      _lastInitError = null;
    }
    catch (OperationCanceledException) when (ct.IsCancellationRequested)
    {
      throw;
    }
    catch (OperationCanceledException)
    {
      _lastInitError = TimeoutMessage();
      throw new RpcException(new Status(StatusCode.DeadlineExceeded, _lastInitError));
    }
    catch (RpcException ex) when (ex.StatusCode == StatusCode.DeadlineExceeded
                                  && !ct.IsCancellationRequested)
    {
      _lastInitError = TimeoutMessage();
      throw new RpcException(new Status(StatusCode.DeadlineExceeded, _lastInitError));
    }
    catch (Exception ex)
    {
      // Kept verbatim: this is the only place the reason (VmsCfg down, its database missing, …)
      // is visible to anything but the log.
      _lastInitError = ex is RpcException rpc ? rpc.Status.Detail : ex.Message;
      throw;
    }
  }

  private string TimeoutMessage() =>
    $"VmsCfg did not answer ListMediaServers within {RefreshBudget.TotalSeconds:0.##}s";

  public FsService.FsServiceClient GetFsClient(string? serverId) =>
    new(NodeInvoker(ServiceKinds.Fs, GetFsId(serverId), serverId));

  /// <summary>The FS app id paired with a server, or null when it is not in the active registry.</summary>
  public string? TryGetFsId(string? serverId)
  {
    if (_serverToFs is null || string.IsNullOrWhiteSpace(serverId))
      return null;
    return _serverToFs.TryGetValue(serverId, out var fsId) && !string.IsNullOrWhiteSpace(fsId) ? fsId : null;
  }

  public string GetFsId(string? serverId)
  {
    var map = _serverToFs ?? throw new ServiceNotReadyException(
      "Configuration service (VmsCfg) has not answered yet — see GET /api/health", _lastInitError);

    if (string.IsNullOrWhiteSpace(serverId))
      throw new InvalidOperationException("serverId must not be empty for FS client lookup");

    if (!map.TryGetValue(serverId, out var fsId) || string.IsNullOrWhiteSpace(fsId))
      throw new InvalidOperationException($"No FS paired for server '{serverId}'");

    return fsId;
  }

  /// <summary>
  /// Every active server paired with one FS instance. Used to decide which cameras a failing
  /// source could belong to without re-reading the registry. Empty when the FS is not mapped (or
  /// the registry has not loaded), which callers treat as "cannot confirm a camera link".
  /// </summary>
  public IReadOnlyList<string> ServerIdsForFs(string? fsId)
  {
    var map = _serverToFs;
    if (map is null || string.IsNullOrWhiteSpace(fsId))
      return [];
    return map
      .Where(pair => string.Equals(pair.Value, fsId, StringComparison.OrdinalIgnoreCase))
      .Select(pair => pair.Key)
      .OrderBy(id => id, StringComparer.Ordinal)
      .ToList();
  }

  // The invoker factory owns one cached CallInvoker per explicit target for the process lifetime,
  // so a per-request client never builds a fresh GrpcChannel (and connection to daprd) — on the PTZ
  // path that used to be one per joystick message. The clients wrapping an invoker are cheap.
  private CallInvoker Invoker(string appId) => invokers.Get(ServiceTarget.Local(appId));

  private CallInvoker NodeInvoker(string serviceKind, string appId, string? serverId) =>
    invokers.Get(ServiceTarget.Node(serviceKind, appId, serverId));

  private static string? ServerIdForAppId(IReadOnlyDictionary<string, string>? map, string? appId) =>
    map is null || string.IsNullOrWhiteSpace(appId)
      ? null
      : map.FirstOrDefault(kv => string.Equals(kv.Value, appId, StringComparison.OrdinalIgnoreCase)).Key;

  /// The media server's control service, on the shared per-app-id invoker. Built per call — which
  /// is what every caller used to do — it makes a fresh GrpcChannel, and therefore a fresh
  /// connection to daprd, on every request, with nothing to dispose it. On the live path that is
  /// one leaked connection per WHEP negotiation, per state poll and per reconnect attempt.
  public CameraControlService.CameraControlServiceClient GetMediaClient(string? serverId)
  {
    if (string.IsNullOrWhiteSpace(serverId))
      throw new InvalidOperationException("serverId must not be empty for media server requests");

    return new CameraControlService.CameraControlServiceClient(
      NodeInvoker(ServiceKinds.Media, serverId, serverId));
  }

  /// <summary>True when the factory forwards this Node service through the link instead of
  /// calling the same app id on the local Dapr contour.</summary>
  public bool IsNodeForwarded(string serviceKind, string appId, string? serverId) =>
    invokers.IsForwarded(ServiceTarget.Node(serviceKind, appId, serverId));

  public bool IsMediaForwarded(string? serverId) =>
    !string.IsNullOrWhiteSpace(serverId) &&
    IsNodeForwarded(ServiceKinds.Media, serverId, serverId);

  /// <summary>The fixed app id of a Node's VmsSingleton, which hosts the live-session executor.</summary>
  public const string NodeLiveAppId = "vmssingleton";

  /// <summary>True when WHEP sessions for cameras on this owner node are executed by the Node
  /// through the authenticated link rather than by the local direct fallback.</summary>
  public bool IsLiveForwarded(string? ownerServerId) =>
    !string.IsNullOrWhiteSpace(ownerServerId) &&
    IsNodeForwarded(ServiceKinds.Live, NodeLiveAppId, ownerServerId);

  public Vms.Live.LiveSessionService.LiveSessionServiceClient GetLiveClient(string? ownerServerId)
  {
    if (string.IsNullOrWhiteSpace(ownerServerId))
      throw new InvalidOperationException("serverId must not be empty for live session requests");
    return new Vms.Live.LiveSessionService.LiveSessionServiceClient(
      NodeInvoker(ServiceKinds.Live, NodeLiveAppId, ownerServerId));
  }

  // ONVIF only reaches a camera from its own node's subnet, so a PTZ or snapshot call has to go to
  // the VmsOnvif sitting next to that camera's media server. There is no instance that can serve
  // them all, and no fan-out either: a camera belongs to exactly one node.
  public OnvifService.OnvifServiceClient GetOnvifClient(string? serverId) =>
    new(NodeInvoker(ServiceKinds.Onvif, ResolveOnvifId(serverId), serverId));

  public PtzService.PtzServiceClient GetPtzClient(string? serverId) =>
    new(NodeInvoker(ServiceKinds.Onvif, ResolveOnvifId(serverId), serverId));

  public DeviceIoService.DeviceIoServiceClient GetDeviceIoClient(string? serverId) =>
    new(NodeInvoker(ServiceKinds.Onvif, ResolveOnvifId(serverId), serverId));

  /// For fan-out over AllOnvifIds, where the app id is already known.
  public OnvifService.OnvifServiceClient OnvifClientFor(string onvifId) =>
    new(NodeInvoker(ServiceKinds.Onvif, onvifId, ServerIdForAppId(_serverToOnvif, onvifId)));

  /// The same, for the live device-state stream the monitor holds one connection for.
  public DeviceIoService.DeviceIoServiceClient DeviceIoClientFor(string onvifId) =>
    new(NodeInvoker(ServiceKinds.Onvif, onvifId, ServerIdForAppId(_serverToOnvif, onvifId)));

  /// Every VmsLogger in the deployment: the one next to this gateway plus one per node. Logs are
  /// written to local disk, so an instance only ever sees the machine it runs on and a complete
  /// answer means asking all of them. A Site logger and a Node logger can share the app id
  /// <c>vmslogger</c> and a log path; the target keeps the contour and member identity, so they
  /// are still two sources, not one deduplicated id.
  ///
  /// Deliberately does not throw when the pairing has not loaded yet, unlike the routing helpers
  /// above: this is the log viewer, and VmsCfg being unreachable is one of the things an operator
  /// opens it to investigate. Without the per-node map the answer covers this host only, which is
  /// still the machine holding the logs of whatever failed to answer.
  public IReadOnlyList<LoggerTarget> AllLoggerTargets(string centralLoggerId)
  {
    var targets = new List<LoggerTarget>();
    if (!string.IsNullOrWhiteSpace(centralLoggerId))
      targets.Add(new LoggerTarget(centralLoggerId, IsLocal: true));
    if (_serverToLogger is { } perNode)
    {
      targets.AddRange(perNode
        .Where(pair => !string.IsNullOrWhiteSpace(pair.Value))
        .OrderBy(pair => pair.Key, StringComparer.Ordinal)
        .Select(pair => new LoggerTarget(pair.Value, IsLocal: false, pair.Key)));
    }
    return targets;
  }

  public LogService.LogServiceClient LogClientFor(LoggerTarget target) =>
    target.IsLocal
      ? new(Invoker(target.LoggerId))
      : new(NodeInvoker(ServiceKinds.Logger, target.LoggerId, target.ServerId));

  // For the few operations that are not about one camera: recent-event dumps have to be collected
  // from every node, since each instance only sees its own cameras' events.
  public IReadOnlyCollection<string> AllOnvifIds =>
    (_serverToOnvif ?? throw new ServiceNotReadyException(
      "Configuration service (VmsCfg) has not answered yet — see GET /api/health", _lastInitError))
      .Values.Distinct().ToList();

  // ── Analytics directory (IAnalyticsDirectory) ────────────────────────────────────────────

  /// <summary>Why archive analytics cannot be addressed in this profile, or null when it can.</summary>
  public string? UnavailableReason => _analytics.Unavailable ? _analytics.Reason : null;

  /// <summary>Every registered VmsAnalytics app id, distinct and ordered for deterministic retries.</summary>
  public IReadOnlyList<string> AllAnalyticsIds =>
    UnavailableReason is not null
      ? []
      : (_serverToAnalytics ?? throw new ServiceNotReadyException(
        "Configuration service (VmsCfg) has not answered yet — see GET /api/health", _lastInitError))
        .Values
        .Where(id => !string.IsNullOrWhiteSpace(id))
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .OrderBy(id => id, StringComparer.Ordinal)
        .ToList();

  /// <summary>The analytics app id of a node, or null when that node names none.</summary>
  public string? AnalyticsIdForServer(string? serverId)
  {
    if (UnavailableReason is not null)
      return null;

    var map = _serverToAnalytics ?? throw new ServiceNotReadyException(
      "Configuration service (VmsCfg) has not answered yet — see GET /api/health", _lastInitError);
    if (string.IsNullOrWhiteSpace(serverId))
      return null;
    return map.TryGetValue(serverId, out var analyticsId) && !string.IsNullOrWhiteSpace(analyticsId)
      ? analyticsId
      : null;
  }

  public VmsAnalyticsService.VmsAnalyticsServiceClient ClientFor(string analyticsId)
  {
    if (UnavailableReason is { } reason)
      throw new ServiceNotReadyException(reason);
    return new(NodeInvoker(
      ServiceKinds.Analytics, analyticsId, ServerIdForAppId(_serverToAnalytics, analyticsId)));
  }

  private string ResolveOnvifId(string? serverId)
  {
    var map = _serverToOnvif ?? throw new ServiceNotReadyException(
      "Configuration service (VmsCfg) has not answered yet — see GET /api/health", _lastInitError);

    if (string.IsNullOrWhiteSpace(serverId))
      throw new InvalidOperationException("serverId must not be empty for ONVIF client lookup");

    if (!map.TryGetValue(serverId, out var onvifId) || string.IsNullOrWhiteSpace(onvifId))
      throw new InvalidOperationException($"No VmsOnvif paired for server '{serverId}'");

    return onvifId;
  }

  // Same "not ready yet" answer as GetFsClient: every fan-out endpoint (clips, retention events,
  // HLS, FS activity) goes through here, and a bare 500 would hide the reason the whole health
  // mechanism exists to report.
  public IReadOnlyCollection<string> AllFsIds =>
    (_serverToFs ?? throw new ServiceNotReadyException(
      "Configuration service (VmsCfg) has not answered yet — see GET /api/health", _lastInitError))
      .Values
      .Where(id => !string.IsNullOrWhiteSpace(id))
      .Distinct(StringComparer.OrdinalIgnoreCase)
      .OrderBy(id => id, StringComparer.Ordinal)
      .ToList();

  // Queries every FS instance in parallel with a short deadline and returns the results that came
  // back in time together with the sources that did not (errors and instances skipped by cooldown).
  // Callers that merge answers use the failures to report an incomplete result instead of an empty
  // archive. A dead instance fails fast and enters a cooldown so it doesn't cost every subsequent
  // request the full FanOutTimeout; a skipped instance is still reported in Failures.
  /// <summary>
  /// The typed outcome of a failed FS call. NotFound means the source answered "not here" and is
  /// not an outage; InvalidArgument rejected the request; Cancelled is a source-side abort;
  /// everything else is treated as the source being unavailable (and trips its cooldown).
  /// </summary>
  public static FsFanOutFailureKind ClassifyRpcStatus(StatusCode statusCode) => statusCode switch
  {
    StatusCode.NotFound => FsFanOutFailureKind.Absent,
    StatusCode.InvalidArgument => FsFanOutFailureKind.RequestError,
    StatusCode.Cancelled => FsFanOutFailureKind.Cancelled,
    _ => FsFanOutFailureKind.Unavailable,
  };

  /// <summary>Builds a typed failure for a single direct FS call that did not go through fan-out.</summary>
  public static FsFanOutFailure FailureFromRpc(string fsId, RpcException ex) =>
    new(fsId, $"{ex.StatusCode}: {ex.Status.Detail}", ClassifyRpcStatus(ex.StatusCode));

  public async Task<FsFanOutBatch<T>> FanOutFsAsync<T>(
    Func<FsService.FsServiceClient, CallOptions, Task<T>> call, CancellationToken ct)
  {
    var all = AllFsIds;
    var failures = new List<FsFanOutFailure>();
    var candidates = new List<string>();
    foreach (var id in all)
    {
      if (_unreachableSince.TryGetValue(id, out var since) && DateTime.UtcNow - since < UnreachableCooldown)
        failures.Add(new FsFanOutFailure(id, "cooldown after a recent failure", FsFanOutFailureKind.SkippedByCooldown));
      else
        candidates.Add(id);
    }
    // Never let the cooldown filter everything out — if all instances are marked, probe them all.
    if (candidates.Count == 0)
    {
      failures.Clear();
      candidates = all.ToList();
    }

    var options = new CallOptions(deadline: DateTime.UtcNow.Add(FanOutTimeout), cancellationToken: ct);
    var tasks = candidates.Select(async fsId =>
    {
      var serverId = ServerIdsForFs(fsId).FirstOrDefault();
      var client = new FsService.FsServiceClient(
        NodeInvoker(ServiceKinds.Fs, fsId, serverId));
      try
      {
        var value = await call(client, options);
        _unreachableSince.TryRemove(fsId, out _);
        return (Result: new FsFanOutResult<T>(fsId, client, value, serverId),
          Failure: (FsFanOutFailure?)null);
      }
      catch (RpcException ex) when (ct.IsCancellationRequested)
      {
        // The caller aborted: that is not a source failure and must neither mark it unreachable
        // nor turn into an incomplete page. Propagate cancellation instead.
        throw new OperationCanceledException("FS fan-out cancelled", ex, ct);
      }
      catch (RpcException ex)
      {
        var kind = ClassifyRpcStatus(ex.StatusCode);
        // NotFound is a legitimate "not on this instance" answer, Cancelled means the source
        // aborted, and InvalidArgument is a bad-request (client) error — none indicate an outage,
        // so they don't trip the cooldown (a single malformed id must not suppress an instance
        // for everyone).
        if (kind == FsFanOutFailureKind.Unavailable)
        {
          var firstFailure = !_unreachableSince.ContainsKey(fsId);
          _unreachableSince[fsId] = DateTime.UtcNow;
          if (firstFailure)
            logger.LogWarning(
              "FS instance '{FsId}' dropped from fan-out ({Status}) — skipping it for {Cooldown}s; its results are missing from merged responses until it recovers",
              fsId, ex.StatusCode, UnreachableCooldown.TotalSeconds);
        }
        return (Result: (FsFanOutResult<T>?)null,
          Failure: (FsFanOutFailure?)FailureFromRpc(fsId, ex));
      }
      catch (OperationCanceledException) when (ct.IsCancellationRequested)
      {
        throw new OperationCanceledException("FS fan-out cancelled", ct);
      }
      catch (Exception ex)
      {
        var firstFailure = !_unreachableSince.ContainsKey(fsId);
        _unreachableSince[fsId] = DateTime.UtcNow;
        if (firstFailure)
          logger.LogWarning(ex,
            "FS instance '{FsId}' dropped from fan-out — skipping it for {Cooldown}s; its results are missing from merged responses until it recovers",
            fsId, UnreachableCooldown.TotalSeconds);
        return (Result: (FsFanOutResult<T>?)null,
          Failure: (FsFanOutFailure?)new FsFanOutFailure(fsId, ex.Message, FsFanOutFailureKind.Unavailable));
      }
    });

    var outcomes = await Task.WhenAll(tasks);
    var results = outcomes
      .Where(o => o.Result is not null)
      .Select(o => o.Result!)
      .OrderBy(r => r.FsId, StringComparer.Ordinal)
      .ToList();
    failures.AddRange(outcomes.Where(o => o.Failure is not null).Select(o => o.Failure!));
    return new FsFanOutBatch<T>(
      results,
      failures.OrderBy(f => f.FsId, StringComparer.Ordinal).ThenBy(f => f.Reason, StringComparer.Ordinal).ToList());
  }
}
