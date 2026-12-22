using System.Text.Json;
using Dapr.Messaging.PublishSubscribe;
using Dapr.Messaging.PublishSubscribe.Extensions;
using VmsLog;

namespace VmsSingleton;

/// <summary>
/// Subscribes to VmsCfg's <c>device-purge-requested</c> signal. The payload is only an address;
/// the service wakes its pending scan, which reads the authoritative list from VmsCfg.
/// </summary>
public sealed class DevicePurgeSubscriber(
  DaprPublishSubscribeClient pubSubClient,
  DeviceHistoryPurgeService service,
  ILogger<DevicePurgeSubscriber> logger) : IHostedService, IDisposable
{
  private const string Topic = "device-purge-requested";

  private static readonly string PubSubName =
    Environment.GetEnvironmentVariable("PUBSUB_NAME")
    ?? throw new InvalidOperationException("Required environment variable 'PUBSUB_NAME' is not set");

  private static readonly JsonSerializerOptions JsonOptions = new()
  {
    PropertyNameCaseInsensitive = true,
    PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
  };

  private readonly CancellationTokenSource _cts = new();

  private sealed record DevicePurgeRequested(string Kind, string Id);

  public Task StartAsync(CancellationToken cancellationToken)
  {
    var options = new DaprSubscriptionOptions(
      new MessageHandlingPolicy(TimeSpan.FromSeconds(10), TopicResponseAction.Drop));
    _ = StreamingSubscriptions.KeepAsync(pubSubClient, PubSubName, options,
      [new(Topic, HandleAsync)], logger, _cts.Token);
    return Task.CompletedTask;
  }

  private Task<TopicResponseAction> HandleAsync(TopicMessage message, CancellationToken _)
  {
    try
    {
      var payload = JsonSerializer.Deserialize<DevicePurgeRequested>(
        message.Data.Span, JsonOptions);
      if (payload is null
          || string.IsNullOrWhiteSpace(payload.Kind)
          || string.IsNullOrWhiteSpace(payload.Id))
      {
        logger.LogWarning("Dropping a malformed device-purge-requested message");
        return Task.FromResult(TopicResponseAction.Drop);
      }

      service.Wake();
      return Task.FromResult(TopicResponseAction.Success);
    }
    catch (JsonException ex)
    {
      logger.LogWarning(ex, "Dropping a malformed device-purge-requested message");
      return Task.FromResult(TopicResponseAction.Drop);
    }
  }

  public Task StopAsync(CancellationToken cancellationToken)
  {
    _cts.Cancel();
    return Task.CompletedTask;
  }

  public void Dispose() => _cts.Dispose();
}
