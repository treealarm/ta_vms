using System.Collections.Generic;

namespace VmsMap.Domain
{
  // One journal page and whether at least one more matching, visible event lies beyond its last
  // row in the requested direction. HasMore is computed from a count+1 fetch, never from the
  // page's length: a page can be short only when the journal is exhausted.
  public sealed record EventPage(IReadOnlyList<EventDTO> Events, bool HasMore);
}
