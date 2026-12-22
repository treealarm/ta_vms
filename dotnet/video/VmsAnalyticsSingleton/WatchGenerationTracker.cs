using System.Collections.Concurrent;

namespace VmsAnalyticsSingleton;

// Per-camera watch incarnation. StartWatch increments it; DetectionEvent echoes it. A late event
// from a stopped or old watch of the same camera id belongs to an older generation and is
// dropped, even after the camera was restored and its watch started again.
public sealed class WatchGenerationTracker
{
  private readonly ConcurrentDictionary<string, ulong> _current = new(StringComparer.Ordinal);

  public ulong Next(string cameraId) =>
    _current.AddOrUpdate(cameraId, 1, (_, previous) => previous + 1);

  public bool IsCurrent(string cameraId, ulong generation) =>
    _current.TryGetValue(cameraId, out var current) && current == generation;

  public ulong Current(string cameraId) =>
    _current.TryGetValue(cameraId, out var current) ? current : 0;
}
