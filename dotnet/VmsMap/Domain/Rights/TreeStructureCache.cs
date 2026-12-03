using System;
using System.Threading;

namespace VmsMap.Domain
{
  // One tree structure per process, refreshed at most every TTL. A cold load is serialized by
  // LoadGate: the next load starts GetModeAsync only after the previous one published, so
  // publication order matches the order of the database snapshots the loads were read from. A
  // slow query with an older snapshot therefore cannot overwrite a newer structure, and N
  // simultaneous misses load once — the waiters re-check the cache and hit.
  //
  // The cache holds no connection and does no querying: the load stays on the request's scoped
  // context, so a structure a request read itself comes from that request's snapshot ("fresh")
  // and may use Exclude/All. A cached structure may not: the caller falls back to Include.
  public sealed class TreeStructureCache
  {
    public static readonly TimeSpan DefaultTtl = TimeSpan.FromSeconds(5);

    private readonly TimeProvider _clock;
    private readonly TimeSpan _ttl;
    private Entry? _current;
    private long _hits;
    private long _misses;
    private long _loads;

    public TreeStructureCache(TimeProvider clock, TimeSpan? ttl = null)
    {
      _clock = clock ?? throw new ArgumentNullException(nameof(clock));
      _ttl = ttl ?? DefaultTtl;
    }

    // Serializes cold loads. The load itself runs on the caller's scoped context, so the gate
    // only orders the loads; it is not reentrant, and GetVisibleNodesAsync is never re-entered.
    public SemaphoreSlim LoadGate { get; } = new(1, 1);

    public long Hits => Interlocked.Read(ref _hits);
    public long Misses => Interlocked.Read(ref _misses);
    public long Loads => Interlocked.Read(ref _loads);

    // The TTL is measured from the moment of publication on the monotonic clock: a wall-clock
    // jump cannot make an entry look fresh or expired, and a slow load does not extend its life.
    public bool TryGet(out TreeStructure structure)
    {
      var current = Volatile.Read(ref _current);
      if (current is not null && _clock.GetElapsedTime(current.Stamp) < _ttl)
      {
        Interlocked.Increment(ref _hits);
        structure = current.Structure;
        return true;
      }

      Interlocked.Increment(ref _misses);
      structure = null!;
      return false;
    }

    // Called by the holder of LoadGate; Volatile.Write publishes the reference to every thread.
    public void Publish(TreeStructure structure)
    {
      Volatile.Write(ref _current, new Entry(structure, _clock.GetTimestamp()));
      Interlocked.Increment(ref _loads);
    }

    private sealed record Entry(TreeStructure Structure, long Stamp);
  }
}
