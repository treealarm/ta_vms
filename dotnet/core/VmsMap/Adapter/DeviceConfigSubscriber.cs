using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Dapr.Messaging.PublishSubscribe;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using VmsLog;
using VmsMap.Clients;

namespace VmsMap.Adapter
{
  /// <summary>
  /// Declarative device configuration arrives here. The payload addresses — kind, integration,
  /// device ids, containers — and is never treated as state: the resync re-reads the registry.
  /// </summary>
  internal sealed class DeviceConfigSubscriber : IHostedService, IDisposable
  {
    private const string Topic = "device-config-changed";

    private static readonly string PubSubName =
      Environment.GetEnvironmentVariable("PUBSUB_NAME")
        ?? throw new InvalidOperationException("Required environment variable 'PUBSUB_NAME' is not set");

    private readonly DaprPublishSubscribeClient _pubSub;
    private readonly DeviceResyncService _resync;
    private readonly IDeviceCatalog _catalog;
    private readonly ILogger<DeviceConfigSubscriber> _logger;
    private readonly CancellationTokenSource _cts = new();

    public DeviceConfigSubscriber(
      DaprPublishSubscribeClient pubSub,
      DeviceResyncService resync,
      IDeviceCatalog catalog,
      ILogger<DeviceConfigSubscriber> logger)
    {
      _pubSub = pubSub ?? throw new ArgumentNullException(nameof(pubSub));
      _resync = resync ?? throw new ArgumentNullException(nameof(resync));
      _catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
      _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
      var options = new DaprSubscriptionOptions(
        new MessageHandlingPolicy(TimeSpan.FromSeconds(10), TopicResponseAction.Retry));

      _ = StreamingSubscriptions.KeepAsync(_pubSub, PubSubName, options,
        [new(Topic, HandleAsync)], _logger, _cts.Token);

      return Task.CompletedTask;
    }

    private sealed record DeviceConfigChanged(
      string? Kind,
      string? Integration,
      IReadOnlyList<string>? DeviceIds,
      IReadOnlyList<string>? ContainerIds);

    private async Task<TopicResponseAction> HandleAsync(TopicMessage message, CancellationToken ct)
    {
      DeviceConfigChanged? evt;
      try
      {
        evt = JsonSerializer.Deserialize<DeviceConfigChanged>(
          message.Data.Span, DevicePayload.JsonOptions);
      }
      catch (JsonException ex)
      {
        _logger.LogWarning(ex, "Dropping a malformed device-config-changed message");
        return TopicResponseAction.Drop;
      }

      if (evt is null)
        return TopicResponseAction.Drop;

      var ids = evt.DeviceIds ?? [];

      // The event reaches one replica; the version key reaches all of them. This cache is only
      // what makes this replica's gate see the change sooner than its next full pass.
      // The kind descriptors are re-read on any event: an adapter that registered after this
      // replica started has no event of its own, and its first device is the signal it exists.
      _catalog.InvalidateKinds();
      if (ids.Count == 0)
        _catalog.InvalidateAll();
      else
        foreach (var id in ids)
          _catalog.Invalidate(id);

      try
      {
        // An empty list is "something kind-wide changed": the resync walks the registry. A named
        // device is re-read on its own, which is what keeps an edit from listing the whole park.
        _resync.Request(evt.Kind, ids, full: ids.Count == 0);
        return TopicResponseAction.Success;
      }
      catch (Exception ex)
      {
        _logger.LogWarning(ex, "Queueing a device resync failed");
        return TopicResponseAction.Retry;
      }
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
      _cts.Cancel();
      return Task.CompletedTask;
    }

    public void Dispose() => _cts.Dispose();
  }
}
