using System.Collections.Concurrent;
using Analytics;

namespace VmsAnalytics;

// Per-(watch_id, track_id, kind) cooldown — the same physical detection shouldn't retrigger
// RetainEvent/persist every sampled frame while the track stays in view. Keyed per-kind too:
// a single tracked person legitimately produces both a `person` and a `face` event around the
// same instant, and those are distinct detections, not repeats of each other. Unassociated
// plates all carry track_id 0 and have no parent identity, so their embedding slot separates
// them instead of making every plate on the camera share one window. The worker selects
// event-candidate frames at this same window (WatchRequest.EventIntervalSec); this debouncer stays
// as the guard for worker restart/watch-rebuild boundaries and is only advanced by candidates.
public sealed class DetectionDebouncer(TimeSpan window)
{
  // Evict entries idle for this many windows — a track that quiet for that long is gone for
  // good (video_a drops unmatched tracks per frame), so its entry would otherwise leak forever.
  private const int EvictAfterWindows = 10;
  private const int EvictionThreshold = 1024;

  private readonly ConcurrentDictionary<(string WatchId, long TrackId, DetectionKind Kind, long Slot), DateTime> _lastSeen = new();

  public bool ShouldProcess(
    string watchId, long trackId, DetectionKind kind, DateTime now, long embeddingSlot = 0)
  {
    if (_lastSeen.Count > EvictionThreshold)
      Evict(now);

    var slot = kind == DetectionKind.LicensePlate && trackId == 0 ? embeddingSlot : 0;
    var key = (watchId, trackId, kind, slot);
    if (_lastSeen.TryGetValue(key, out var last) && now - last < window)
      return false;
    _lastSeen[key] = now;
    return true;
  }

  private void Evict(DateTime now)
  {
    foreach (var (key, last) in _lastSeen)
    {
      if (now - last > window * EvictAfterWindows)
        _lastSeen.TryRemove(key, out _);
    }
  }
}
