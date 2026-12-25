using System.Text;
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

  // PostgreSQL COLLATE "C" orders UTF-8 bytes, while StringComparer.Ordinal orders UTF-16 code
  // units: supplementary characters (U+10000+) sort before U+E000..U+FFFF ordinal, the reverse of
  // their UTF-8 byte order. Both sides of the fan-out use this comparator instead.
  public static int CompareEventIdsUtf8(string? left, string? right)
  {
    if (ReferenceEquals(left, right))
      return 0;
    if (left is null)
      return -1;
    if (right is null)
      return 1;
    var leftBytes = Encoding.UTF8.GetBytes(left);
    var rightBytes = Encoding.UTF8.GetBytes(right);
    var shared = Math.Min(leftBytes.Length, rightBytes.Length);
    for (var i = 0; i < shared; i++)
    {
      var diff = leftBytes[i] - rightBytes[i];
      if (diff != 0)
        return diff < 0 ? -1 : 1;
    }
    return leftBytes.Length.CompareTo(rightBytes.Length);
  }

  public static readonly IComparer<string> EventIdComparer =
    Comparer<string>.Create((left, right) => CompareEventIdsUtf8(left, right));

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
    DateTime? CompletionBoundary,
    DateTime? NextBeforeAlarmStart,
    string? NextBeforeEventId);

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
    RetentionEventRow? floorRow = null;
    foreach (var response in responses)
    {
      // Rights filtering happens before the floor as well as before grouping: a hidden row must
      // not become the floor cursor returned to the client, since that would disclose its
      // event_id and timestamp. In the normal path VmsFs applies camera_ids before its limit, so
      // this only matters for an older or mocked instance that returned extra rows.
      var visible = response.Value.Events
        .Where(e => cameraVisible(e.CameraId))
        .ToList();

      // The common completeness floor is the newest last visible row among instances that
      // stopped at their local limit. An instance's rows beyond its last row are unknown, so the
      // page may not advance past the newest such boundary: otherwise a quiet instance's older
      // rows would move the cursor past rows the busy instance has not returned yet.
      if (response.Value.HasMore && visible.Count > 0)
      {
        var last = visible[^1];
        if (floorRow is null || IsNewerBoundary(last, floorRow))
          floorRow = last;
      }
      episodes.AddRange(visible.Select(e => new RetentionEpisode(response.FsId, e)));
    }

    var allGroups = episodes
      .GroupBy(e => e.Row.EventId)
      .Select(g => new RetentionEventGroup(g.Key, OrderEpisodes(g)))
      .Where(g => FollowsCursor(g, beforeAlarmStart, beforeEventId))
      .Where(g => floorRow is null || !IsAfterBoundary(g, floorRow))
      .OrderByDescending(g => g.LatestAlarmStart)
      .ThenBy(g => g.EventId, EventIdComparer)
      .ToList();

    var groups = allGroups.Take(pageLimit).ToList();
    var hasMore = floorRow is not null || allGroups.Count > pageLimit;
    // The cursor is built before the controller completes the shown groups: completion may add
    // episodes newer than the fetched window and raise a group's LatestAlarmStart, which would
    // send the next page back to a cursor it already moved past.
    DateTime? nextBeforeAlarmStart = null;
    string? nextBeforeEventId = null;
    if (allGroups.Count > pageLimit)
    {
      var lastShown = groups[^1];
      nextBeforeAlarmStart = lastShown.LatestAlarmStart;
      nextBeforeEventId = lastShown.EventId;
    }
    else if (floorRow is not null)
    {
      nextBeforeAlarmStart = floorRow.AlarmStartTs.ToDateTime();
      nextBeforeEventId = floorRow.EventId;
    }

    return new RetentionEventsPage(
      groups,
      hasMore,
      floorRow?.AlarmStartTs.ToDateTime(),
      nextBeforeAlarmStart,
      nextBeforeEventId);
  }

  // Row order is (alarm_start_ts DESC, event_id ASC, event_uuid ASC): the newer boundary is the
  // greater timestamp, or at the same timestamp the smaller event id.
  private static bool IsNewerBoundary(RetentionEventRow candidate, RetentionEventRow current)
  {
    var ts = candidate.AlarmStartTs.ToDateTime().CompareTo(current.AlarmStartTs.ToDateTime());
    if (ts != 0)
      return ts > 0;
    var eventId = CompareEventIdsUtf8(candidate.EventId, current.EventId);
    if (eventId != 0)
      return eventId < 0;
    return string.CompareOrdinal(candidate.EventUuid, current.EventUuid) < 0;
  }

  // True when the group's key lies after the boundary in listing order and must wait for the
  // next page: its instances may still hold unseen rows beyond the boundary.
  private static bool IsAfterBoundary(RetentionEventGroup group, RetentionEventRow boundary)
  {
    var ts = group.LatestAlarmStart.CompareTo(boundary.AlarmStartTs.ToDateTime());
    if (ts != 0)
      return ts < 0;
    return CompareEventIdsUtf8(group.EventId, boundary.EventId) > 0;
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
      && CompareEventIdsUtf8(group.EventId, beforeEventId) > 0;
  }
}
