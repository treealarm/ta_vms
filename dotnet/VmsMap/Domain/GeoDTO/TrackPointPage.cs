using System.Collections.Generic;

namespace VmsMap.Domain
{
  /// <summary>
  /// One window of track points as a box read answers it: the points, and whether the window held
  /// more than the limit so part of it was cut. The cut part is always the far end of the order —
  /// the oldest points of a newest-first read — so the answer stays the part worth showing.
  /// </summary>
  public record TrackPointPage(List<TrackPointDTO> Tracks, bool Truncated);
}
