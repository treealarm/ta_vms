using Dapr.Client;
using Google.Protobuf.WellKnownTypes;
using Vms.Fs;

namespace web_srv.Tests;

// After ta_fs is a database per node, a system-wide listing is the union of independent databases.
// These tests model two or three such databases and check the merged order, global limit and
// keyset cursor, including equal timestamps and synthetic UUID collisions across databases.
public sealed class FsFanOutMergeTests
{
  private const string FsA = "vmsfs-a";
  private const string FsB = "vmsfs-b";
  private const string FsC = "vmsfs-c";
  private const string CameraA = "camera-a";
  private const string CameraB = "camera-b";
  private const string Guid1 = "00000000-0000-0000-0000-000000000001";
  private const string Guid2 = "00000000-0000-0000-0000-000000000002";
  private const string Guid3 = "00000000-0000-0000-0000-000000000003";
  private const string Guid4 = "00000000-0000-0000-0000-000000000004";
  private const string Guid5 = "00000000-0000-0000-0000-000000000005";
  private const string Guid6 = "00000000-0000-0000-0000-000000000006";
  private static readonly FsService.FsServiceClient DummyClient =
    new(DaprClient.CreateInvocationInvoker("no-such-fs"));
  private static readonly DateTime T10 = new(2026, 12, 25, 10, 0, 0, DateTimeKind.Utc);
  private static readonly DateTime T9 = T10.AddMinutes(-1);
  private static readonly DateTime T8 = T10.AddMinutes(-2);

  [Fact]
  public void Retention_events_merge_by_latest_start_then_event_id_and_page_without_losing_equal_timestamps()
  {
    var responses = new List<FsFanOutResult<ListRetentionEventsResponse>>
    {
      Events(FsA, Row("event-b", CameraA, T10, Guid1), Row("event-d", CameraA, T9, Guid2)),
      Events(FsB, Row("event-a", CameraA, T10, Guid3), Row("event-e", CameraB, T8, Guid4)),
      Events(FsC, Row("event-c", CameraB, T10, Guid5), Row("event-d", CameraB, T9, Guid6)),
    };

    var page1 = FsFanOutMerge.MergeRetentionEvents(responses, _ => true, pageLimit: 2, null, null);

    Assert.Equal(["event-a", "event-b"], page1.Groups.Select(g => g.EventId));
    Assert.True(page1.HasMore);

    var cursor = (page1.Groups[^1].LatestAlarmStart, page1.Groups[^1].EventId);
    Assert.Equal((T10, "event-b"), cursor);

    var page2 = FsFanOutMerge.MergeRetentionEvents(
      responses, _ => true, pageLimit: 4, cursor.Item1, cursor.Item2);

    // event-c shares the boundary timestamp with the last group shown and must not be dropped.
    Assert.Equal(["event-c", "event-d", "event-e"], page2.Groups.Select(g => g.EventId));
    Assert.Equal([T10, T9, T8], page2.Groups.Select(g => g.LatestAlarmStart));
    Assert.Contains(page2.Groups.Single(g => g.EventId == "event-d").Episodes,
      e => e.FsId == FsA);
    Assert.Contains(page2.Groups.Single(g => g.EventId == "event-d").Episodes,
      e => e.FsId == FsC);
  }

  [Fact]
  public void Retention_events_keep_the_older_timestamp_only_boundary()
  {
    var responses = new List<FsFanOutResult<ListRetentionEventsResponse>>
    {
      Events(FsA, Row("event-a", CameraA, T10, Guid1), Row("event-d", CameraA, T9, Guid2)),
    };

    var page = FsFanOutMerge.MergeRetentionEvents(responses, _ => true, pageLimit: 10, T10, beforeEventId: null);

    Assert.Equal(["event-d"], page.Groups.Select(g => g.EventId));
  }

  [Fact]
  public void Retention_events_order_equal_timestamps_with_duplicate_uuids_by_fs_id_then_uuid()
  {
    const string shared = Guid5;
    const string later = Guid6;
    var responses = new List<FsFanOutResult<ListRetentionEventsResponse>>
    {
      Events(FsB, Row("event-same", CameraB, T10, shared)),
      Events(FsA,
        Row("event-same", CameraA, T10, shared),
        Row("event-same", CameraA, T10, later)),
    };

    var page = FsFanOutMerge.MergeRetentionEvents(responses, _ => true, pageLimit: 10, null, null);

    var episodes = page.Groups.Single(g => g.EventId == "event-same").Episodes;
    Assert.Equal([FsA, FsA, FsB], episodes.Select(e => e.FsId));
    Assert.Equal([shared, later, shared], episodes.Select(e => e.Row.EventUuid));
  }

  [Fact]
  public void Retention_events_page_is_keyset_over_the_rows_still_present_in_each_database()
  {
    var initial = new List<FsFanOutResult<ListRetentionEventsResponse>>
    {
      Events(FsA, Row("event-a", CameraA, T10, Guid1)),
      Events(FsB, Row("event-b", CameraB, T10, Guid2)),
    };

    var page1 = FsFanOutMerge.MergeRetentionEvents(initial, _ => true, pageLimit: 1, null, null);
    Assert.Equal(["event-a"], page1.Groups.Select(g => g.EventId));

    // Between the pages: event-b is deleted, event-c is inserted after the cursor's timestamp and
    // event-0 before it. Keyset semantics: the first two changes are seen on the next page, a row
    // inserted ahead of the cursor is not; that is not a snapshot.
    var changed = new List<FsFanOutResult<ListRetentionEventsResponse>>
    {
      Events(FsA, Row("event-a", CameraA, T10, Guid1), Row("event-0", CameraA, T10, Guid3)),
      Events(FsC, Row("event-c", CameraB, T10, Guid4), Row("event-9", CameraB, T10.AddMinutes(5), Guid5)),
    };

    var page2 = FsFanOutMerge.MergeRetentionEvents(
      changed, _ => true, pageLimit: 3, page1.Groups[^1].LatestAlarmStart, page1.Groups[^1].EventId);

    Assert.Equal(["event-c"], page2.Groups.Select(g => g.EventId));
  }

  [Fact]
  public void Retention_event_ids_order_like_postgres_collate_c_for_non_bmp_characters()
  {
    const string privateUse = "event-\uE000";
    const string supplementary = "event-\U00010000";
    var responses = new List<FsFanOutResult<ListRetentionEventsResponse>>
    {
      Events(FsA, Row(supplementary, CameraA, T10, Guid1), Row(privateUse, CameraA, T10, Guid2)),
    };

    var page1 = FsFanOutMerge.MergeRetentionEvents(responses, _ => true, pageLimit: 1, null, null);

    Assert.Equal([privateUse], page1.Groups.Select(g => g.EventId));
    Assert.Equal((T10, privateUse), (page1.NextBeforeAlarmStart!.Value, page1.NextBeforeEventId!));

    var page2 = FsFanOutMerge.MergeRetentionEvents(
      responses, _ => true, pageLimit: 1, page1.NextBeforeAlarmStart, page1.NextBeforeEventId);

    Assert.Equal([supplementary], page2.Groups.Select(g => g.EventId));
  }

  [Fact]
  public void Retention_events_do_not_disclose_hidden_rows_through_the_floor_cursor()
  {
    var response = Events(FsA, Row("hidden-a", CameraA, T10, Guid1));
    response.Value.HasMore = true;

    var page = FsFanOutMerge.MergeRetentionEvents([response], _ => false, pageLimit: 50, null, null);

    Assert.Empty(page.Groups);
    Assert.False(page.HasMore);
    Assert.Null(page.NextBeforeAlarmStart);
    Assert.Null(page.NextBeforeEventId);
  }

  [Fact]
  public void Retention_events_take_the_floor_from_the_last_visible_row_only()
  {
    var response = Events(
      FsA,
      Row("visible-a", CameraA, T10, Guid1),
      Row("hidden-b", CameraB, T9, Guid2));
    response.Value.HasMore = true;

    var page = FsFanOutMerge.MergeRetentionEvents(
      [response], id => id == CameraA, pageLimit: 50, null, null);

    var group = Assert.Single(page.Groups);
    Assert.Equal("visible-a", group.EventId);
    Assert.True(page.HasMore);
    Assert.Equal((T10, "visible-a"), (page.NextBeforeAlarmStart!.Value, page.NextBeforeEventId!));
  }

  [Fact]
  public void Source_outages_take_the_global_limit_and_order_ties_by_fs_id_then_outage_uid()
  {
    var duplicate = Guid.NewGuid().ToString();
    var responses = new List<FsFanOutResult<ListSourceOutagesResponse>>
    {
      Outages(FsB, Outage(duplicate, CameraA, T10), Outage(Guid.NewGuid().ToString(), CameraA, T9)),
      Outages(FsA,
        Outage(duplicate, CameraA, T10),
        Outage(Guid.NewGuid().ToString(), CameraB, T10)),
    };

    var merged = FsFanOutMerge.MergeSourceOutages(responses, o => o.CameraId == CameraA, limit: 2);

    Assert.Equal(2, merged.Count);
    Assert.Equal([FsA, FsB], merged.Select(x => x.FsId));
    Assert.All(merged, x => Assert.Equal(T10, x.Outage.StartedTs.ToDateTime()));
    Assert.All(merged, x => Assert.Equal(CameraA, x.Outage.CameraId));

    var all = FsFanOutMerge.MergeSourceOutages(responses, _ => true, limit: 10);
    Assert.Equal(4, all.Count);
    Assert.Equal([FsA, FsA, FsB, FsB], all.Select(x => x.FsId));
  }

  [Fact]
  public void Fs_activity_limits_the_merged_list_and_breaks_ties_by_fs_id_and_clip_uid()
  {
    var responses = new List<FsFanOutResult<GetFsActivityResponse>>
    {
      Activity(FsB, Event(Guid1, T10, "b-1.mp4")),
      Activity(FsA, Event(Guid1, T10, "a-1.mp4"), Event(Guid2, T10, "a-2.mp4")),
      Activity(FsC, Event(Guid3, T9, "c-1.mp4")),
    };

    var merged = FsFanOutMerge.MergeFsActivity(responses, limit: 2);

    Assert.Equal(2, merged.Count);
    Assert.Equal([FsA, FsA], merged.Select(x => x.FsId));
    Assert.Equal(["a-1.mp4", "a-2.mp4"], merged.Select(x => x.Event.FilePath));
  }

  [Fact]
  public void Export_files_order_by_creation_time_then_fs_id_then_path()
  {
    var created = T10;
    var responses = new List<FsFanOutResult<ListExportFilesResponse>>
    {
      Exports(FsB, Export("camera-a/b.mp4", created)),
      Exports(FsA, Export("camera-a/z.mp4", created), Export("camera-a/a.mp4", created.AddMinutes(-1))),
    };

    var merged = FsFanOutMerge.MergeExportFiles(responses);

    Assert.Equal(["camera-a/z.mp4", "camera-a/b.mp4", "camera-a/a.mp4"], merged.Select(x => x.File.RelPath));
  }

  private static FsFanOutResult<T> Result<T>(string fsId, T value) =>
    new(fsId, DummyClient, value);

  private static FsFanOutResult<ListRetentionEventsResponse> Events(
    string fsId, params RetentionEventRow[] rows)
  {
    var response = new ListRetentionEventsResponse();
    response.Events.AddRange(rows);
    return Result(fsId, response);
  }

  private static RetentionEventRow Row(string eventId, string cameraId, DateTime start, string eventUuid) =>
    new()
    {
      EventId = eventId,
      CameraId = cameraId,
      AlarmStartTs = Timestamp.FromDateTime(start),
      EventUuid = eventUuid,
    };

  private static FsFanOutResult<ListSourceOutagesResponse> Outages(
    string fsId, params SourceOutageRow[] rows)
  {
    var response = new ListSourceOutagesResponse();
    response.Outages.AddRange(rows);
    return Result(fsId, response);
  }

  private static SourceOutageRow Outage(string outageUid, string cameraId, DateTime started) =>
    new()
    {
      OutageUid = outageUid,
      CameraId = cameraId,
      StartedTs = Timestamp.FromDateTime(started),
    };

  private static FsFanOutResult<GetFsActivityResponse> Activity(string fsId, params FsFileEvent[] events)
  {
    var response = new GetFsActivityResponse();
    response.Events.AddRange(events);
    return Result(fsId, response);
  }

  private static FsFileEvent Event(string clipUid, DateTime occurredAt, string filePath) =>
    new()
    {
      ClipUid = clipUid,
      FilePath = filePath,
      OccurredAt = Timestamp.FromDateTime(occurredAt),
      EventType = "ingested",
    };

  private static FsFanOutResult<ListExportFilesResponse> Exports(string fsId, params ExportFileInfo[] files)
  {
    var response = new ListExportFilesResponse();
    response.Files.AddRange(files);
    return Result(fsId, response);
  }

  private static ExportFileInfo Export(string relPath, DateTime created) =>
    new() { RelPath = relPath, CameraId = CameraA, CreatedTs = Timestamp.FromDateTime(created) };
}
