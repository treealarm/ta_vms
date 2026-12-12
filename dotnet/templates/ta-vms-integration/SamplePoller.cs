using VmsIntegration.Contracts;

namespace Company.Integration;

/// <summary>
/// The adapter's live half: it turns the registry's configuration into snapshots and a command's
/// new reading into an event. Replace the read in <see cref="PublishAllSnapshotsAsync"/> with the
/// equipment poll; the envelope and the contract stay as they are.
/// </summary>
public sealed class SamplePoller : BackgroundService
{
  // A sample interval. A real adapter reads its own setting and waits for an answer, not for a tick.
  private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(5);

  private readonly IntegrationDeviceSource _source;
  private readonly SampleDeviceRegistry _devices;
  private readonly IntegrationService _service;
  private readonly IDeviceStatePublisher _publisher;
  private readonly ILogger<SamplePoller> _logger;
  private readonly SemaphoreSlim _wake = new(0, 1);

  public SamplePoller(
    IntegrationDeviceSource source,
    SampleDeviceRegistry devices,
    IntegrationService service,
    IDeviceStatePublisher publisher,
    ILogger<SamplePoller> logger)
  {
    _source = source ?? throw new ArgumentNullException(nameof(source));
    _devices = devices ?? throw new ArgumentNullException(nameof(devices));
    _service = service ?? throw new ArgumentNullException(nameof(service));
    _publisher = publisher ?? throw new ArgumentNullException(nameof(publisher));
    _logger = logger ?? throw new ArgumentNullException(nameof(logger));
  }

  public override Task StartAsync(CancellationToken cancellationToken)
  {
    _source.Changed += OnConfigurationChanged;
    _service.StateChanged += OnStateChanged;

    // The source may already have polled before this service started; no signal is lost.
    if (_source.Current.Count > 0)
      _devices.Apply(_source.Current);

    return base.StartAsync(cancellationToken);
  }

  public override Task StopAsync(CancellationToken cancellationToken)
  {
    _source.Changed -= OnConfigurationChanged;
    _service.StateChanged -= OnStateChanged;
    return base.StopAsync(cancellationToken);
  }

  protected override async Task ExecuteAsync(CancellationToken stoppingToken)
  {
    while (!stoppingToken.IsCancellationRequested)
    {
      await PublishAllSnapshotsAsync(stoppingToken);

      try
      {
        await _wake.WaitAsync(PollInterval, stoppingToken);
      }
      catch (OperationCanceledException)
      {
        break;
      }
    }
  }

  private void OnConfigurationChanged(IReadOnlyList<IntegrationDevice> devices)
  {
    _devices.Apply(devices);
    Wake();
  }

  private void OnStateChanged(string deviceId)
  {
    _ = PublishChangeAsync(deviceId);
    Wake();
  }

  private async Task PublishAllSnapshotsAsync(CancellationToken ct)
  {
    foreach (var deviceId in _devices.EnabledIds)
    {
      try
      {
        await _publisher.PublishSnapshotAsync(_devices.Snapshot(deviceId), ct);
      }
      catch (OperationCanceledException) when (ct.IsCancellationRequested)
      {
        throw;
      }
      catch (Exception ex)
      {
        // A failed delivery says nothing about the device; the next cycle publishes again.
        _logger.LogWarning(ex, "Publishing the snapshot of {DeviceId} failed", deviceId);
      }
    }
  }

  private async Task PublishChangeAsync(string deviceId)
  {
    if (!_devices.TryGet(deviceId, out var device))
      return;

    try
    {
      await _publisher.PublishEventAsync(new DeviceEventReport(
        IntegrationHost.Kind,
        deviceId,
        SampleDeviceRegistry.SensorPart,
        SampleDeviceRegistry.SensorPart,
        _devices.StateCode(deviceId),
        Generation: device.Generation,
        ConfigRevision: device.ConfigRevision), CancellationToken.None);

      // The event carries the transition; the snapshot is what a lost event is repaired from.
      await _publisher.PublishSnapshotAsync(_devices.Snapshot(deviceId), CancellationToken.None);
    }
    catch (Exception ex)
    {
      _logger.LogWarning(ex, "Publishing the change of {DeviceId} failed", deviceId);
    }
  }

  private void Wake()
  {
    try
    {
      _wake.Release();
    }
    catch (SemaphoreFullException)
    {
      // A sweep is already pending; one signal is enough.
    }
  }

  public override void Dispose()
  {
    _wake.Dispose();
    base.Dispose();
  }
}
