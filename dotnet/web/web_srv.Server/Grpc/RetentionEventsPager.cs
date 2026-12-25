using Vms.Fs;

namespace web_srv;

/// <summary>The final page of retention event groups and the cursor for the next request.</summary>
public sealed record RetentionEventsListing(
  IReadOnlyList<FsFanOutMerge.RetentionEventGroup> Groups,
  bool HasMore,
  DateTime? NextBeforeAlarmStart,
  string? NextBeforeEventId);

/// <summary>
/// Assembles one group-granular page of retention events from a fan-out, including the completion
/// pass that fills episodes hidden behind an instance's local limit for the groups already shown.
/// </summary>
/// <remarks>
/// The cursor is decided by <see cref="FsFanOutMerge.MergeRetentionEvents"/> before completion:
/// completion may raise a group's LatestAlarmStart by adding episodes newer than the fetched
/// window, and a cursor built from the completed group would point back at a page already served.
/// The common completeness floor in the merge also stops a quiet instance's older events from
/// moving the cursor past rows a busy instance has not returned yet.
/// </remarks>
public static class RetentionEventsPager
{
  public delegate Task<IReadOnlyList<FsFanOutResult<ListRetentionEventsResponse>>> FetchEpisodes(
    IReadOnlyList<string> eventIds, CancellationToken ct);

  public static async Task<RetentionEventsListing> BuildPageAsync(
    IReadOnlyList<FsFanOutResult<ListRetentionEventsResponse>> responses,
    Func<string, bool> cameraVisible,
    int pageLimit,
    DateTime? beforeAlarmStart,
    string? beforeEventId,
    FetchEpisodes fetchEpisodes,
    CancellationToken ct)
  {
    var page = FsFanOutMerge.MergeRetentionEvents(
      responses, cameraVisible, pageLimit, beforeAlarmStart, beforeEventId);
    var groups = page.Groups.ToList();

    // A shown group whose oldest fetched episode sits at or below the common floor may have older
    // episodes beyond the local limit, making its badge/earliest/episode-tree wrong. Re-fetch the
    // full episode set for exactly those shown groups. When no group reaches the floor, no extra
    // round-trip is needed.
    if (page.CompletionBoundary is { } boundary && groups.Count > 0)
    {
      var incompleteIds = groups
        .Where(g => g.EarliestAlarmStart <= boundary)
        .Select(g => g.EventId)
        .Distinct(StringComparer.Ordinal)
        .ToList();
      if (incompleteIds.Count > 0)
      {
        var fullResponses = await fetchEpisodes(incompleteIds, ct);
        var episodesByEvent = fullResponses
          .SelectMany(r => r.Value.Events
            .Where(e => cameraVisible(e.CameraId))
            .Select(e => new FsFanOutMerge.RetentionEpisode(r.FsId, e)))
          .GroupBy(e => e.Row.EventId)
          .ToDictionary(
            g => g.Key,
            g => new FsFanOutMerge.RetentionEventGroup(
              g.Key,
              FsFanOutMerge.OrderEpisodes(g)));
        groups = groups
          .Select(g => episodesByEvent.TryGetValue(g.EventId, out var complete) ? complete : g)
          .ToList();
      }
    }

    return new RetentionEventsListing(
      groups,
      page.HasMore,
      page.NextBeforeAlarmStart,
      page.NextBeforeEventId);
  }
}
