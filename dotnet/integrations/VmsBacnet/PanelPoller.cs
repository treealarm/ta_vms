using System.Collections.Concurrent;
using VmsBacnet.Bacnet;
using VmsIntegration.Contracts;

namespace VmsBacnet;

/// <summary>
/// Polls the panels the catalog currently holds and publishes one complete snapshot per panel per
/// cycle. Three consecutive failed reads mark a panel unreachable; that transition is published
/// once, and a successful read publishes again and resets the series. A panel whose configuration
/// changed while it was being read is not published at all: the new configuration starts its own
/// series, and the old one must not touch the map.
/// </summary>
/// <remarks>
/// A failed delivery is not a failed panel: the broker being away says nothing about the equipment,
/// so it never moves the reachability counter. The transition it was carrying is retried next
/// cycle until it lands, because "once" means once delivered, not once attempted.
/// </remarks>
public sealed class PanelPoller : BackgroundService
{
  public const int FailureThreshold = 3;

  private readonly PanelCatalog _catalog;
  private readonly IBacnetPanelClient _client;
  private readonly IDeviceStatePublisher _publisher;
  private readonly TimeSpan _interval;
  private readonly ILogger<PanelPoller> _logger;

  private readonly Dictionary<(string DeviceId, string Generation, ulong Revision), int> _failures = [];

  // The keys whose unreachable transition reached the map. A key is forgotten by a successful
  // read (the next series may report again) and by the prune (the panel is gone).
  private readonly HashSet<(string DeviceId, string Generation, ulong Revision)> _reported = [];

  // One error per panel incarnation, so Health reports a broken panel rather than the last one that
  // answered; a configuration change or a removal takes the old entry with it.
  private readonly ConcurrentDictionary<(string DeviceId, string Generation, ulong Revision), string>
    _errors = new();

  public PanelPoller(
    PanelCatalog catalog,
    IBacnetPanelClient client,
    IDeviceStatePublisher publisher,
    TimeSpan interval,
    ILogger<PanelPoller> logger)
  {
    _catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
    _client = client ?? throw new ArgumentNullException(nameof(client));
    _publisher = publisher ?? throw new ArgumentNullException(nameof(publisher));
    _interval = interval;
    _logger = logger ?? throw new ArgumentNullException(nameof(logger));
  }

  /// <summary>The panels whose last sweep failed, for <c>Health</c>.</summary>
  public string? LastError =>
    _errors.IsEmpty ? null : string.Join("; ", _errors.Values.Order(StringComparer.Ordinal));

  protected override async Task ExecuteAsync(CancellationToken stoppingToken)
  {
    while (!stoppingToken.IsCancellationRequested)
    {
      await SweepAllAsync(stoppingToken);

      try
      {
        await _catalog.WaitAsync(_interval, stoppingToken);
      }
      catch (OperationCanceledException)
      {
        break;
      }
    }
  }

  /// <summary>One cycle over one immutable snapshot of the set.</summary>
  public async Task SweepAllAsync(CancellationToken ct)
  {
    var panels = _catalog.Current;
    foreach (var panel in panels)
      await SweepAsync(panel, ct);

    Prune(panels);
  }

  /// <summary>One panel's sweep; exposed so the tests drive the failure counter deterministically.</summary>
  public async Task SweepAsync(PanelConfig panel, CancellationToken ct)
  {
    var key = (panel.DeviceId, panel.Generation, panel.ConfigRevision);

    PanelReading? reading;
    try
    {
      reading = await _client.ReadAsync(panel, ct);
      if (reading is null)
        throw new InvalidOperationException("the panel returned no complete reading");
    }
    catch (OperationCanceledException) when (ct.IsCancellationRequested)
    {
      throw;
    }
    catch (Exception ex)
    {
      await RecordReadFailureAsync(panel, key, ex, ct);
      return;
    }

    _failures.Remove(key);
    _errors.TryRemove(key, out _);
    _reported.Remove(key);

    if (!_catalog.IsCurrent(panel))
    {
      _logger.LogDebug(
        "Dropped the snapshot of BACnet panel {DeviceId}: its configuration changed mid-cycle",
        panel.DeviceId);
      return;
    }

    await DeliverAsync(panel, Report(panel, reading, reachable: true), ct);
  }

  private async Task RecordReadFailureAsync(
    PanelConfig panel, (string DeviceId, string Generation, ulong Revision) key,
    Exception failure, CancellationToken ct)
  {
    var failures = _failures.GetValueOrDefault(key) + 1;
    _failures[key] = failures;
    _errors[key] = failure.Message;
    _logger.LogWarning(failure,
      "BACnet panel {Panel} ({DeviceId}) read failed ({Failures}/{Threshold})",
      panel.Name, panel.DeviceId, failures, FailureThreshold);

    // The transition, not a stream: after it lands, further failures say nothing new until a read
    // succeeds. A delivery that failed is what the next cycle repeats.
    if (failures >= FailureThreshold && !_reported.Contains(key) && _catalog.IsCurrent(panel)
        && await DeliverAsync(panel, Report(panel, null, reachable: false), ct))
      _reported.Add(key);
  }

  /// <summary>
  /// Publishes one snapshot and answers whether it reached the map. A delivery failure is an
  /// infrastructure problem, not a panel one: the reachability series is untouched by it.
  /// </summary>
  private async Task<bool> DeliverAsync(
    PanelConfig panel, DeviceSnapshotReport report, CancellationToken ct)
  {
    try
    {
      await _publisher.PublishSnapshotAsync(report, ct);
      return true;
    }
    catch (OperationCanceledException) when (ct.IsCancellationRequested)
    {
      throw;
    }
    catch (Exception ex)
    {
      _logger.LogError(ex,
        "Could not deliver the snapshot of BACnet panel {Panel} ({DeviceId}); its reachability is unchanged",
        panel.Name, panel.DeviceId);
      return false;
    }
  }

  private void Prune(IReadOnlyList<PanelConfig> panels)
  {
    var current = panels
      .Select(panel => (panel.DeviceId, panel.Generation, panel.ConfigRevision))
      .ToHashSet();

    foreach (var key in _failures.Keys.Where(key => !current.Contains(key)).ToList())
      _failures.Remove(key);
    foreach (var key in _reported.Where(key => !current.Contains(key)).ToList())
      _reported.Remove(key);
    foreach (var key in _errors.Keys.Where(key => !current.Contains(key)).ToList())
      _errors.TryRemove(key, out _);
  }

  private static DeviceSnapshotReport Report(
    PanelConfig panel, PanelReading? reading, bool reachable) => new(
      Kind: PanelProtocol.Kind,
      DeviceId: panel.DeviceId,
      Reachable: reachable,
      Parts: reading is null
        ? []
        : reading.Zones
          .Select(zone => new DeviceStatePart(
            PanelProtocol.ZonePart,
            zone.Token,
            zone.Name,
            zone.State,
            ParentToken: null,
            Present: zone.Present))
          .ToList(),
      Features: [PanelProtocol.TelemetryFeature],
      Generation: panel.Generation,
      ConfigRevision: panel.ConfigRevision,
      ObservedAt: DateTimeOffset.UtcNow);
}
