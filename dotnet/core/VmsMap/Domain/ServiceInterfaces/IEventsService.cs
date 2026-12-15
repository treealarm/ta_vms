
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace VmsMap.Domain
{
  public interface IEventsService
  {
    /// <summary>
    /// Inserts the events that are not in the journal yet, and answers the ids it actually inserted.
    /// A redelivery is a no-op, which is what makes deterministic ids and the outbox row written
    /// beside them safe to replay.
    /// </summary>
    Task<IReadOnlyList<string>> InsertManyAsync(List<EventDTO> newObjs);

    /// <summary>
    /// One page of the journal. The scope is applied before the keyset cursor and the page is
    /// cut, so a page is short only when the visible journal is exhausted; the extra fetched row
    /// is how HasMore is told from the page's length. Callers that pass <c>NodeScope.All</c> must
    /// do so deliberately: there is no unscoped overload.
    /// </summary>
    Task<EventPage> GetEventsPageAsync(
      SearchEventFilterDTO filter, NodeScope scope, CancellationToken ct);

    /// <summary>One journal row with its props, or null when the journal has no such id.</summary>
    Task<EventDTO?> GetByIdAsync(Guid id);
  }
}
