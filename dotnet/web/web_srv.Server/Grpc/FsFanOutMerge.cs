using Vms.Fs;

namespace web_srv;

/// <summary>
/// Merging the answers of several Fs instances into one listing.
/// </summary>
/// <remarks>
/// After ta_fs moved to a database per node, a system-wide listing is the union of independent
/// databases. The order is full and deterministic: the listing's own key first, then the fs_id,
/// then the row's stable id (a UUID, or the path where the row has no UUID). A limit is applied to
/// the merged result, never per instance alone; each instance's own top-N is requested with the
/// same limit so no row that belongs to the global top-N can be missing from its answer.
///
/// Paging over the fan-out is keyset semantics among the rows still present: it is not a snapshot
/// across several databases. Rows inserted or deleted between two page requests are seen or absent
/// according to when each database answers. <see cref="MergeRetentionEvents"/> keeps the existing
/// group-granular compromise: a group whose episodes straddle the page boundary may reappear
/// partially on the next page rather than be dropped.
/// </remarks>
public static class FsFanOutMerge
{
  public static IReadOnlyList<(string FsId, FsFileEvent Event)> MergeFsActivity(
    IReadOnlyList<FsFanOutResult<GetFsActivityResponse>> responses, int limit) =>
    responses
      .SelectMany(r => r.Value.Events.Select(e => (r.FsId, Event: e)))
      .OrderByDescending(x => x.Event.OccurredAt.ToDateTime())
      .ThenBy(x => x.FsId, StringComparer.Ordinal)
      .ThenBy(x => x.Event.ClipUid, StringComparer.Ordinal)
      .ThenBy(x => x.Event.FilePath, StringComparer.Ordinal)
      .ThenBy(x => x.Event.EventType, StringComparer.Ordinal)
      .Take(limit)
      .ToList();

  public static IReadOnlyList<(string FsId, SourceOutageRow Outage)> MergeSourceOutages(
    IReadOnlyList<FsFanOutResult<ListSourceOutagesResponse>> responses,
    Func<SourceOutageRow, bool> inScope,
    int limit) =>
    responses
      .SelectMany(r => r.Value.Outages.Where(inScope).Select(o => (r.FsId, Outage: o)))
      .OrderByDescending(x => x.Outage.StartedTs.ToDateTime())
      .ThenBy(x => x.FsId, StringComparer.Ordinal)
      .ThenBy(x => x.Outage.OutageUid, StringComparer.Ordinal)
      .Take(limit)
      .ToList();

  public static IReadOnlyList<(string FsId, ExportFileInfo File)> MergeExportFiles(
    IReadOnlyList<FsFanOutResult<ListExportFilesResponse>> responses) =>
    responses
      .SelectMany(r => r.Value.Files.Select(f => (r.FsId, File: f)))
      .OrderByDescending(x => x.File.CreatedTs?.ToDateTime() ?? DateTime.MinValue)
      .ThenBy(x => x.FsId, StringComparer.Ordinal)
      .ThenBy(x => x.File.RelPath, StringComparer.Ordinal)
      .ToList();

  /// <summary>An episode row together with the instance whose database returned it.</summary>
  public sealed record RetentionEpisode(string FsId, RetentionEventRow Row);

  public sealed record RetentionEventGroup(string EventId, IReadOnlyList<RetentionEpisode> Episodes)
  {
    public DateTime EarliestAlarmStart => Episodes.Min(e => e.Row.AlarmStartTs.ToDateTime());
    public DateTime LatestAlarmStart => Episodes.Max(e => e.Row.AlarmStartTs.ToDateTime());
  }

  // Episodes within a group: oldest first, then the instance (a synthetic UUID collision across
  // databases must still order deterministically), then the episode's own UUID.
  public static IReadOnlyList<RetentionEpisode> OrderEpisodes(IEnumerable<RetentionEpisode> episodes) =>
    episodes
      .OrderBy(e => e.Row.AlarmStartTs.ToDateTime())
      .ThenBy(e => e.FsId, StringComparer.Ordinal)
      .ThenBy(e => e.Row.EventUuid, StringComparer.Ordinal)
      .ToList();

  public sealed record RetentionEventsPage(
    IReadOnlyList<RetentionEventGroup> Groups,
    bool HasMore,
    bool MoreOnInstance,
    DateTime? OldestFetched);

  /// <param name="beforeAlarmStart">The previous page's last group's latest alarm start.</param>
  /// <param name="beforeEventId">
  /// The previous page's last group's event id. Together with the timestamp it is the composite
  /// keyset cursor: groups with the same latest alarm start are ordered by event id, and the next
  /// page continues strictly after that pair. Null keeps the old timestamp-only boundary, where
  /// everything at or after the timestamp is excluded.
  /// </param>
  public static RetentionEventsPage MergeRetentionEvents(
    IReadOnlyList<FsFanOutResult<ListRetentionEventsResponse>> responses,
    Func<string, bool> cameraVisible,
    int pageLimit,
    DateTime? beforeAlarmStart,
    string? beforeEventId)
  {
    var episodes = new List<RetentionEpisode>();
    var moreOnInstance = false;
    foreach (var response in responses)
    {
      if (response.Value.HasMore)
        moreOnInstance = true;
      episodes.AddRange(response.Value.Events
        .Where(e => cameraVisible(e.CameraId))
        .Select(e => new RetentionEpisode(response.FsId, e)));
    }

    var allGroups = episodes
      .GroupBy(e => e.Row.EventId)
      .Select(g => new RetentionEventGroup(g.Key, OrderEpisodes(g)))
      .Where(g => FollowsCursor(g, beforeAlarmStart, beforeEventId))
      .OrderByDescending(g => g.LatestAlarmStart)
      .ThenBy(g => g.EventId, StringComparer.Ordinal)
      .ToList();

    var groups = allGroups.Take(pageLimit).ToList();
    var hasMore = moreOnInstance || allGroups.Count > pageLimit;
    return new RetentionEventsPage(
      groups,
      hasMore,
      moreOnInstance,
      episodes.Count == 0 ? null : episodes.Min(e => e.Row.AlarmStartTs.ToDateTime()));
  }

  // True when the group comes after the cursor in the listing order (latest alarm start
  // descending, then event id ascending). Null timestamp is the first page. At the cursor's own
  // timestamp the newer event id comes next; without an event id (the older timestamp-only
  // contract) the whole timestamp is already behind us.
  public static bool FollowsCursor(
    RetentionEventGroup group, DateTime? beforeAlarmStart, string? beforeEventId)
  {
    if (beforeAlarmStart is null)
      return true;
    var latest = group.LatestAlarmStart;
    var before = beforeAlarmStart.Value;
    if (latest < before)
      return true;
    if (latest > before)
      return false;
    return beforeEventId is not null
      && string.CompareOrdinal(group.EventId, beforeEventId) > 0;
  }
}
