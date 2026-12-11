using System;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Dapr.Messaging.PublishSubscribe;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using VmsLog;
using VmsMap.Clients;
using VmsMap.Domain;

namespace VmsMap.Adapter
{
  // The device half of the adapter: the raw stream from VmsOnvif, its periodic snapshot, and the
  // settings that give the parts their names and arming.
  internal sealed class DeviceEventSubscriber : IHostedService, IDisposable
  {
    private const string DeviceEventTopic = "device-event";
    private const string DeviceSnapshotTopic = "device-snapshot";
    private const string DeviceSettingsChangedTopic = "device-settings-changed";

    private static readonly string PubSubName =
      Environment.GetEnvironmentVariable("PUBSUB_NAME")
        ?? throw new InvalidOperationException("Required environment variable 'PUBSUB_NAME' is not set");

    private readonly DaprPublishSubscribeClient _pubSub;
    private readonly IServiceScopeFactory _scopes;
    private readonly IDeviceSettingsSource _settings;
    private readonly CameraPresenceQueue _presence;
    private readonly ILogger<DeviceEventSubscriber> _logger;
    private readonly CancellationTokenSource _cts = new();

    public DeviceEventSubscriber(
      DaprPublishSubscribeClient pubSub,
      IServiceScopeFactory scopes,
      IDeviceSettingsSource settings,
      CameraPresenceQueue presence,
      ILogger<DeviceEventSubscriber> logger)
    {
      _pubSub = pubSub;
      _scopes = scopes;
      _settings = settings;
      _presence = presence;
      _logger = logger;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
      var options = new DaprSubscriptionOptions(
        new MessageHandlingPolicy(TimeSpan.FromSeconds(10), TopicResponseAction.Retry));

      _ = StreamingSubscriptions.KeepAsync(_pubSub, PubSubName, options,
        [
          new(DeviceEventTopic, HandleEventAsync),
          new(DeviceSnapshotTopic, HandleSnapshotAsync),
          new(DeviceSettingsChangedTopic, HandleSettingsChangedAsync),
        ], _logger, _cts.Token);

      return Task.CompletedTask;
    }

    private async Task<TopicResponseAction> HandleEventAsync(
      TopicMessage message, CancellationToken ct)
    {
      var evt = ReadPayload<DeviceEventMessage>(message);
      if (evt is null || string.IsNullOrWhiteSpace(evt.SourceId) || string.IsNullOrWhiteSpace(evt.Token))
        return TopicResponseAction.Drop;

      // The event stream is not BACnet's: a panel publishes snapshots only.
      var sourceKind = evt.SourceKind ?? DeviceObjectId.CameraSource;
      if (string.Equals(sourceKind, DeviceObjectId.BacnetSource, StringComparison.Ordinal))
        return TopicResponseAction.Drop;

      // A camera that emitted an event is on the network: positive evidence for presence, never a
      // negative one. The evaluation re-reads the video state and asks ONVIF where it matters.
      if (string.Equals(sourceKind, DeviceObjectId.CameraSource, StringComparison.Ordinal))
        _presence.Enqueue(evt.SourceId);

      try
      {
        using var scope = _scopes.CreateScope();
        var gate = scope.ServiceProvider.GetRequiredService<DeviceSnapshotGate>();
        var context = await gate.AcceptEventAsync(evt, ct);
        if (context is null)
          return TopicResponseAction.Success;

        var reconciler = scope.ServiceProvider.GetRequiredService<DeviceEventReconciler>();
        await reconciler.ApplyEventAsync(context, evt, ct);
        return TopicResponseAction.Success;
      }
      catch (OperationCanceledException) when (ct.IsCancellationRequested)
      {
        return TopicResponseAction.Retry;
      }
      catch (Exception ex)
      {
        _logger.LogWarning(ex,
          "device-event for camera '{CameraId}' part {Kind}/{Token} could not be applied",
          evt.SourceId, evt.PartKind, evt.Token);
        return TopicResponseAction.Retry;
      }
    }

    private async Task<TopicResponseAction> HandleSnapshotAsync(
      TopicMessage message, CancellationToken ct)
    {
      var snapshot = ReadPayload<DeviceSnapshotMessage>(message);
      if (snapshot is null || string.IsNullOrWhiteSpace(snapshot.SourceId))
        return TopicResponseAction.Drop;

      if (snapshot.Parts is null)
      {
        _logger.LogWarning(
          "Dropped a device-snapshot for {SourceId} without a parts list", snapshot.SourceId);
        return TopicResponseAction.Success;
      }

      var sourceKind = snapshot.SourceKind ?? DeviceObjectId.CameraSource;
      var isCamera = string.Equals(
        sourceKind, DeviceObjectId.CameraSource, StringComparison.Ordinal);

      // A camera that answered the sweep is present. An unanswered one says nothing: unreachable is
      // not absent, and it is not a reason to re-evaluate presence either. A BACnet panel has no
      // camera video state to evaluate.
      if (snapshot.Reachable && isCamera)
        _presence.Enqueue(snapshot.SourceId);

      try
      {
        using var scope = _scopes.CreateScope();
        var reconciler = scope.ServiceProvider.GetRequiredService<DeviceEventReconciler>();

        if (string.Equals(sourceKind, DeviceObjectId.BacnetSource, StringComparison.Ordinal))
        {
          // The BACnet branch keeps its pre-D2 behaviour: its snapshots do not carry a generation
          // yet, and D3 moves it onto the platform with the gate switched on.
          await reconciler.ApplyBacnetAsync(snapshot, ct);
          return TopicResponseAction.Success;
        }

        var gate = scope.ServiceProvider.GetRequiredService<DeviceSnapshotGate>();
        var context = await gate.AcceptSnapshotAsync(snapshot, ct);
        if (context is null)
          return TopicResponseAction.Success;

        await reconciler.ApplySnapshotAsync(context, snapshot, ct);

        // After the device, in the same order the plan fixes: the model was stored, the parts were
        // brought into the tree, and only then are the replicas in a diagram the administrator
        // placed brought in line with them. Diagrams are a camera feature; a device with no
        // diagram costs one query here.
        if (snapshot.Reachable && isCamera)
        {
          var diagrams = scope.ServiceProvider.GetRequiredService<IDeviceDiagramService>();
          await diagrams.ReconcileDeviceAsync(
            sourceKind,
            snapshot.SourceId!,
            IDeviceDiagramService.DefaultSlot,
            ct);
        }

        return TopicResponseAction.Success;
      }
      catch (OperationCanceledException) when (ct.IsCancellationRequested)
      {
        return TopicResponseAction.Retry;
      }
      catch (Exception ex)
      {
        _logger.LogWarning(ex,
          "device-snapshot for camera '{CameraId}' could not be reconciled", snapshot.SourceId);
        return TopicResponseAction.Retry;
      }
    }

    private sealed record DeviceSettingsChanged(string? CameraId);

    private async Task<TopicResponseAction> HandleSettingsChangedAsync(
      TopicMessage message, CancellationToken ct)
    {
      var evt = ReadPayload<DeviceSettingsChanged>(message);
      if (evt is null || string.IsNullOrWhiteSpace(evt.CameraId))
        return TopicResponseAction.Drop;

      // The signal only: the version key is the truth, and the cache checks it on its own clock.
      _settings.Invalidate(evt.CameraId!);

      try
      {
        using var scope = _scopes.CreateScope();
        var camera = scope.ServiceProvider.GetRequiredService<CameraDeviceTranslator>();
        await camera.RefreshPartNamesAsync(evt.CameraId!, ct);

        // Arming an input whose contact is already in its trigger position must raise the alarm
        // now, not at the next heartbeat: the operator just put this input on guard.
        var sensorAlarms = scope.ServiceProvider.GetRequiredService<SensorAlarmService>();
        await sensorAlarms.ReconcileCameraAsync(evt.CameraId!, ct);

        // A part that has just been configured gets its replica now, and one whose settings were
        // removed loses it now: the next snapshot is minutes away, and the administrator is
        // looking at the diagram.
        var diagrams = scope.ServiceProvider.GetRequiredService<IDeviceDiagramService>();
        await diagrams.ReconcileDeviceAsync(
          DeviceObjectId.CameraSource, evt.CameraId!, IDeviceDiagramService.DefaultSlot, ct);

        return TopicResponseAction.Success;
      }
      catch (OperationCanceledException) when (ct.IsCancellationRequested)
      {
        return TopicResponseAction.Retry;
      }
      catch (Exception ex)
      {
        _logger.LogWarning(ex,
          "Renaming the parts of camera '{CameraId}' after a settings change failed", evt.CameraId);
        // The next event or snapshot carries the name again; retrying forever delays the stream.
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
        _logger.LogWarning(ex, "Dropping a malformed device message");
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
