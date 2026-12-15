using Vms.Analytics;
using VmsPtzTrackingSingleton.Geo;

namespace VmsPtzTrackingSingleton;

/// <summary>The live detection stream, as the recorder consumes it; separate for the tests.</summary>
public interface IDetectionStream
{
  Task ConsumeAsync(Action<string, DetectionSample> dispatch, CancellationToken ct);
}

/// <summary>Whether a camera records tracks. Read through a cache, not from VmsCfg per detection.</summary>
public interface ITrackSettingsSource
{
  Task<bool> StoreTracksAsync(string cameraId, CancellationToken ct);
}

/// <summary>A camera's spatial model, fitted and cached, or null when it has no placement.</summary>
public interface ISpatialModelSource
{
  Task<CachedLookup<CameraSpatialModel>> LookupAsync(string cameraId, bool fresh, CancellationToken ct);
}

/// <summary>Where a recorded point goes: the map's own store.</summary>
public interface ITrackPointSink
{
  Task WriteAsync(IReadOnlyList<RecordedTrackPoint> points, CancellationToken ct);
}

/// <summary>One point ready to be written: where, when, which camera and which detector track.</summary>
public sealed record RecordedTrackPoint(
  string CameraId,
  string Source,
  long TrackId,
  DetectionKind Kind,
  double Lat,
  double Lon,
  DateTime DetectedAt);

/// <summary>The classes a track is written for, and the words the map and the browser use.</summary>
public static class TrackKinds
{
  /// <returns>Null for a class whose boxes say nothing about the ground (a face, a plate).</returns>
  public static string? Word(DetectionKind kind) => kind switch
  {
    DetectionKind.Person => "person",
    DetectionKind.Vehicle => "vehicle",
    DetectionKind.Animal => "animal",
    _ => null,
  };
}

/// <summary>Where a detection box touches the ground, in WGS84.</summary>
public static class GroundPoint
{
  /// <summary>
  /// The bottom centre of the box mapped through the camera's ground fit. The box is normalised
  /// (0..1), the same frame the fit works in — nothing is converted here.
  /// </summary>
  /// <returns>Null when the camera has no ground fit, or the point is beyond the horizon.</returns>
  public static (double Lat, double Lon)? Project(CameraSpatialModel? model, DetectionSample sample)
  {
    if (model?.GroundFit is not { } fit)
      return null;

    var onGround = fit.Project(sample.Left + sample.Width / 2f, sample.Top + sample.Height);
    return onGround is { } enu ? model.Frame.FromEnu(enu) : null;
  }
}
