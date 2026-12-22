using System.Collections.Concurrent;
using System.Security.Cryptography;

namespace VmsAnalyticsSingleton;

// Per-camera watch incarnation. StartWatch increments it; DetectionEvent echoes it. A late event
// from a stopped or old watch of the same camera id belongs to an older generation and is
// dropped, even after the camera was restored and its watch started again.
//
// The first generation of a process is random, not 1: after a restart a worker may still deliver
// an event queued by the previous watch, and its old generation must not collide with the new
// process's first one.
public sealed class WatchGenerationTracker
{
  private readonly ConcurrentDictionary<string, ulong> _current = new(StringComparer.Ordinal);
  private readonly Func<ulong> _seed;

  public WatchGenerationTracker() : this(RandomSeed)
  {
  }

  internal WatchGenerationTracker(Func<ulong> seed)
  {
    _seed = seed;
  }

  public ulong Next(string cameraId) =>
    _current.AddOrUpdate(
      cameraId,
      _ => Normalize(_seed()),
      (_, previous) => previous == ulong.MaxValue ? 1 : previous + 1);

  public bool IsCurrent(string cameraId, ulong generation) =>
    _current.TryGetValue(cameraId, out var current) && current == generation;

  public ulong Current(string cameraId) =>
    _current.TryGetValue(cameraId, out var current) ? current : 0;

  private static ulong Normalize(ulong seed) => seed == 0 ? 1 : seed;

  private static ulong RandomSeed()
  {
    Span<byte> bytes = stackalloc byte[sizeof(ulong)];
    RandomNumberGenerator.Fill(bytes);
    return Normalize(BitConverter.ToUInt64(bytes));
  }
}
