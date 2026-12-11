using System.Collections.Concurrent;
using VmsBacnet.Bacnet;
using VmsIntegration.Contracts;

namespace VmsBacnet;

/// <summary>
/// Polls the panels the catalog currently holds and publishes one complete snapshot per panel per
/// cycle. Three consecutive failed sweeps mark a panel unreachable; that transition is published
/// once, and a successful sweep publishes again and resets the series. A panel whose configuration
/// changed while it was being read is not published at all: the new configuration starts its own
/// series, and the old one must not touch the map.
/// </summary>
public sealed class PanelPoller : BackgroundService
{
  public const int FailureThreshold = 3;

  private readonly PanelCatalog _catalog;
  private readonly IBacnetPanelClient _client;
  private readonly IDeviceStatePublisher _publisher;
  private readonly TimeSpan _interval;
  private readonly ILogger<PanelPoller> _logger;

  private readonly Dictionary<(string DeviceId, string Generation, ulong Revision), int> _failures = [];

  // One error per device, so Health reports a broken panel rather than the last one that answered.
  private readonly ConcurrentDictionary<string, string> _errors = new(StringComparer.Ordinal);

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

    try
    {
      var reading = await _client.ReadAsync(panel, ct);
      if (reading is null)
        throw new InvalidOperationException("the panel returned no complete reading");

      _failures.Remove(key);
      _errors.TryRemove(panel.DeviceId, out _);

      if (!_catalog.IsCurrent(panel))
      {
        _logger.LogDebug(
          "Dropped the snapshot of BACnet panel {DeviceId}: its configuration changed mid-cycle",
          panel.DeviceId);
        return;
      }

      await _publisher.PublishSnapshotAsync(Report(panel, reading, reachable: true), ct);
    }
    catch (OperationCanceledException) when (ct.IsCancellationRequested)
    {
      throw;
    }
    catch (Exception ex)
    {
      var failures = _failures.GetValueOrDefault(key) + 1;
      _failures[key] = failures;
      _errors[panel.DeviceId] = ex.Message;
      _logger.LogWarning(ex,
        "BACnet panel {Panel} ({DeviceId}) read failed ({Failures}/{Threshold})",
        panel.Name, panel.DeviceId, failures, FailureThreshold);

      // The transition, not a stream: further failures say nothing new until a success.
      if (failures == FailureThreshold && _catalog.IsCurrent(panel))
        await _publisher.PublishSnapshotAsync(Report(panel, null, reachable: false), ct);
    }
  }

  private void Prune(IReadOnlyList<PanelConfig> panels)
  {
    var current = panels
      .Select(panel => (panel.DeviceId, panel.Generation, panel.ConfigRevision))
      .ToHashSet();

    foreach (var key in _failures.Keys.Where(key => !current.Contains(key)).ToList())
      _failures.Remove(key);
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
