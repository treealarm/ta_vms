using System;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Dapr.Messaging.PublishSubscribe;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using VmsLog;
using VmsMap.Domain.Arming;

namespace VmsMap.Adapter
{
  /// <summary>
  /// The camera's runtime signal: arming changed. Configuration travels on
  /// <c>device-config-changed</c>; this topic stays camera-only and is never used for a new kind.
  /// </summary>
  internal sealed class CameraStateSubscriber : IHostedService, IDisposable
  {
    private const string Topic = "camera-state-changed";

    private static readonly string PubSubName =
      Environment.GetEnvironmentVariable("PUBSUB_NAME")
        ?? throw new InvalidOperationException("Required environment variable 'PUBSUB_NAME' is not set");

    private readonly DaprPublishSubscribeClient _pubSub;
    private readonly IServiceScopeFactory _scopes;
    private readonly ILogger<CameraStateSubscriber> _logger;
    private readonly CancellationTokenSource _cts = new();

    public CameraStateSubscriber(
      DaprPublishSubscribeClient pubSub,
      IServiceScopeFactory scopes,
      ILogger<CameraStateSubscriber> logger)
    {
      _pubSub = pubSub ?? throw new ArgumentNullException(nameof(pubSub));
      _scopes = scopes ?? throw new ArgumentNullException(nameof(scopes));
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

    private async Task<TopicResponseAction> HandleAsync(TopicMessage message, CancellationToken ct)
    {
      var cameraId = ReadPayload<string>(message);
      if (string.IsNullOrWhiteSpace(cameraId))
        return TopicResponseAction.Drop;

      try
      {
        using var scope = _scopes.CreateScope();

        // The mode may have changed to or from `inherit`; if it is `inherit` now, the flag belongs
        // to the zone the camera stands in, and this is the one place that notices.
        var cameras = scope.ServiceProvider.GetRequiredService<CameraArmingReconciler>();
        await cameras.ReconcileAsync(cameraId, ct);

        // A camera that becomes armed with a sensor already in its trigger position must raise the
        // alarm now: its flag is what an input on `inherit` resolves to, and no settings event is
        // coming to re-check it.
        var sensorAlarms = scope.ServiceProvider.GetRequiredService<SensorAlarmService>();
        await sensorAlarms.ReconcileCameraAsync(cameraId, ct);

        return TopicResponseAction.Success;
      }
      catch (OperationCanceledException) when (ct.IsCancellationRequested)
      {
        return TopicResponseAction.Retry;
      }
      catch (Exception ex)
      {
        // Retrying a state push forever would only delay the next message; the next change, or
        // the sweep at the next start, carries the same answer.
        _logger.LogWarning(ex, "Deriving a camera's arming failed for '{CameraId}'", cameraId);
        return TopicResponseAction.Success;
      }
    }

    private T? ReadPayload<T>(TopicMessage message)
    {
      try
      {
        return JsonSerializer.Deserialize<T>(message.Data.Span, DevicePayload.JsonOptions);
      }
      catch (JsonException ex)
      {
        _logger.LogWarning(ex, "Dropping a malformed camera-state-changed message");
        return default;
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
