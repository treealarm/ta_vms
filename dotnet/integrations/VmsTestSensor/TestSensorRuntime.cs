using System.Collections.Concurrent;
using Vms.Cfg;
using VmsIntegration.Contracts;

namespace VmsTestSensor;

/// <summary>
/// The adapter's live half: it turns the registry's configuration into snapshots and a command's
/// new reading into an event. It is the whole of the reference adapter's publishing — the map
/// needs no code for this kind at all.
/// </summary>
public sealed class TestSensorRuntime : BackgroundService
{
  private readonly IntegrationDeviceSource _source;
  private readonly TestSensorService _service;
  private readonly IDeviceStatePublisher _publisher;
  private readonly ILogger<TestSensorRuntime> _logger;
  private readonly ConcurrentDictionary<string, DeviceSummary> _summaries = new(StringComparer.Ordinal);

  public TestSensorRuntime(
    IntegrationDeviceSource source,
    TestSensorService service,
    IDeviceStatePublisher publisher,
    ILogger<TestSensorRuntime> logger)
  {
    _source = source ?? throw new ArgumentNullException(nameof(source));
    _service = service ?? throw new ArgumentNullException(nameof(service));
    _publisher = publisher ?? throw new ArgumentNullException(nameof(publisher));
    _logger = logger ?? throw new ArgumentNullException(nameof(logger));
  }

  protected override Task ExecuteAsync(CancellationToken stoppingToken)
  {
    _source.Changed += OnConfigurationChanged;
    _service.StateChanged += OnStateChanged;
    return Task.CompletedTask;
  }

  public override Task StopAsync(CancellationToken cancellationToken)
  {
    _source.Changed -= OnConfigurationChanged;
    _service.StateChanged -= OnStateChanged;
    return base.StopAsync(cancellationToken);
  }

  private void OnConfigurationChanged(IReadOnlyList<IntegrationDevice> devices)
  {
    _service.ApplyConfiguration(devices);
    foreach (var device in devices)
      _summaries[device.Summary.Id] = device.Summary;

    _ = PublishSnapshotsAsync(devices.Select(device => device.Summary.Id).ToList());
  }

  private void OnStateChanged(string deviceId) =>
    _ = PublishChangeAsync(deviceId);

  private async Task PublishSnapshotsAsync(IReadOnlyList<string> deviceIds)
  {
    foreach (var deviceId in deviceIds)
    {
      try
      {
        await _publisher.PublishSnapshotAsync(Snapshot(deviceId), CancellationToken.None);
      }
      catch (Exception ex)
      {
        _logger.LogWarning(ex, "Publishing the snapshot of {DeviceId} failed", deviceId);
      }
    }
  }

  private async Task PublishChangeAsync(string deviceId)
  {
    if (!_summaries.TryGetValue(deviceId, out var summary))
      return;

    try
    {
      var state = _service.StateCode(deviceId);
      await _publisher.PublishEventAsync(new DeviceEventReport(
        summary.Kind,
        deviceId,
        TestSensorService.ProbePart,
        deviceId,
        state,
        Generation: summary.Generation,
        ConfigRevision: summary.ConfigRevision), CancellationToken.None);

      // The event carries the transition; the snapshot is what a lost event is repaired from.
      await _publisher.PublishSnapshotAsync(Snapshot(deviceId), CancellationToken.None);
    }
    catch (Exception ex)
    {
      _logger.LogWarning(ex, "Publishing the change of {DeviceId} failed", deviceId);
    }
  }

  private DeviceSnapshotReport Snapshot(string deviceId)
  {
    _summaries.TryGetValue(deviceId, out var summary);
    return new DeviceSnapshotReport(
      Kind: summary?.Kind ?? TestSensorHost.Kind,
      DeviceId: deviceId,
      Reachable: true,
      Parts: [_service.ProbeState(deviceId)],
      Features: [TestSensorService.TelemetryFeature],
      Generation: summary?.Generation,
      ConfigRevision: summary?.ConfigRevision ?? 0);
  }
}
