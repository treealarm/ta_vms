using Vms.Fs;

namespace web_srv;

/// <summary>The final page of retention event groups and the cursor for the next request.</summary>
public sealed record RetentionEventsListing(
  IReadOnlyList<FsFanOutMerge.RetentionEventGroup> Groups,
  bool HasMore,
  DateTime? NextBeforeAlarmStart,
  string? NextBeforeEventId,
  IReadOnlyList<FsFanOutFailure> Failures,
  DateTime? RetryBeforeAlarmStart,
  string? RetryBeforeEventId)
{
  /// <summary>At least one FS source did not answer (error or cooldown skip): the page is partial.</summary>
  public bool Incomplete => Failures.Count > 0;
}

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
  private const int CompletionBatchSize = 50;

  public delegate Task<FsFanOutBatch<ListRetentionEventsResponse>> FetchEpisodes(
    IReadOnlyList<string> eventIds, CancellationToken ct);

  public static async Task<RetentionEventsListing> BuildPageAsync(
    FsFanOutBatch<ListRetentionEventsResponse> responses,
    Func<string, bool> cameraVisible,
    int pageLimit,
    DateTime? beforeAlarmStart,
    string? beforeEventId,
    FetchEpisodes fetchEpisodes,
    CancellationToken ct)
  {
    var failures = new List<FsFanOutFailure>(responses.Failures);
    var page = FsFanOutMerge.MergeRetentionEvents(
      responses.Results, cameraVisible, pageLimit, beforeAlarmStart, beforeEventId);
    var groups = page.Groups.ToList();

    // Whenever an instance stopped at its local limit, any shown group may have older episodes
    // hidden behind that limit — even when every episode already fetched for it is newer than the
    // floor. Re-fetch every shown group, not only those whose earliest fetched episode reaches
    // the floor. The work is batched so a large page does not put all groups into one gRPC
    // response, and fetched episodes are merged by (FsId, EventUuid): if a node does not answer
    // the completion fan-out, episodes already obtained from it remain in the group.
    if (page.CompletionBoundary is not null && groups.Count > 0)
    {
      var eventIds = groups
        .Select(g => g.EventId)
        .Distinct(StringComparer.Ordinal)
        .ToList();
      var fetchedByEvent = new Dictionary<string, List<FsFanOutMerge.RetentionEpisode>>(
        StringComparer.Ordinal);
      for (var offset = 0; offset < eventIds.Count; offset += CompletionBatchSize)
      {
        var batch = eventIds.Skip(offset).Take(CompletionBatchSize).ToList();
        var completed = await fetchEpisodes(batch, ct);
        failures.AddRange(completed.Failures);
        foreach (var episode in completed.Results.SelectMany(r => r.Value.Events
          .Where(e => cameraVisible(e.CameraId))
          .Select(e => new FsFanOutMerge.RetentionEpisode(r.FsId, e))))
        {
          if (!fetchedByEvent.TryGetValue(episode.Row.EventId, out var episodes))
          {
            episodes = [];
            fetchedByEvent[episode.Row.EventId] = episodes;
          }
          episodes.Add(episode);
        }
      }

      groups = groups
        .Select(g =>
        {
          if (!fetchedByEvent.TryGetValue(g.EventId, out var fresh) || fresh.Count == 0)
            return g;
          var merged = new Dictionary<(string FsId, string EventUuid),
            FsFanOutMerge.RetentionEpisode>();
          foreach (var episode in g.Episodes)
            merged[(episode.FsId, episode.Row.EventUuid)] = episode;
          foreach (var episode in fresh)
            merged[(episode.FsId, episode.Row.EventUuid)] = episode;
          return new FsFanOutMerge.RetentionEventGroup(
            g.EventId, FsFanOutMerge.OrderEpisodes(merged.Values));
        })
        .ToList();
    }

    var dedupedFailures = failures
      .GroupBy(f => (f.FsId, f.Reason, f.SkippedByCooldown))
      .Select(g => g.First())
      .OrderBy(f => f.FsId, StringComparer.Ordinal)
      .ThenBy(f => f.Reason, StringComparer.Ordinal)
      .ToList();
    return new RetentionEventsListing(
      groups,
      page.HasMore,
      page.NextBeforeAlarmStart,
      page.NextBeforeEventId,
      dedupedFailures,
      beforeAlarmStart,
      beforeEventId);
  }
}
