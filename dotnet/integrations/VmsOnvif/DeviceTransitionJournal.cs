using System.Collections.Concurrent;
using Google.Protobuf;
using Google.Protobuf.WellKnownTypes;
using OnvifLib;
using Vms.Reactions;

namespace VmsOnvif;

/// <summary>
/// Durable record of a device transition on a Node (plan 47e §3.1). The state service calls it
/// before it marks the transition as published or hands it to a queue that may drop it; a false
/// answer leaves the transition pending for retry with the same delivery key.
/// </summary>
public interface IDeviceTransitionRecorder
{
  bool TryRecord(DeviceEvent evt);
}

/// <summary>The legacy contour has no local reactions database: every transition proceeds.</summary>
public sealed class NullDeviceTransitionRecorder : IDeviceTransitionRecorder
{
  public bool TryRecord(DeviceEvent evt) => true;
}

/// <summary>
/// ONVIF's transition recorder backed by the Node's local reactions ingress journal. The key is
/// the fact key the journal stores — source, camera, part kind, token, epoch and seq — so the
/// retry of one transition repeats the same request and the journal stays idempotent.
/// </summary>
public sealed class DaprDeviceTransitionRecorder(
  ReactionsService.ReactionsServiceClient client,
  ILogger<DaprDeviceTransitionRecorder> logger) : IDeviceTransitionRecorder
{
  private static readonly TimeSpan CallTimeout = TimeSpan.FromSeconds(5);

  public bool TryRecord(DeviceEvent evt)
  {
    var deliveryKey = DeliveryKey(evt);
    var request = new AcceptFactRequest
    {
      DeliveryKey = deliveryKey,
      SourceKind = "camera",
      SourceId = evt.CameraId,
      PartKind = DeviceJson.KindName(evt.Kind),
      PartToken = evt.Token,
      Initialized = evt.Initialized,
      PolarityKnown = evt.PolarityKnown,
      Previous = evt.Previous?.ToString() ?? string.Empty,
      ObservedAt = Timestamp.FromDateTime(evt.ObservedAt.UtcDateTime),
      Epoch = evt.Epoch,
      Seq = evt.Seq,
      ParametersJson = ByteString.CopyFromUtf8("{}"),
    };
    if (evt.Contact is not null)
      request.Contact = evt.Contact;
    if (evt.Active.HasValue)
      request.Active = evt.Active.Value;

    try
    {
      var response = client.AcceptFactAsync(
        request, deadline: DateTime.UtcNow.Add(CallTimeout)).GetAwaiter().GetResult();
      if (response.Accepted)
        return true;
      logger.LogWarning("Ingress journal refused device transition '{DeliveryKey}'", deliveryKey);
      return false;
    }
    catch (Exception ex)
    {
      // The caller keeps the transition pending and retries with the same key; nothing was
      // marked as published yet.
      logger.LogWarning(ex, "Recording device transition '{DeliveryKey}' failed", deliveryKey);
      return false;
    }
  }

  public static string DeliveryKey(DeviceEvent evt) =>
    $"onvif:{evt.CameraId}:{DeviceJson.KindName(evt.Kind)}:{evt.Token}:{evt.Epoch}:{evt.Seq}";
}

/// <summary>
/// One epoch per process and a monotonic sequence per (camera, part kind, token), owned by the
/// state service so a transition carries its fact key before it is recorded or published.
/// </summary>
public sealed class DeviceEventSequencer
{
  private readonly ConcurrentDictionary<(string Camera, DeviceIoKind Kind, string Token), long>
    _sequences = new();

  public string Epoch { get; } = Guid.NewGuid().ToString();

  public (string Epoch, long Seq) Next(string cameraId, DeviceIoKind kind, string token)
  {
    var key = (cameraId, kind, token);
    return (Epoch, _sequences.AddOrUpdate(key, 1, (_, value) => value + 1));
  }
}
