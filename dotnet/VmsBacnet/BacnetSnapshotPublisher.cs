using System.Threading.Channels;
using Dapr.Client;

namespace VmsBacnet;

public interface IDeviceSnapshotSink
{
  Task PublishAsync(DeviceSnapshotPayload snapshot);
}

/// <summary>
/// Publishes complete panel snapshots. One epoch per process; a snapshot carries no sequence
/// number, so within an epoch the map accepts it as the newest thing this process said, and across
/// epochs only <c>observed_at</c> orders them. A bounded channel keeps a stuck broker from growing
/// the process; the next complete poll restores the state, so dropping is visible and harmless.
/// </summary>
public sealed class BacnetSnapshotPublisher : IHostedService, IDeviceSnapshotSink, IDisposable
{
  public const string Topic = "device-snapshot";
  private const int QueueCapacity = 256;

  private readonly DaprClient _dapr;
  private readonly string _pubSubName;
  private readonly ILogger<BacnetSnapshotPublisher> _logger;
  private readonly Channel<DeviceSnapshotPayload> _queue;
  private readonly CancellationTokenSource _cts = new();

  public BacnetSnapshotPublisher(
    DaprClient dapr, string pubSubName, ILogger<BacnetSnapshotPublisher> logger)
  {
    _dapr = dapr ?? throw new ArgumentNullException(nameof(dapr));
    _pubSubName = pubSubName ?? throw new ArgumentNullException(nameof(pubSubName));
    _logger = logger ?? throw new ArgumentNullException(nameof(logger));

    // A full queue with DropWrite accepts the write and drops the snapshot, so TryWrite cannot
    // report it; the channel's callback is the only place the loss is visible.
    _queue = Channel.CreateBounded<DeviceSnapshotPayload>(
      new BoundedChannelOptions(QueueCapacity)
      {
        SingleReader = true,
        FullMode = BoundedChannelFullMode.DropWrite,
      },
      dropped => _logger.LogWarning(
        "BACnet snapshot queue is full — dropping the snapshot of panel {PanelId}",
        dropped.SourceId));
  }

  public string Epoch { get; } = Guid.NewGuid().ToString();

  public Task PublishAsync(DeviceSnapshotPayload snapshot)
  {
    // A false answer means the writer is closed, not a full queue: the service is stopping.
    if (!_queue.Writer.TryWrite(snapshot))
    {
      _logger.LogWarning(
        "BACnet snapshot of panel {PanelId} was not queued: the publisher is stopping",
        snapshot.SourceId);
    }
    return Task.CompletedTask;
  }

  private Task? _loop;

  public Task StartAsync(CancellationToken cancellationToken)
  {
    _loop = PublishLoopAsync(_cts.Token);
    return Task.CompletedTask;
  }

  private async Task PublishLoopAsync(CancellationToken ct)
  {
    try
    {
      await foreach (var snapshot in _queue.Reader.ReadAllAsync(ct))
      {
        var wire = new DeviceSnapshotWire(
          snapshot.SourceKind, snapshot.SourceId, snapshot.Reachable, snapshot.ObservedAt,
          Epoch, snapshot.Device, snapshot.Parts, snapshot.Name);
        try
        {
          await _dapr.PublishEventAsync(_pubSubName, Topic, DeviceJson.Element(wire), ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
          break;
        }
        catch (Exception ex)
        {
          // The source of truth is the panel; the next complete snapshot repairs the map.
          _logger.LogWarning(ex,
            "Publishing the snapshot of BACnet panel {PanelId} failed", snapshot.SourceId);
        }
      }
    }
    catch (OperationCanceledException) { }
  }

  /// <summary>
  /// Drains what was already produced, then stops: the last complete sweep is worth publishing, and
  /// the sweep in flight ends through the host's own shutdown token.
  /// </summary>
  public async Task StopAsync(CancellationToken cancellationToken)
  {
    _queue.Writer.TryComplete();
    try
    {
      if (_loop is not null)
        await _loop.WaitAsync(cancellationToken);
    }
    catch (OperationCanceledException)
    {
      _cts.Cancel();
    }
  }

  public void Dispose() => _cts.Dispose();
}
