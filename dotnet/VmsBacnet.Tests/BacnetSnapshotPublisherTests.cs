using Dapr.Client;
using Microsoft.Extensions.Logging;
using VmsBacnet;

namespace VmsBacnet.Tests;

// A full queue hides a dropped snapshot unless the publisher is told about it: with DropWrite
// the channel accepts the write and drops it, so TryWrite always says yes. The channel's
// itemDropped callback is the only place the loss becomes visible.
public class BacnetSnapshotPublisherTests
{
  private const string PubSubName = "pubsub";
  private const string QueueFullMessage = "queue is full";

  private sealed class CollectingLogger : ILogger<BacnetSnapshotPublisher>
  {
    public List<string> Warnings { get; } = [];

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(
      LogLevel logLevel, EventId eventId, TState state, Exception? exception,
      Func<TState, Exception?, string> formatter)
    {
      if (logLevel == LogLevel.Warning)
        Warnings.Add(formatter(state, exception));
    }
  }

  [Fact]
  public async Task AFullQueueIsReportedInsteadOfDroppedSilently()
  {
    var logger = new CollectingLogger();
    using var dapr = new DaprClientBuilder().Build();
    using var publisher = new BacnetSnapshotPublisher(dapr, PubSubName, logger);

    // Nothing drains the queue: the publishing loop starts with the host, not here. The queue
    // capacity is the publisher's own, so the loop is bounded only to keep a broken test short.
    const int attempts = 1000;
    for (var i = 0; i < attempts && logger.Warnings.Count == 0; i++)
      await publisher.PublishAsync(Snapshot(i));

    Assert.Contains(logger.Warnings, warning => warning.Contains(QueueFullMessage));
  }

  private static DeviceSnapshotPayload Snapshot(int index) => new(
    PanelProtocol.SourceKind,
    $"panel-{index}",
    Reachable: true,
    DateTimeOffset.UnixEpoch,
    Device: null,
    Parts: [],
    Name: "panel");
}
