using System.Globalization;
using Google.Protobuf.WellKnownTypes;
using Vms.Map;

namespace VmsPtzTrackingSingleton;

/// <summary>
/// Writes recorded points through the map's own <c>UpdateTracks</c>: the map owns the tree, the
/// rights and the database, and resolves the camera id to the node the point belongs to.
/// </summary>
public sealed class MapTrackPointSink(MapService.MapServiceClient map) : ITrackPointSink
{
  public async Task WriteAsync(IReadOnlyList<RecordedTrackPoint> points, CancellationToken ct)
  {
    var list = new TrackPointList();

    foreach (var point in points)
    {
      var track = new TrackPoint
      {
        CameraId = point.CameraId,
        Timestamp = Timestamp.FromDateTime(DateTime.SpecifyKind(point.DetectedAt, DateTimeKind.Utc)),
        Figure = new GeoObject
        {
          Location = new Geometry { Type = "Point" },
        },
      };

      track.Figure.Location.Coord.Add(new Coordinate { Lat = point.Lat, Lon = point.Lon });
      track.ExtraProps.Add(new ExtraProperty
      {
        PropName = "track_id",
        StrVal = point.TrackId.ToString(CultureInfo.InvariantCulture),
      });
      track.ExtraProps.Add(new ExtraProperty { PropName = "source", StrVal = point.Source });
      track.ExtraProps.Add(new ExtraProperty
      {
        PropName = "kind",
        StrVal = TrackKinds.Word(point.Kind)!,
      });

      list.Tracks.Add(track);
    }

    var status = await map.UpdateTracksAsync(list, cancellationToken: ct);
    if (!status.Success)
      throw new InvalidOperationException($"UpdateTracks refused the batch: {status.Message}");
  }
}
