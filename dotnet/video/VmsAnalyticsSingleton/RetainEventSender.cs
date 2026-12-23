using Analytics;
using Google.Protobuf.WellKnownTypes;
using Vms.Fs;

namespace VmsAnalyticsSingleton;

/// <summary>One RetainEvent call, with every value frozen by the delivery journal.</summary>
public sealed record RetainEventCall(
  string EventId,
  string CameraId,
  DateTime DetectedAtUtc,
  string ObjectId,
  uint TimeoutSeconds,
  string DeliveryKey,
  DetectionKind Kind,
  float Confidence,
  long TrackId);

public sealed record RetainEventOutcome(bool Succeeded, Guid? EventUuid);

/// <summary>Narrow boundary around the VmsFs RetainEvent RPC so retries can be tested.</summary>
public interface IRetainEventSender
{
  Task<RetainEventOutcome> SendAsync(RetainEventCall call, CancellationToken ct);
}

public sealed class FsRetainEventSender(
  CameraServerCache serverCache,
  ServerPairRegistry serverPairRegistry,
  ILogger<FsRetainEventSender> logger) : IRetainEventSender
{
  public async Task<RetainEventOutcome> SendAsync(RetainEventCall call, CancellationToken ct)
  {
    try
    {
      var serverId = await serverCache.GetServerIdAsync(call.CameraId, ct);
      var fsClient = serverPairRegistry.GetFsClient(serverId);
      var request = new RetainEventRequest
      {
        EventId = call.EventId,
        CameraId = call.CameraId,
        AlarmStartTs = Timestamp.FromDateTime(
          DateTime.SpecifyKind(call.DetectedAtUtc, DateTimeKind.Utc)),
        // Per-watch, configured alongside the rest of the watch — the mirror of
        // OnvifAlarmFilter.timeout_seconds for the analytics source.
        TimeoutSeconds = Math.Max(1u, call.TimeoutSeconds),
        ObjectId = call.ObjectId,
        DeliveryKey = call.DeliveryKey,
      };
      var status = await fsClient.RetainEventAsync(request, cancellationToken: ct);
      logger.LogInformation(
        "Camera {CameraId}: RetainEvent returned {Status} (kind={Kind}, confidence={Confidence:F2}, track={TrackId})",
        call.CameraId, status.Status, call.Kind, call.Confidence, call.TrackId);
      return Guid.TryParse(status.EventUuid, out var uuid)
        ? new RetainEventOutcome(true, uuid)
        : new RetainEventOutcome(false, null);
    }
    catch (OperationCanceledException) when (ct.IsCancellationRequested)
    {
      throw;
    }
    catch (Exception ex)
    {
      logger.LogWarning(ex,
        "RetainEvent failed for camera '{CameraId}' (kind={Kind}, confidence={Confidence:F2})",
        call.CameraId, call.Kind, call.Confidence);
      return new RetainEventOutcome(false, null);
    }
  }
}
