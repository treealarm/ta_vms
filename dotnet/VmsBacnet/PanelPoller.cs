using VmsBacnet.Bacnet;

namespace VmsBacnet;

/// <summary>
/// Polls every configured panel and publishes a complete snapshot. Three consecutive failed
/// sweeps mark the panel unreachable; one unreadable zone is a failed sweep, never a partial
/// manifest. The counter resets on a complete read.
/// </summary>
public sealed class PanelPoller : BackgroundService
{
  public const int FailureThreshold = 3;

  private readonly IReadOnlyList<PanelConfig> _panels;
  private readonly IBacnetPanelClient _client;
  private readonly IDeviceSnapshotSink _sink;
  private readonly TimeSpan _interval;
  private readonly ILogger<PanelPoller> _logger;
  private readonly Dictionary<string, int> _failures = new(StringComparer.Ordinal);

  public PanelPoller(
    IReadOnlyList<PanelConfig> panels,
    IBacnetPanelClient client,
    IDeviceSnapshotSink sink,
    TimeSpan interval,
    ILogger<PanelPoller> logger)
  {
    _panels = panels ?? throw new ArgumentNullException(nameof(panels));
    _client = client ?? throw new ArgumentNullException(nameof(client));
    _sink = sink ?? throw new ArgumentNullException(nameof(sink));
    _interval = interval;
    _logger = logger ?? throw new ArgumentNullException(nameof(logger));
  }

  protected override async Task ExecuteAsync(CancellationToken stoppingToken)
  {
    while (!stoppingToken.IsCancellationRequested)
    {
      await SweepAllAsync(stoppingToken);
      try
      {
        await Task.Delay(_interval, stoppingToken);
      }
      catch (OperationCanceledException)
      {
        break;
      }
    }
  }

  public async Task SweepAllAsync(CancellationToken ct)
  {
    foreach (var panel in _panels)
      await SweepAsync(panel, ct);
  }

  /// <summary>One panel's sweep; exposed so the tests drive the failure counter deterministically.</summary>
  public async Task SweepAsync(PanelConfig panel, CancellationToken ct)
  {
    var key = $"{panel.NetworkKey}|{panel.DeviceInstance}";

    try
    {
      var reading = await _client.ReadAsync(panel, ct);
      if (reading is null)
        throw new InvalidOperationException("the panel returned no complete reading");

      _failures[key] = 0;
      await _sink.PublishAsync(Snapshot(panel, reading, reachable: true));
    }
    catch (OperationCanceledException) when (ct.IsCancellationRequested)
    {
      throw;
    }
    catch (Exception ex)
    {
      var failures = _failures.GetValueOrDefault(key) + 1;
      _failures[key] = failures;
      _logger.LogWarning(ex,
        "BACnet panel {Panel} read failed ({Failures}/{Threshold})",
        panel.Name, failures, FailureThreshold);

      if (failures >= FailureThreshold)
        await _sink.PublishAsync(Snapshot(panel, null, reachable: false));
    }
  }

  private static DeviceSnapshotPayload Snapshot(
    PanelConfig panel, PanelReading? reading, bool reachable)
  {
    var parts = reading is null
      ? []
      : reading.Zones
        .Select(zone => new DeviceSnapshotPart(
          PanelProtocol.ZonePart,
          zone.Token,
          IdleState: null,
          Contact: null,
          Active: null,
          Present: zone.Present,
          Name: zone.Name,
          State: zone.State))
        .ToList();

    return new DeviceSnapshotPayload(
      SourceKind: PanelProtocol.SourceKind,
      SourceId: BacnetIdentity.For(panel.NetworkKey, panel.DeviceInstance).ToString(),
      Reachable: reachable,
      ObservedAt: DateTimeOffset.UtcNow,
      Device: null,
      Parts: parts,
      Name: panel.Name);
  }
}
