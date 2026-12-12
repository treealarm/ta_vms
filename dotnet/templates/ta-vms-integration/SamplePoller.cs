using System.Collections.Concurrent;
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

  // A delivery failure keeps the transition at the head of the queue; the pause stops the loop
  // from spinning while Dapr or the broker is unavailable.
  private static readonly TimeSpan PublishRetryDelay = TimeSpan.FromSeconds(1);

  private readonly IntegrationDeviceSource _source;
  private readonly SampleDeviceRegistry _devices;
  private readonly IntegrationService _service;
  private readonly IDeviceStatePublisher _publisher;
  private readonly ILogger<SamplePoller> _logger;
  private readonly SemaphoreSlim _wake = new(0, 1);

  // Transitions are queued in execution order and drained by the loop, so publishing them never
  // happens on the command's thread or under its lock.
  private readonly ConcurrentQueue<DeviceTransition> _pending = new();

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
    try
    {
      while (!stoppingToken.IsCancellationRequested)
      {
        await PublishPendingChangesAsync(stoppingToken);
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
    catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
    {
      // Normal shutdown, including a retry pause interrupted by it.
    }
  }

  private void OnConfigurationChanged(IReadOnlyList<IntegrationDevice> devices)
  {
    _devices.Apply(devices);
    Wake();
  }

  private void OnStateChanged(DeviceTransition transition)
  {
    // The command's transition is already captured; queue it and return. A later command cannot
    // replace this one, and the loop publishes the queue in order.
    _pending.Enqueue(transition);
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

  private async Task PublishPendingChangesAsync(CancellationToken ct)
  {
    // Peek, publish, then dequeue only on success. A failure leaves the transition at the head, so
    // it is retried and a later transition cannot overtake it.
    while (!ct.IsCancellationRequested && _pending.TryPeek(out var transition))
    {
      // A removed device has no node to carry the transition; the snapshot that follows the
      // configuration change already tells the map what it needs.
      if (!_devices.TryGet(transition.DeviceId, out _))
      {
        _pending.TryDequeue(out _);
        continue;
      }

      try
      {
        await _publisher.PublishEventAsync(new DeviceEventReport(
          IntegrationHost.Kind,
          transition.DeviceId,
          SampleDeviceRegistry.SensorPart,
          SampleDeviceRegistry.SensorPart,
          transition.State,
          Generation: transition.Generation,
          ConfigRevision: transition.ConfigRevision), ct);
      }
      catch (OperationCanceledException) when (ct.IsCancellationRequested)
      {
        throw;
      }
      catch (Exception ex)
      {
        _logger.LogWarning(
          ex, "Publishing the change of {DeviceId} failed; retrying", transition.DeviceId);
        await Task.Delay(PublishRetryDelay, ct);
        continue;
      }

      _pending.TryDequeue(out _);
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
