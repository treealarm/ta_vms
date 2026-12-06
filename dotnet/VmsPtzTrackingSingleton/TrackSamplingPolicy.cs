namespace VmsPtzTrackingSingleton;

/// <summary>
/// Decides whether a detection becomes the next point of its track.
/// </summary>
/// <remarks>
/// <para>
/// Three rules, and the order between them is what makes a line and not a cloud: the first point
/// is always written; a later one is written when the object has moved <paramref name="distanceM"/>
/// and at least <paramref name="interval"/> has passed; and a stationary object is still written
/// once per <paramref name="heartbeat"/>, so the history answers "how long was it there" as well
/// as "where did it go".
/// </para>
/// <para>
/// The client breaks a line after a pause longer than its own gap. The heartbeat is deliberately
/// shorter than that gap: a standing object must not cut its own track.
/// </para>
/// <para>
/// Only the recorder's worker touches an instance — a plain dictionary is enough. Entries are
/// dropped once they have been idle longer than <paramref name="keepFor"/>, so a camera that sees
/// hundreds of tracks a day does not grow this without bound.
/// </para>
/// </remarks>
public sealed class TrackSamplingPolicy(
  TimeSpan interval,
  double distanceM,
  TimeSpan heartbeat,
  TimeSpan keepFor)
{
  private static readonly TimeSpan CleanupInterval = TimeSpan.FromMinutes(1);

  private readonly Dictionary<Key, State> _last = new();
  private DateTime _lastCleanup = DateTime.MinValue;

  /// <summary>How many tracks the policy is holding state for; for diagnostics and tests.</summary>
  public int Tracked => _last.Count;

  /// <returns>True when this detection should be written.</returns>
  public bool ShouldWrite(
    string cameraId, string source, long trackId, double lat, double lon, DateTime at)
  {
    var key = new Key(cameraId, source, trackId);

    if (!_last.TryGetValue(key, out var last))
    {
      _last[key] = new State(lat, lon, at);
      CleanUp(at);
      return true;
    }

    // A late detection describes a place the track has already left; writing it would put the
    // points out of order.
    if (at <= last.At)
      return false;

    var elapsed = at - last.At;
    var moved = DistanceM(last.Lat, last.Lon, lat, lon);

    var write = elapsed >= heartbeat || (moved >= distanceM && elapsed >= interval);
    if (write)
      _last[key] = new State(lat, lon, at);

    CleanUp(at);
    return write;
  }

  private void CleanUp(DateTime now)
  {
    if (now - _lastCleanup < CleanupInterval)
      return;

    _lastCleanup = now;
    var stale = _last.Where(p => now - p.Value.At > keepFor).Select(p => p.Key).ToList();
    foreach (var key in stale)
      _last.Remove(key);
  }

  private static double DistanceM(double lat1, double lon1, double lat2, double lon2)
  {
    const double earthRadiusM = 6_371_000;

    var dLat = (lat2 - lat1) * Math.PI / 180;
    var dLon = (lon2 - lon1) * Math.PI / 180;
    var a = Math.Sin(dLat / 2) * Math.Sin(dLat / 2)
          + Math.Cos(lat1 * Math.PI / 180) * Math.Cos(lat2 * Math.PI / 180)
          * Math.Sin(dLon / 2) * Math.Sin(dLon / 2);
    return 2 * earthRadiusM * Math.Asin(Math.Min(1, Math.Sqrt(a)));
  }

  private readonly record struct Key(string CameraId, string Source, long TrackId);

  private readonly record struct State(double Lat, double Lon, DateTime At);
}
