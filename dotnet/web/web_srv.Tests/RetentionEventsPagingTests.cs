using Dapr.Client;
using Google.Protobuf.WellKnownTypes;
using Vms.Fs;

namespace web_srv.Tests;

// The gateway pages retention events by group, while each FS instance pages episode rows with its
// own limit. These tests model those local queries and the completion pass, so cursor progress,
// missing groups, and the common instance floor are exercised end to end through the pager.
public sealed class RetentionEventsPagingTests
{
  private const string FsA = "vmsfs-a";
  private const string FsB = "vmsfs-b";
  private const string CameraA = "camera-a";
  private static readonly DateTime Base = new(2026, 12, 25, 10, 0, 0, DateTimeKind.Utc);
  private const int MaxPages = 50;
  private static readonly FsService.FsServiceClient DummyClient =
    new(DaprClient.CreateInvocationInvoker("no-such-fs"));

  [Fact]
  public async Task CompletionDoesNotRepeatTheCursorForAMultiEpisodeGroupAcrossLocalLimit()
  {
    var rows = new[]
    {
      Row("C", 57),
      Row("C", 47),
      Row("A", 39),
      Row("C", 16),
      Row("B", 15),
      Row("C", 3),
    };
    var instance = new LocalInstance(FsA, rows);

    var pages = await FetchAllAsync([instance], pageLimit: 1);

    var seen = pages.SelectMany(p => p.Groups).Select(g => g.EventId).ToHashSet(StringComparer.Ordinal);
    Assert.Equal(["A", "B", "C"], seen.Order(StringComparer.Ordinal));
    Assert.True(pages.Count <= MaxPages);
    // Every page after the first must strictly advance: equality is the old completion-pass loop.
    Assert.All(pages.Where(p => p.HasMore), p => Assert.NotNull(p.NextBeforeAlarmStart));
    Assert.True(pages.Count > 1);
  }

  [Fact]
  public async Task QuietInstanceOlderEventsDoNotSkipTheBusyInstanceGroups()
  {
    const int busyGroups = 100;
    const int episodesPerGroup = 5;
    const int quietGroups = 20;
    var busy = new List<RetentionEventRow>();
    for (var group = 0; group < busyGroups; group++)
    {
      var start = Base.AddMinutes(-group);
      for (var episode = 0; episode < episodesPerGroup; episode++)
        busy.Add(Row($"a-{group:D3}", 0, start, $"{group:D3}-{episode}"));
    }
    var quiet = Enumerable.Range(0, quietGroups)
      .Select(i => Row($"b-{i:D3}", 0, Base.AddHours(-10).AddMinutes(-i), $"quiet-{i:D3}"))
      .ToList();

    var pages = await FetchAllAsync(
      [new LocalInstance(FsA, busy), new LocalInstance(FsB, quiet)], pageLimit: 50);

    var seen = pages.SelectMany(p => p.Groups).Select(g => g.EventId).ToHashSet(StringComparer.Ordinal);
    var expectedBusy = Enumerable.Range(0, busyGroups).Select(i => $"a-{i:D3}");
    var expectedQuiet = Enumerable.Range(0, quietGroups).Select(i => $"b-{i:D3}");
    Assert.All(expectedBusy.Concat(expectedQuiet), id => Assert.Contains(id, seen));
    Assert.True(pages.Count <= MaxPages);
  }

  private static async Task<List<RetentionEventsListing>> FetchAllAsync(
    IReadOnlyList<LocalInstance> instances, int pageLimit)
  {
    var fetchLimit = Math.Min(200, pageLimit * 5);
    DateTime? before = null;
    string? beforeEventId = null;
    var pages = new List<RetentionEventsListing>();
    for (var pageNumber = 0; pageNumber < MaxPages; pageNumber++)
    {
      var responses = instances
        .Select(i => i.List(before, beforeEventId, fetchLimit))
        .ToList();
      var listing = await RetentionEventsPager.BuildPageAsync(
        responses,
        _ => true,
        pageLimit,
        before,
        beforeEventId,
        (eventIds, _) =>
        {
          IReadOnlyList<FsFanOutResult<ListRetentionEventsResponse>> completed =
            instances.Select(i => i.Complete(eventIds)).ToList();
          return Task.FromResult(completed);
        },
        CancellationToken.None);
      pages.Add(listing);
      if (!listing.HasMore)
        return pages;

      Assert.NotNull(listing.NextBeforeAlarmStart);
      Assert.NotNull(listing.NextBeforeEventId);
      if (before is not null)
      {
        var previous = (before.Value, beforeEventId!);
        var next = (listing.NextBeforeAlarmStart!.Value, listing.NextBeforeEventId!);
        Assert.True(
          IsAfterInListingOrder(next, previous),
          $"cursor did not advance: ({previous.Item1:O},{previous.Item2}) -> ({next.Item1:O},{next.Item2})");
      }
      before = listing.NextBeforeAlarmStart;
      beforeEventId = listing.NextBeforeEventId;
    }
    throw new InvalidOperationException($"pagination did not finish in {MaxPages} pages");
  }

  // Listing order is latest alarm start descending, then event id ascending.
  private static bool IsAfterInListingOrder(
    (DateTime AlarmStart, string EventId) candidate,
    (DateTime AlarmStart, string EventId) previous)
  {
    if (candidate.AlarmStart != previous.AlarmStart)
      return candidate.AlarmStart < previous.AlarmStart;
    return FsFanOutMerge.CompareEventIdsUtf8(candidate.EventId, previous.EventId) > 0;
  }

  private static RetentionEventRow Row(string eventId, int minute, DateTime? start = null, string? uuid = null) =>
    new()
    {
      EventId = eventId,
      CameraId = CameraA,
      AlarmStartTs = Timestamp.FromDateTime(start ?? Base.AddMinutes(-minute)),
      EventUuid = uuid ?? $"{eventId}-{minute}",
    };

  // Models one FS instance's local SQL: rows are ordered (alarm_start_ts DESC, event_id COLLATE
  // "C" ASC, event_uuid ASC), the episode cursor filters rows, LIMIT is per instance, and
  // HasMore is raised when the local page filled its limit.
  private sealed class LocalInstance
  {
    private readonly string _fsId;
    private readonly IReadOnlyList<RetentionEventRow> _rows;

    public LocalInstance(string fsId, IEnumerable<RetentionEventRow> rows)
    {
      _fsId = fsId;
      _rows = rows
        .OrderByDescending(r => r.AlarmStartTs.ToDateTime())
        .ThenBy(r => r.EventId, FsFanOutMerge.EventIdComparer)
        .ThenBy(r => r.EventUuid, StringComparer.Ordinal)
        .ToList();
    }

    public FsFanOutResult<ListRetentionEventsResponse> List(
      DateTime? beforeAlarmStart, string? beforeEventId, int limit)
    {
      var page = _rows
        .Where(r => FollowsRowCursor(r, beforeAlarmStart, beforeEventId))
        .Take(limit)
        .ToList();
      var response = new ListRetentionEventsResponse { HasMore = page.Count == limit && limit > 0 };
      response.Events.AddRange(page);
      return new FsFanOutResult<ListRetentionEventsResponse>(_fsId, DummyClient, response);
    }

    public FsFanOutResult<ListRetentionEventsResponse> Complete(IEnumerable<string> eventIds)
    {
      var wanted = eventIds.ToHashSet(StringComparer.Ordinal);
      var response = new ListRetentionEventsResponse { HasMore = false };
      response.Events.AddRange(_rows.Where(r => wanted.Contains(r.EventId)));
      return new FsFanOutResult<ListRetentionEventsResponse>(_fsId, DummyClient, response);
    }

    private static bool FollowsRowCursor(
      RetentionEventRow row, DateTime? beforeAlarmStart, string? beforeEventId)
    {
      if (beforeAlarmStart is null)
        return true;
      var ts = row.AlarmStartTs.ToDateTime();
      if (ts < beforeAlarmStart.Value)
        return true;
      if (ts > beforeAlarmStart.Value)
        return false;
      return beforeEventId is not null
        && FsFanOutMerge.CompareEventIdsUtf8(row.EventId, beforeEventId) > 0;
    }
  }
}
