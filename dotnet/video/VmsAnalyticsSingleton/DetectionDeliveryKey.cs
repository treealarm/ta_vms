using System.Globalization;

namespace VmsAnalyticsSingleton;

/// <summary>
/// Stable key of one detection save operation: (camera_id, track_id, kind, detected_at).
/// detected_at is the worker's frame timestamp, canonicalised to UTC at microsecond precision
/// (PostgreSQL's timestamptz precision), so a redelivery of the same protobuf event produces the
/// same key. kind is part of the key because face and license plate detections share their parent
/// person's track_id.
/// </summary>
public sealed record DetectionDeliveryKey(
  string CameraId, long TrackId, string Kind, DateTime DetectedAtUtc)
{
  public static DetectionDeliveryKey Create(
    string cameraId, long trackId, string kind, DateTime detectedAt)
  {
    var normalizedCamera = Guid.TryParse(cameraId, out var cameraGuid)
      ? cameraGuid.ToString()
      : cameraId;
    return new DetectionDeliveryKey(
      normalizedCamera, trackId, kind, CanonicalUtc(detectedAt));
  }

  /// <summary>UTC with PostgreSQL microsecond precision.</summary>
  public static DateTime CanonicalUtc(DateTime value)
  {
    var utc = value.Kind switch
    {
      DateTimeKind.Utc => value,
      DateTimeKind.Local => value.ToUniversalTime(),
      _ => DateTime.SpecifyKind(value, DateTimeKind.Utc),
    };
    var ticks = utc.Ticks - utc.Ticks % 10;
    return new DateTime(ticks, DateTimeKind.Utc);
  }

  /// <summary>Canonical string passed to VmsFs as RetainEventRequest.delivery_key.</summary>
  public string Canonical =>
    string.Create(
      CultureInfo.InvariantCulture,
      $"{CameraId}|{TrackId}|{Kind}|{DetectedAtUtc:O}");
}

/// <summary>Values stored as text states in detection_deliveries.</summary>
public static class DeliveryStates
{
  public const string Pending = "pending";
  public const string Started = "started";
  public const string Done = "done";
  public const string Failed = "failed";
  public const string Skipped = "skipped";
}
