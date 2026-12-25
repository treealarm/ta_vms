namespace VmsFs;

public sealed record FsActivityEntry(
  Guid     ClipUid,
  string   FilePath,
  string   CameraId,
  string   StreamName,
  bool     Retained,
  long     SizeBytes,
  DateTime OccurredAt,
  // "ingested" | "deleted" | "metadata-dropped" (SizeBytes carries the dropped frame count, and
  // ClipUid/FilePath are empty — the frames landed on no clip, which is the point of the entry).
  string   EventType,
  DateTime? EndTs);

public sealed class FsActivityLog
{
  private const int Max = 200;
  private readonly object _lock = new();
  private readonly Queue<FsActivityEntry> _queue = new(Max);

  public void Record(FsActivityEntry entry)
  {
    lock (_lock)
    {
      if (_queue.Count >= Max)
        _queue.Dequeue();
      _queue.Enqueue(entry);
    }
  }

  public IReadOnlyList<FsActivityEntry> GetRecent(int limit)
  {
    lock (_lock)
      return _queue
        .OrderByDescending(e => e.OccurredAt)
        .ThenBy(e => e.ClipUid)
        .ThenBy(e => e.FilePath, StringComparer.Ordinal)
        .ThenBy(e => e.EventType, StringComparer.Ordinal)
        .Take(Math.Clamp(limit, 1, Max))
        .ToList();
  }
}
