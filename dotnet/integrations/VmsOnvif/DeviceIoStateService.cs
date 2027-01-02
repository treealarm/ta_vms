using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using OnvifLib;
using web_srv.Types.Actors;

namespace VmsOnvif;

/// <summary>
/// A camera's live device states, opened on behalf of <see cref="DeviceIoStateService"/>. The
/// production implementation wraps OnvifLib's <see cref="DeviceIoStateWatcher"/>; tests supply
/// their own.
/// </summary>
public interface IDeviceIoWatcher : IAsyncDisposable
{
  /// <summary>
  /// Raised for every state the camera reports, Initialized and Changed alike.
  /// </summary>
  event Action<DeviceIoState>? StateChanged;

  /// <summary>
  /// What the camera has said so far. Read after attaching <see cref="StateChanged"/>: a state can
  /// arrive between the subscription opening and the handler being wired up.
  /// </summary>
  IReadOnlyCollection<DeviceIoState> States { get; }
}

/// <summary>
/// Opens the I/O event subscription for one camera. Null when the camera has no event service to
/// host one — a camera without relays or inputs is expected to say nothing here.
/// </summary>
public interface IDeviceIoWatcherFactory
{
  Task<IDeviceIoWatcher?> CreateAsync(CameraConnInfo conn);
}

/// <summary>
/// One part the camera says it has, as its configuration calls it. <paramref name="IdleState"/> is
/// the normal state of the input's contact ("open" or "closed"); null when the camera does not say,
/// and then the contact cannot be computed at all. <paramref name="Mode"/> and
/// <paramref name="DelayMs"/> are a relay's settings and stay empty for a digital input.
/// </summary>
public readonly record struct DeviceDescriptor(
  string Token, string? IdleState, string? Mode = null, int DelayMs = 0)
{
  public static DeviceDescriptor From(OnvifRelayOutput relay) =>
    new(relay.Token, relay.IdleState, relay.Mode, relay.DelayMs);

  public static DeviceDescriptor From(OnvifDigitalInput input) =>
    new(input.Token, input.IdleState);
}

/// <summary>
/// What one part just did, in the terms the rest of the system speaks: a contact for an input, an
/// active coil for a relay. <see cref="Previous"/> is the value of the same field before this
/// transition. A null <see cref="Contact"/> with <see cref="PolarityKnown"/> false is the camera
/// having said the input changed but not which contact that is — it is not guessed.
/// </summary>
public sealed record DeviceEvent(
  string CameraId,
  DeviceIoKind Kind,
  string Token,
  string? Contact,
  bool? Active,
  object? Previous,
  bool PolarityKnown,
  bool Initialized,
  DateTimeOffset ObservedAt,
  string Epoch = "",
  long Seq = 0);

/// <summary>What a part looks like right now, for a device snapshot.</summary>
public readonly record struct DeviceIoSnapshot(
  DeviceIoKind Kind,
  string Token,
  bool LogicalState,
  string? IdleState,
  string? Contact,
  bool Pending);

/// <summary>
/// What the rest of the process may do with the presence cache: report what the camera's
/// configuration says it has, read a list or one part's live state back, and forget a camera the
/// configuration no longer names. Kept apart from the events so discovery, the list catalogue and
/// the capability flags can be exercised without a watcher.
/// </summary>
public interface IDeviceIoPresence
{
  /// <summary>
  /// The version of one of the camera's lists. Read it before asking the camera and hand it back
  /// with the report: a settings write that lands while the read is in flight moves the version,
  /// and the report of the older read is then dropped instead of overwriting what the write
  /// installed.
  /// </summary>
  long ListVersion(string cameraId, DeviceIoKind kind);

  /// <summary>
  /// What one of the camera's I/O lists just looked like, as of <paramref name="readVersion"/>. A
  /// report whose version has moved on is dropped: the camera's configuration has been written
  /// since that read started.
  /// </summary>
  Task ReportDevicesAsync(
    string cameraId, DeviceIoKind kind, IReadOnlyList<DeviceDescriptor> devices, long readVersion);

  DeviceIoSnapshot? TryGetSnapshot(string cameraId, DeviceIoKind kind, string token);

  /// <summary>
  /// The list as last reported, or null when that list has not been read at all — which is not an
  /// empty list, and must not be shown as one.
  /// </summary>
  IReadOnlyList<DeviceDescriptor>? TryGetDevices(string cameraId, DeviceIoKind kind);

  /// <summary>
  /// Brings the camera's subscription in line with the manifest already known, without reading the
  /// camera. A camera with no devices is left unwatched.
  /// </summary>
  Task EnsureWatchingAsync(string cameraId);

  /// <summary>
  /// The camera accepted a settings write: its list, if it was read, now holds this descriptor and
  /// moves its version, so a read started earlier cannot undo the write. A changed idle state
  /// republishes the part's contact at once.
  /// </summary>
  Task RecordSettingsAsync(string cameraId, DeviceIoKind kind, DeviceDescriptor device);

  /// <summary>
  /// Forgets every camera outside the configuration — its presence, subscription and pending
  /// commands. A camera that is still configured but happens to be unreadable is not forgotten.
  /// </summary>
  Task ForgetCamerasNotIn(IReadOnlySet<string> cameras);
}

/// <summary>
/// Asks a camera to drive one relay. The state service repeats a command until the camera's own
/// report confirms it; the settings service is what actually speaks ONVIF.
/// </summary>
public interface IRelayCommander
{
  Task SetRelayOutputStateAsync(string cameraId, string token, bool active, CancellationToken ct);
}

/// <summary>
/// Keeps the live state of every camera's relays and digital inputs, as the camera reports it.
/// </summary>
/// <remarks>
/// ONVIF has no getter for either state: the relays and inputs return configuration, and the state
/// itself travels as <c>Device/Trigger</c> property events. Subscribing replays the current state
/// as <c>Initialized</c>; changes arrive as <c>Changed</c>. This service turns that stream into a
/// cache the gRPC layer can read synchronously, and into <see cref="DeviceEventRaised"/> — one
/// message per transition, which is what the map subscribes to.
/// <para>
/// A subscription is opened the first time the camera is seen to have relays or inputs, and closed
/// once both lists are empty again. The two lists are read by separate calls, so each is remembered
/// on its own: a camera reporting three relays and no inputs must not have its watcher closed by
/// the inputs report that follows.
/// </para>
/// <para>
/// The contact of an input is computed from its logical state and the idle state its configuration
/// declares: <c>closed = idle == "open" ? logical : !logical</c>. When the idle state is unknown the
/// event says so (<c>polarity_known=false</c>) and carries no contact, rather than guessing one.
/// </para>
/// </remarks>
public sealed class DeviceIoStateService : IAsyncDisposable, IDeviceIoPresence
{
  /// <summary>Rapid flapping of one contact is one event, not a burst.</summary>
  public static readonly TimeSpan Debounce = TimeSpan.FromMilliseconds(200);

  // A command the camera has not confirmed is repeated on this interval...
  public static readonly TimeSpan RetryInterval = TimeSpan.FromSeconds(2);
  // ...until this long after it was first sent, or after this many attempts.
  public static readonly TimeSpan ConfirmTimeout = TimeSpan.FromSeconds(20);
  public const int MaxAttempts = 10;
  // A monostable relay drops on the camera's own clock; the wish must outlive that drop by a
  // margin, so the drop itself is never mistaken for a refusal to obey.
  public static readonly TimeSpan MonostableGrace = TimeSpan.FromSeconds(2);

  // Lazy so concurrent reports for one camera open exactly one subscription: ConcurrentDictionary
  // may build several candidates, but only the stored one is ever started.
  private readonly ConcurrentDictionary<string, Lazy<Task<Watch?>>> _watchers = new();
  private readonly ConcurrentDictionary<string, DevicePresence> _presence = new();

  public DeviceIoStateService(
    ICameraConnectionSource connections,
    IDeviceIoWatcherFactory factory,
    IRelayCommander commander,
    TimeProvider time,
    ILogger<DeviceIoStateService> logger,
    DeviceEventSequencer? sequencer = null,
    IDeviceTransitionRecorder? transitions = null)
  {
    _connections = connections;
    _factory = factory;
    _commander = commander;
    _time = time;
    _logger = logger;
    _sequencer = sequencer ?? new DeviceEventSequencer();
    _transitions = transitions ?? new NullDeviceTransitionRecorder();
  }

  private readonly ICameraConnectionSource _connections;
  private readonly IDeviceIoWatcherFactory _factory;
  private readonly IRelayCommander _commander;
  private readonly TimeProvider _time;
  private readonly ILogger<DeviceIoStateService> _logger;
  private readonly DeviceEventSequencer _sequencer;
  private readonly IDeviceTransitionRecorder _transitions;

  /// <summary>The epoch every event of this process carries.</summary>
  public string Epoch => _sequencer.Epoch;

  private DateTimeOffset Now => _time.GetUtcNow();

  /// <summary>One transition of one part, ready to be published.</summary>
  public event Action<DeviceEvent>? DeviceEventRaised;

  /// <summary>
  /// The last logical state the camera reported for one device, or null when it has said nothing
  /// yet — which is not the same as "inactive", and must not be shown as such.
  /// </summary>
  public bool? TryGetLogicalState(string cameraId, DeviceIoKind kind, string token)
  {
    if (!_watchers.TryGetValue(cameraId, out var lazy) || !lazy.IsValueCreated)
      return null;
    return lazy.Value is { IsCompletedSuccessfully: true } started
      && started.Result is { } watch
      && watch.TryGet(kind, token, out var state)
        ? state.LogicalState
        : null;
  }

  public DeviceIoSnapshot? TryGetSnapshot(string cameraId, DeviceIoKind kind, string token)
  {
    if (!_watchers.TryGetValue(cameraId, out var lazy) || !lazy.IsValueCreated)
      return null;
    if (lazy.Value is not { IsCompletedSuccessfully: true } started
        || started.Result is not { } watch
        || !watch.TryGet(kind, token, out var state))
      return null;

    var idleState = IdleStateFor(cameraId, kind, token);
    return new DeviceIoSnapshot(
      kind,
      token,
      state.LogicalState,
      idleState,
      kind == DeviceIoKind.DigitalInput ? Contact(idleState, state.LogicalState) : null,
      watch.IsPending(kind, token));
  }

  /// <summary>
  /// A relay command was accepted: record it as the operator's wish and announce it now. ONVIF has
  /// no getter for a relay's state, and a camera may report the change only when its event
  /// subscription next delivers one — a minute on some devices. Until the camera confirms it, the
  /// wish is what every reader shows; the camera's report then takes over.
  /// </summary>
  public async Task SetDesiredStateAsync(
    string cameraId, DeviceIoKind kind, string token, bool logical, TimeSpan lifetime)
  {
    // A part the camera's own list does not name is a caller's mistake, not a relay: recording a
    // wish for it would put a state in front of the screens for something that does not exist.
    if (!_presence.TryGetValue(cameraId, out var presence) || presence.Find(kind, token) is null)
    {
      _logger.LogDebug(
        "No wish for camera {CameraId} {Kind}/{Token}: the camera's list does not name it",
        cameraId, kind, token);
      return;
    }
    if (!_watchers.TryGetValue(cameraId, out var lazy) || !lazy.IsValueCreated)
    {
      _logger.LogDebug(
        "No wish for camera {CameraId} {Kind}/{Token}: no subscription to confirm it on",
        cameraId, kind, token);
      return;
    }

    Watch? watch;
    try { watch = await lazy.Value; }
    catch { return; }

    watch?.SetDesiredState(kind, token, logical, lifetime);
  }

  /// <summary>
  /// Repeats every unconfirmed command, and gives up on one the camera has had long enough to
  /// obey: the camera's own report is published again, so the screens stop showing a wish that
  /// never came true.
  /// </summary>
  public async Task RetryPendingAsync(CancellationToken ct)
  {
    foreach (var (cameraId, lazy) in _watchers)
    {
      if (!lazy.IsValueCreated || ct.IsCancellationRequested)
        continue;

      Watch? watch;
      try { watch = await lazy.Value; }
      catch { continue; }
      if (watch is null)
        continue;

      watch.RetryPendingRecords();

      foreach (var (key, desired) in watch.DesiredEntries())
      {
        if (ct.IsCancellationRequested)
          return;

        var now = Now;
        if (now - desired.FirstSent >= desired.Lifetime || desired.Attempts >= MaxAttempts)
        {
          _logger.LogWarning(
            "Camera {CameraId} did not confirm relay {Token} after {Attempts} attempt(s); showing its own state",
            cameraId, key.Token, desired.Attempts);
          watch.GiveUp(key);
          continue;
        }

        if (now - desired.LastSent < RetryInterval)
          continue;

        watch.MarkRetried(key, now);
        try
        {
          await _commander.SetRelayOutputStateAsync(cameraId, key.Token, desired.Logical, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
          return;
        }
        catch (Exception ex)
        {
          _logger.LogWarning(ex,
            "Repeating relay {Token} of camera {CameraId} failed", key.Token, cameraId);
        }
      }
    }
  }

  /// <summary>
  /// Every part this process has a state for, for a stream that starts now. A part the camera has
  /// not reported yet is absent: the subscription's Initialized replay follows and fills it in.
  /// </summary>
  public IEnumerable<(string CameraId, DeviceIoSnapshot Snapshot)> Snapshots()
  {
    foreach (var (cameraId, presence) in _presence)
      foreach (var (kind, descriptor) in presence.All())
        if (TryGetSnapshot(cameraId, kind, descriptor.Token) is { } snapshot)
          yield return (cameraId, snapshot);
  }

  public long ListVersion(string cameraId, DeviceIoKind kind) =>
    _presence.TryGetValue(cameraId, out var presence) ? presence.VersionOf(kind) : 0;

  public IReadOnlyList<DeviceDescriptor>? TryGetDevices(string cameraId, DeviceIoKind kind) =>
    _presence.TryGetValue(cameraId, out var presence) ? presence.Get(kind) : null;

  /// <summary>
  /// Brings a camera's subscription in line with what the presence already says it has, without
  /// reading the camera and without restating the manifest. Serving the list from the cache is
  /// what used to open the subscription as a side effect of a settings read; this is that job now.
  /// </summary>
  public async Task EnsureWatchingAsync(string cameraId)
  {
    if (_presence.TryGetValue(cameraId, out var presence) && presence.HasDevices)
      await EnsureWatchingCoreAsync(cameraId);
  }

  /// <summary>
  /// Records settings the camera accepted, without a camera read: the list, if it was read, now
  /// holds this descriptor and its version moves in the same atomic step, so a read that started
  /// before the write cannot come back and install the configuration the camera no longer has. A
  /// changed idle state republishes the part's contact through the ordinary path, because the
  /// meaning of the logical state the camera already reported has changed.
  /// </summary>
  public async Task RecordSettingsAsync(string cameraId, DeviceIoKind kind, DeviceDescriptor device)
  {
    try
    {
      DevicePresence? before = null;
      var presence = _presence.AddOrUpdate(
        cameraId,
        _ => DevicePresence.First(kind, devices: null, version: 1),
        (_, known) =>
        {
          before = known;
          return known.WithDevice(kind, device);
        });

      if (presence.HasDevices)
        await EnsureWatchingCoreAsync(cameraId);

      if (before is not null)
        await RaisePolarityChangesAsync(cameraId, kind, [device], before.For(kind));
    }
    catch (Exception ex)
    {
      // The camera has already accepted the write; a cache that cannot take it must not turn that
      // into a failed command.
      _logger.LogWarning(ex, "Recording camera {CameraId}'s device settings failed", cameraId);
    }
  }

  /// <summary>
  /// Forgets every camera the configuration no longer names. The sweep runs this on the cameras it
  /// lists, so a removed camera does not leave its presence and subscription behind for the life of
  /// the process.
  /// </summary>
  public async Task ForgetCamerasNotIn(IReadOnlySet<string> cameras)
  {
    var known = _presence.Keys.Concat(_watchers.Keys)
      .Distinct(StringComparer.Ordinal)
      .Where(id => !cameras.Contains(id))
      .ToArray();

    foreach (var cameraId in known)
      await ForgetAsync(cameraId);
  }

  /// <summary>
  /// Records what one of the camera's I/O lists just looked like as of <paramref name="readVersion"/>
  /// and brings its subscription in line: opened when the camera has any device, closed once both
  /// lists have been read and are empty. A report started before a settings write is dropped — the
  /// write has already installed the configuration the camera has now. A changed idle state
  /// recomputes the contact at once, without waiting for the next heartbeat. Never throws — its
  /// callers are settings reads and discovery, of which live values are an extra.
  /// </summary>
  public async Task ReportDevicesAsync(
    string cameraId, DeviceIoKind kind, IReadOnlyList<DeviceDescriptor> devices, long readVersion)
  {
    try
    {
      // A watcher that was already there holds a logical state read under the old idle state; a
      // watcher opened by this very report is initialized under the new one and needs no correction.
      var hadWatcher = _watchers.ContainsKey(cameraId);

      DevicePresence? before = null;
      var presence = _presence.AddOrUpdate(
        cameraId,
        _ => DevicePresence.First(kind, devices, readVersion),
        (_, known) =>
        {
          before = known;
          // The version and the list move together: checking beforehand would leave a window in
          // which a settings write lands between the check and the store.
          return known.VersionOf(kind) == readVersion
            ? known.With(kind, devices, readVersion)
            : known;
        });

      // The update delegate returning what it was given means the report lost to a settings write.
      var accepted = before is null || !ReferenceEquals(presence, before);

      if (presence.HasDevices)
        await EnsureWatchingCoreAsync(cameraId);
      else if (presence.IsEmpty)
      {
        // Both lists were read and are empty: the camera has no I/O. The subscription goes, the
        // manifest stays — the empty answer is a device fact, and forgetting it would make every
        // later open read the camera again to learn the same nothing.
        await DropSubscriptionAsync(cameraId);
        return;
      }

      if (accepted && hadWatcher && before is not null)
        await RaisePolarityChangesAsync(cameraId, kind, devices, before.For(kind));
    }
    catch (Exception ex)
    {
      _logger.LogWarning(ex, "Bringing camera {CameraId}'s device I/O subscription in line failed", cameraId);
    }
  }

  private async Task RaisePolarityChangesAsync(
    string cameraId,
    DeviceIoKind kind,
    IReadOnlyList<DeviceDescriptor> current,
    IReadOnlyList<DeviceDescriptor> previous)
  {
    if (previous.Count == 0 || !_watchers.TryGetValue(cameraId, out var lazy) || !lazy.IsValueCreated)
      return;

    Watch? watch;
    try { watch = await lazy.Value; }
    catch { return; }
    if (watch is null)
      return;

    foreach (var descriptor in current)
    {
      var old = previous.FirstOrDefault(x => string.Equals(x.Token, descriptor.Token, StringComparison.Ordinal));
      if (old.Token is null)
        continue;
      if (string.Equals(old.IdleState, descriptor.IdleState, StringComparison.OrdinalIgnoreCase))
        continue;

      watch.RaisePolarityChanged(kind, descriptor.Token, old.IdleState);
    }
  }

  private async Task EnsureWatchingCoreAsync(string cameraId)
  {
    var lazy = _watchers.GetOrAdd(cameraId, id => new Lazy<Task<Watch?>>(() => StartAsync(id)));

    Watch? watch;
    try { watch = await lazy.Value; }
    catch { watch = null; }

    // A camera with no event service, or one that could not be reached, is left unremembered so a
    // later poll tries again instead of caching the failure forever.
    if (watch is null)
    {
      _watchers.TryRemove(new KeyValuePair<string, Lazy<Task<Watch?>>>(cameraId, lazy));
      return;
    }

    // A ForgetAsync may have run while this subscription was being opened, and the entry it removed
    // is not put back by the read above. Nothing would ever dispose what was just started, and its
    // receive loop would keep holding a pull point on the camera for the life of the process.
    if (!_watchers.TryGetValue(cameraId, out var current) || !ReferenceEquals(current, lazy))
      await watch.DisposeAsync();
  }

  private async Task<Watch?> StartAsync(string cameraId)
  {
    try
    {
      var data = await _connections.GetAsync(cameraId, CancellationToken.None);
      if (data?.Conn is not { } conn)
        return null;

      var watcher = await _factory.CreateAsync(conn);
      if (watcher is null)
        return null;

      _logger.LogInformation("Watching ONVIF device I/O state for camera {CameraId}", cameraId);
      return new Watch(this, cameraId, watcher);
    }
    catch (Exception ex)
    {
      _logger.LogWarning(ex, "Opening camera {CameraId}'s ONVIF device I/O subscription failed", cameraId);
      return null;
    }
  }

  /// <summary>
  /// Drops the camera's subscription and everything remembered about it: its I/O is gone.
  /// <para>
  /// The parts are not announced as absent: a dropped subscription is not a device fact. The next
  /// discovery sweep publishes the manifest, and that is the only statement allowed to say a part
  /// is gone.
  /// </para>
  /// </summary>
  public Task ForgetAsync(string cameraId) => ForgetCoreAsync(cameraId, keepParts: false);

  /// <summary>
  /// The camera's configuration changed: the subscription may hold an old address or credential,
  /// so it goes, while the parts and their idle states stay. Those are configuration too, and
  /// dropping them would leave every input event without a polarity — the map drops such an event
  /// — until a settings read or the discovery sweep restated the manifest, minutes later. A changed
  /// idle state is applied by the next settings read, which reports the new one.
  /// </summary>
  public Task ForgetSubscriptionAsync(string cameraId) => DropSubscriptionAsync(cameraId);

  /// <summary>Drops the subscription and keeps everything remembered about the camera's I/O.</summary>
  private Task DropSubscriptionAsync(string cameraId) => ForgetCoreAsync(cameraId, keepParts: true);

  private async Task ForgetCoreAsync(string cameraId, bool keepParts)
  {
    if (!keepParts)
      _presence.TryRemove(cameraId, out _);

    if (!_watchers.TryRemove(cameraId, out var lazy) || !lazy.IsValueCreated)
      return;

    try
    {
      if (await lazy.Value is { } watch)
      {
        await watch.DisposeAsync();
        _logger.LogInformation("Stopped watching ONVIF device I/O state for camera {CameraId}", cameraId);
      }
    }
    catch (Exception ex)
    {
      _logger.LogWarning(ex, "Closing camera {CameraId}'s ONVIF device I/O subscription failed", cameraId);
    }
  }

  /// <summary>
  /// Drops every subscription — a change that names no camera may have moved or reconfigured any of
  /// them. Nothing is announced: discovery re-establishes each camera's manifest on its next sweep.
  /// </summary>
  public async Task ForgetAllAsync()
  {
    _presence.Clear();
    foreach (var cameraId in _watchers.Keys.ToArray())
      await ForgetAsync(cameraId);
  }

  public async ValueTask DisposeAsync()
  {
    foreach (var cameraId in _watchers.Keys.ToArray())
    {
      if (!_watchers.TryRemove(cameraId, out var lazy) || !lazy.IsValueCreated)
        continue;
      try
      {
        if (await lazy.Value is { } watch)
          await watch.DisposeAsync();
      }
      catch (Exception ex)
      {
        _logger.LogWarning(ex, "Closing camera {CameraId}'s ONVIF device I/O subscription failed", cameraId);
      }
    }
  }

  private string? IdleStateFor(string cameraId, DeviceIoKind kind, string token) =>
    _presence.TryGetValue(cameraId, out var presence)
      ? presence.Find(kind, token)?.IdleState
      : null;

  // contact_closed = (idle_state == 'open') ? logical : !logical. This is the whole polarity rule,
  // and it lives in one place: the map never re-derives it.
  private static string? Contact(string? idleState, bool logical)
  {
    if (idleState is null)
      return null;

    var closed = string.Equals(idleState, "open", StringComparison.OrdinalIgnoreCase)
      ? logical
      : !logical;
    return closed ? "closed" : "open";
  }

  /// <summary>One camera's subscription and the states it has reported so far.</summary>
  private sealed class Watch : IAsyncDisposable
  {
    private readonly DeviceIoStateService _owner;
    private readonly string _cameraId;
    private readonly IDeviceIoWatcher _watcher;
    // What the camera itself last said. Nothing else writes here: a command is a wish, not a
    // report, and mixing the two is what let a late event undo the operator's switch.
    private readonly ConcurrentDictionary<(DeviceIoKind Kind, string Token), DeviceIoState> _reported = new();
    // What the operator asked a relay to be, until the camera confirms it or the wish expires.
    private readonly ConcurrentDictionary<(DeviceIoKind Kind, string Token), Desired> _desired = new();
    private readonly ConcurrentDictionary<(DeviceIoKind Kind, string Token), Published> _published = new();
    private readonly ConcurrentDictionary<(DeviceIoKind Kind, string Token), CancellationTokenSource> _debounce = new();
    private readonly object _gate = new();

    public Watch(DeviceIoStateService owner, string cameraId, IDeviceIoWatcher watcher)
    {
      _owner = owner;
      _cameraId = cameraId;
      _watcher = watcher;
      _watcher.StateChanged += OnStateChanged;
      // The Initialized replay can arrive before the handler above is attached; those states are
      // still the camera's current word, so they are announced like any other. A transition that
      // happened while the subscription was being rebuilt would otherwise never reach the map,
      // which would keep the old contact until the part next changed.
      foreach (var state in _watcher.States)
      {
        _reported[(state.Kind, state.Token)] = state;
        Publish(state.Kind, state.Token, initialized: true);
      }
    }

    /// <summary>
    /// What the screens show: the wish while one is unconfirmed, the camera's report otherwise.
    /// False when the camera has never said anything about the part.
    /// </summary>
    public bool TryGet(DeviceIoKind kind, string token, [NotNullWhen(true)] out DeviceIoState? state)
    {
      if (!_reported.TryGetValue((kind, token), out var reported))
      {
        state = null;
        return false;
      }

      state = _desired.TryGetValue((kind, token), out var desired)
        ? reported with { LogicalState = desired.Logical }
        : reported;
      return true;
    }

    public bool IsPending(DeviceIoKind kind, string token) => _desired.ContainsKey((kind, token));

    private void OnStateChanged(DeviceIoState state)
    {
      var key = (state.Kind, state.Token);
      _reported[key] = state;

      if (string.Equals(state.PropertyOperation, "Initialized", StringComparison.OrdinalIgnoreCase))
      {
        Publish(state.Kind, state.Token, initialized: true);
        return;
      }

      if (_desired.TryGetValue(key, out var desired))
      {
        if (desired.Logical == state.LogicalState)
        {
          // The camera confirmed the command: the wish has done its work, and from now on the
          // camera's own report is what the screens show.
          _desired.TryRemove(key, out _);
          Publish(state.Kind, state.Token, initialized: false);
          return;
        }

        // The camera reporting the other value is not a change of mind: the event may be older
        // than the command (the subscription delivers on its own schedule), and the wish stands
        // until it is confirmed or expires.
        return;
      }

      // A repeat of the value the map already has is not a transition and costs nothing; the
      // subscription does replay the current value on reconnect.
      if (_published.TryGetValue(key, out var published) && published.Logical == state.LogicalState)
        return;

      DebouncePublish(state.Kind, state.Token);
    }

    /// <summary>
    /// The operator set a relay: what it was told to be is what the screens show until the camera
    /// reports that state. A relay the camera has never reported has no baseline to confirm
    /// against, so the command is published once and not kept.
    /// </summary>
    public void SetDesiredState(DeviceIoKind kind, string token, bool logical, TimeSpan lifetime)
    {
      var key = (kind, token);
      var now = _owner.Now;

      // A camera that has never reported this relay still needs the wish held: the subscription a
      // command opens replays an Initialized snapshot taken *before* the command, and publishing
      // the command once lets that replay overwrite it — the switch comes back on right after
      // being switched off. The commanded value stands in as the provisional report, so a camera
      // that never says anything keeps it when the wish expires rather than rolling back.
      if (!_reported.ContainsKey(key))
        _reported[key] = new DeviceIoState(kind, token, logical, null, "Changed", now);

      _desired[key] = new Desired(logical, now, now, Attempts: 1, lifetime);
      _owner._logger.LogDebug(
        "Relay {Token} of camera {CameraId}: wish {Logical} waits for the camera",
        token, _cameraId, logical);
      Publish(kind, token, initialized: false);
    }

    /// <summary>The unconfirmed wishes, for the retry sweep.</summary>
    public IReadOnlyList<((DeviceIoKind Kind, string Token) Key, Desired Value)> DesiredEntries() =>
      _desired.Select(pair => (pair.Key, pair.Value)).ToList();

    /// <summary>Another attempt is about to be made; the clock restarts from now.</summary>
    public void MarkRetried((DeviceIoKind Kind, string Token) key, DateTimeOffset now)
    {
      if (_desired.TryGetValue(key, out var desired))
        _desired[key] = desired with { LastSent = now, Attempts = desired.Attempts + 1 };
    }

    /// <summary>The camera had long enough: drop the wish and show the camera's own state.</summary>
    public void GiveUp((DeviceIoKind Kind, string Token) key)
    {
      if (_desired.TryRemove(key, out _))
        Publish(key.Kind, key.Token, initialized: false);
    }

    // Flapping contacts are debounced per part: the last value within the window is what the map
    // sees. Initialized is not debounced — it is the opening snapshot, not a transition.
    private void DebouncePublish(DeviceIoKind kind, string token)
    {
      var key = (kind, token);
      if (_debounce.TryRemove(key, out var previous))
        previous.Cancel();

      var cts = new CancellationTokenSource();
      _debounce[key] = cts;

      _ = Task.Run(async () =>
      {
        try
        {
          await Task.Delay(Debounce, cts.Token);
        }
        catch (OperationCanceledException)
        {
          return;
        }

        _debounce.TryRemove(new KeyValuePair<(DeviceIoKind, string), CancellationTokenSource>(key, cts));
        if (!_reported.ContainsKey(key))
          return;

        Publish(kind, token, initialized: false);
        cts.Dispose();
      });
    }

    /// <summary>
    /// The camera's idle-state setting changed while the watcher holds its logical state. The
    /// contact is a different value for the same logical state from now on, so the map is told at
    /// once — waiting for the next heartbeat would leave the alarm computed by the old polarity.
    /// </summary>
    public void RaisePolarityChanged(DeviceIoKind kind, string token, string? previousIdleState)
    {
      if (!_reported.TryGetValue((kind, token), out var state))
        return;

      var newContact = Contact(_owner.IdleStateFor(_cameraId, kind, token), state.LogicalState);
      var oldContact = Contact(previousIdleState, state.LogicalState);
      if (string.Equals(newContact, oldContact, StringComparison.Ordinal))
        return;

      var key = (kind, token);
      _published.TryGetValue(key, out var published);
      Publish(kind, token, initialized: false, previous: oldContact ?? published?.Value);
    }

    private void Publish(
      DeviceIoKind kind,
      string token,
      bool initialized,
      object? previous = null)
    {
      if (!_reported.TryGetValue((kind, token), out var reported))
        return;

      // The wish, when there is one, is what the screens show; the camera's report is the
      // fallback. This is the one place the two are put together, so every reader sees the same
      // value by construction.
      var desired = _desired.TryGetValue((kind, token), out var wish) ? wish : null;
      var logical = desired?.Logical ?? reported.LogicalState;
      var pending = desired is not null;

      var idleState = _owner.IdleStateFor(_cameraId, kind, token);
      var contact = kind == DeviceIoKind.DigitalInput ? Contact(idleState, logical) : null;
      var active = kind == DeviceIoKind.Relay ? logical : (bool?)null;
      var value = (object?)contact ?? active;

      var key = (kind, token);
      _published.TryGetValue(key, out var published);

      lock (_gate)
      {
        // A transition to the value already published is not a transition. A change of `pending`
        // is the exception even when the value stays: the SSE stream must hear that the wish was
        // confirmed (or given up), or the "waiting for the camera" mark would never clear. A
        // polarity change is another: its caller passes an explicit `previous` that differs.
        if (!initialized && published is not null && published.Logical == logical
            && Equals(published.Value, value) && published.Pending == pending)
        {
          return;
        }

        var previousValue = previous ?? published?.Value;
        var (epoch, seq) = _owner._sequencer.Next(_cameraId, kind, token);
        var evt = new DeviceEvent(
          _cameraId,
          kind,
          token,
          contact,
          active,
          previousValue,
          PolarityKnown: kind == DeviceIoKind.Relay || idleState is not null,
          initialized,
          _owner.Now,
          epoch,
          seq);
        var next = new Published(logical, value, pending);

        // The transition is made durable before it is marked as published and before the
        // publisher's bounded queue can drop it (plan 47e §3.1). A failed record leaves both
        // unchanged: the retry sweep repeats the same fact key.
        if (!_owner._transitions.TryRecord(evt))
        {
          _pendingRecord[key] = new PendingRecord(evt, next);
          return;
        }

        _pendingRecord.TryRemove(key, out _);
        _published[key] = next;
        _owner.DeviceEventRaised?.Invoke(evt);
      }
    }

    /// <summary>Retries transitions the journal did not confirm, keeping their original key.</summary>
    public void RetryPendingRecords()
    {
      foreach (var (key, pending) in _pendingRecord)
      {
        lock (_gate)
        {
          if (!_pendingRecord.TryGetValue(key, out var current) || !ReferenceEquals(current, pending))
            continue;
          if (!_owner._transitions.TryRecord(pending.Event))
            continue;
          _pendingRecord.TryRemove(key, out _);
          _published[key] = pending.Published;
          _owner.DeviceEventRaised?.Invoke(pending.Event);
        }
      }
    }

    public ValueTask DisposeAsync()
    {
      _watcher.StateChanged -= OnStateChanged;
      foreach (var cts in _debounce.Values)
        cts.Cancel();
      _debounce.Clear();
      _reported.Clear();
      _desired.Clear();
      _published.Clear();
      return _watcher.DisposeAsync();
    }

    private sealed record Published(bool Logical, object? Value, bool Pending);

    private sealed record PendingRecord(DeviceEvent Event, Published Published);

    private readonly ConcurrentDictionary<(DeviceIoKind Kind, string Token), PendingRecord>
      _pendingRecord = new();

    /// <summary>A relay command that has not been confirmed yet.</summary>
    public sealed record Desired(
      bool Logical,
      DateTimeOffset FirstSent,
      DateTimeOffset LastSent,
      int Attempts,
      TimeSpan Lifetime);
  }

  /// <summary>
  /// What each of a camera's two I/O lists last reported, and the version it was reported under. A
  /// null list means "not read yet": the calls that read them are independent, and only when both
  /// have been read and are empty does the camera really have no I/O.
  /// </summary>
  private sealed record DevicePresence(
    IReadOnlyList<DeviceDescriptor>? Relays,
    long RelayVersion,
    IReadOnlyList<DeviceDescriptor>? Inputs,
    long InputVersion)
  {
    /// <summary>A first entry — possibly with one list still unread, when a settings write is the
    /// first thing this process learns about the camera.</summary>
    public static DevicePresence First(
      DeviceIoKind kind, IReadOnlyList<DeviceDescriptor>? devices, long version) =>
      kind == DeviceIoKind.Relay
        ? new(devices, version, null, 0)
        : new(null, 0, devices, version);

    public DevicePresence With(DeviceIoKind kind, IReadOnlyList<DeviceDescriptor> devices, long version) =>
      kind == DeviceIoKind.Relay
        ? this with { Relays = devices, RelayVersion = version }
        : this with { Inputs = devices, InputVersion = version };

    /// <summary>
    /// The camera accepted a settings write for one part: its list, if it was read, holds this
    /// descriptor from now on, and the list's version moves so an older read cannot undo it.
    /// </summary>
    public DevicePresence WithDevice(DeviceIoKind kind, DeviceDescriptor device)
    {
      var version = VersionOf(kind) + 1;
      var devices = Get(kind);
      if (devices is null)
      {
        return kind == DeviceIoKind.Relay
          ? this with { RelayVersion = version }
          : this with { InputVersion = version };
      }

      var updated = devices
        .Select(d => string.Equals(d.Token, device.Token, StringComparison.Ordinal) ? device : d)
        .ToList();
      return With(kind, updated, version);
    }

    public IReadOnlyList<DeviceDescriptor>? Get(DeviceIoKind kind) =>
      kind == DeviceIoKind.Relay ? Relays : Inputs;

    public long VersionOf(DeviceIoKind kind) =>
      kind == DeviceIoKind.Relay ? RelayVersion : InputVersion;

    public IReadOnlyList<DeviceDescriptor> For(DeviceIoKind kind) =>
      Get(kind) ?? [];

    public DeviceDescriptor? Find(DeviceIoKind kind, string token)
    {
      foreach (var descriptor in For(kind))
      {
        if (string.Equals(descriptor.Token, token, StringComparison.Ordinal))
          return descriptor;
      }
      return null;
    }

    public IReadOnlyList<(DeviceIoKind Kind, DeviceDescriptor Descriptor)> All()
    {
      var result = new List<(DeviceIoKind, DeviceDescriptor)>();
      foreach (var descriptor in Relays ?? [])
        result.Add((DeviceIoKind.Relay, descriptor));
      foreach (var descriptor in Inputs ?? [])
        result.Add((DeviceIoKind.DigitalInput, descriptor));
      return result;
    }

    public bool HasDevices => Relays is { Count: > 0 } || Inputs is { Count: > 0 };

    public bool IsEmpty => Relays is { Count: 0 } && Inputs is { Count: 0 };
  }
}
