using Dapr.Client;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using Microsoft.AspNetCore.Mvc;
using Vms.Control;
using Vms.Fs;
using web_srv;
using web_srv.Types.Dto;
using web_srv.Authorization;
using web_srv.Authentication;
using Microsoft.AspNetCore.Authorization;

namespace web_srv.Server.Controllers;

[Route("api/[controller]")]
[ApiController]
public sealed class FSController(
  ICameraManager manager,
  ServerPairRegistry registry,
  IRightsService access,
  ILogger<FSController> logger) : ControllerBase
{
  private static readonly TimeSpan FrameJpegTimeout = TimeSpan.FromSeconds(15);

  private CameraControlService.CameraControlServiceClient GetMediaClient(string serverId) =>
    registry.GetMediaClient(serverId);

  private static CallOptions FrameCallOptions(CancellationToken ct) =>
    new(deadline: DateTime.UtcNow.Add(FrameJpegTimeout), cancellationToken: ct);

  private static DateTime ToUtc(DateTime dt) =>
    dt.Kind switch
    {
      DateTimeKind.Utc => dt,
      DateTimeKind.Local => dt.ToUniversalTime(),
      _ => DateTime.SpecifyKind(dt, DateTimeKind.Utc)
    };

  /// <summary>
  /// The wire enum as the word the browser uses. A name rather than a number so the client
  /// is not pinned to proto field ordering, and so a log or a network trace reads.
  /// </summary>
  private static string RoiStateName(Vms.Fs.RoiState state) => state switch
  {
    Vms.Fs.RoiState.Recompressed => "recompressed",
    Vms.Fs.RoiState.NoGain       => "no_gain",
    _                            => "original",
  };

  private static RecordingDto ToRecordingDto(Vms.Fs.Recording r) => new()
  {
    FilePath   = r.FilePath,
    StreamName = r.StreamName,
    StartTime  = r.StartTs.ToDateTime(),
    EndTime    = r.EndTs?.ToDateTime(),
    SizeBytes  = r.SizeBytes,
    ClipUid    = r.ClipUid,
    Origin     = string.IsNullOrWhiteSpace(r.Origin) ? "live" : r.Origin,
    RoiState = RoiStateName(r.RoiState)
  };

  private static RecordingDto? NearestRecording(IReadOnlyList<RecordingDto> recordings, DateTime targetUtc)
  {
    if (recordings.Count == 0)
      return null;

    RecordingDto nearest = recordings[0];
    var minDelta = AbsMillis(nearest.StartTime - targetUtc);
    foreach (var rec in recordings.Skip(1))
    {
      var d = AbsMillis(rec.StartTime - targetUtc);
      if (d < minDelta)
      {
        minDelta = d;
        nearest = rec;
      }
    }

    return nearest;
  }

  private static long AbsMillis(TimeSpan d) => Math.Abs((long)d.TotalMilliseconds);

  [RequiresRight(RightActions.ViewArchive, Source = RightSource.Body)]
  [HttpPost("recordings")]
  public async Task<IActionResult> GetRecordings([FromBody] RecordingsQueryDto query, CancellationToken ct)
  {
    if (string.IsNullOrWhiteSpace(query.CameraId))
      return BadRequest(new { error = "cameraId is required" });

    var cam = await manager.Get(query.CameraId);
    if (cam is null)
      return NotFound();

    var limit = query.Limit ?? 50;

    var fsClient = registry.GetFsClient(cam.ServerId);
    GetRecordingsResponse grpcResp;
    if (query.Timestamp.HasValue)
    {
      var req = new GetRecordingsAroundRequest
      {
        CameraId  = query.CameraId,
        Timestamp = Timestamp.FromDateTime(ToUtc(query.Timestamp.Value)),
        Limit     = limit
      };
      if (!string.IsNullOrEmpty(query.StreamName))
        req.StreamName = query.StreamName;
      grpcResp = await fsClient.GetRecordingsAroundAsync(req, cancellationToken: ct);
    }
    else
    {
      var req = new GetRecordingsFromToRequest
      {
        CameraId = query.CameraId,
        Limit    = limit
      };
      if (!string.IsNullOrEmpty(query.StreamName))
        req.StreamName = query.StreamName;
      if (query.FromUtc.HasValue)
        req.FromTs = Timestamp.FromDateTime(ToUtc(query.FromUtc.Value));
      if (query.ToUtc.HasValue)
        req.ToTs = Timestamp.FromDateTime(ToUtc(query.ToUtc.Value));

      grpcResp = await fsClient.GetRecordingsAsync(req, cancellationToken: ct);
    }

    var recordings = grpcResp.Recordings.Select(ToRecordingDto).ToList();
    var dto = new RecordingsResponseDto { Recordings = recordings };

    if (query.Timestamp.HasValue)
      dto.Nearest = NearestRecording(recordings, ToUtc(query.Timestamp.Value));

    return Ok(dto);
  }

  [RequiresRight(RightActions.ViewArchive, Source = RightSource.Body)]
  [HttpPost("recording-ranges")]
  public async Task<IActionResult> GetRecordingRanges([FromBody] RecordingsQueryDto query, CancellationToken ct)
  {
    if (string.IsNullOrWhiteSpace(query.CameraId))
      return BadRequest(new { error = "cameraId is required" });

    var rangeCam = await manager.Get(query.CameraId);
    if (rangeCam is null)
      return NotFound();

    var fsClient = registry.GetFsClient(rangeCam.ServerId);
    var grpcReq = new GetRecordingRangesRequest
    {
      CameraId       = query.CameraId,
      Limit          = query.Limit ?? 50,
      GapToleranceMs = 1000
    };
    if (!string.IsNullOrEmpty(query.StreamName))
      grpcReq.StreamName = query.StreamName;

    if (query.Timestamp.HasValue)
      grpcReq.Timestamp = Timestamp.FromDateTime(ToUtc(query.Timestamp.Value));
    else
    {
      if (query.FromUtc.HasValue)
        grpcReq.FromTs = Timestamp.FromDateTime(ToUtc(query.FromUtc.Value));
      if (query.ToUtc.HasValue)
        grpcReq.ToTs = Timestamp.FromDateTime(ToUtc(query.ToUtc.Value));
    }

    var grpcResp = await fsClient.GetRecordingRangesAsync(grpcReq, cancellationToken: ct);

    var dto = new RecordingRangesResponseDto
    {
      Ranges = grpcResp.Ranges.Select(r => new RecordingRangeDto
      {
        Recordings = r.Recordings.Select(ToRecordingDto).ToList()
      }).ToList()
    };

    return Ok(dto);
  }

  [RequiresRight(RightActions.ViewArchive, Source = RightSource.Body)]
  [HttpPost("recording-coverage")]
  public async Task<IActionResult> GetRecordingCoverage([FromBody] RecordingCoverageQueryDto query, CancellationToken ct)
  {
    if (string.IsNullOrWhiteSpace(query.CameraId))
      return BadRequest(new { error = "cameraId is required" });

    var coverageCam = await manager.Get(query.CameraId);
    if (coverageCam is null)
      return NotFound();

    var fsClient = registry.GetFsClient(coverageCam.ServerId);
    var grpcReq = new GetRecordingCoverageRequest
    {
      CameraId = query.CameraId,
      Granularity = query.Granularity switch
      {
        RecordingCoverageGranularityDto.Year => RecordingCoverageGranularity.RecordingCoverageYear,
        RecordingCoverageGranularityDto.Month => RecordingCoverageGranularity.RecordingCoverageMonth,
        _ => RecordingCoverageGranularity.RecordingCoverageDay,
      },
    };
    if (query.FromUtc.HasValue)
      grpcReq.FromTs = Timestamp.FromDateTime(ToUtc(query.FromUtc.Value));
    if (query.ToUtc.HasValue)
      grpcReq.ToTs = Timestamp.FromDateTime(ToUtc(query.ToUtc.Value));

    var grpcResp = await fsClient.GetRecordingCoverageAsync(grpcReq, cancellationToken: ct);

    return Ok(new RecordingCoverageResponseDto { Buckets = grpcResp.Buckets.ToList() });
  }

  // Coverage for the wall timeline: intervals only, several cameras at once.
  //
  // One call covers the whole wall — a 3x3 grid would otherwise mean nine round-trips for the
  // "all cameras" track alone. Cameras can be assigned to different FS instances, so the request
  // is split per instance and the answers are stitched back together.
  // Many cameras per request, so the action filters the id list itself.
  [RequiresRight(RightActions.ViewArchive, Source = RightSource.Action)]
  [HttpPost("recording-timeline")]
  public async Task<IActionResult> GetRecordingTimeline([FromBody] RecordingTimelineQueryDto query, CancellationToken ct)
  {
    var cameraIds = (query.CameraIds ?? [])
      .Where(id => !string.IsNullOrWhiteSpace(id))
      .Distinct()
      .ToList();

    if (cameraIds.Count == 0)
      return BadRequest(new { error = "cameraIds is required" });

    // A wall can name cameras this operator cannot see; drop those tracks instead of failing the
    // whole timeline, but say no when nothing at all is permitted.
    var scope = await access.ScopeAsync(User, RightActions.ViewArchive, ct);
    cameraIds = [.. cameraIds.Where(scope.Contains)];
    if (cameraIds.Count == 0)
      return StatusCode(StatusCodes.Status403Forbidden);

    var fromUtc = ToUtc(query.FromUtc);
    var toUtc = ToUtc(query.ToUtc);
    if (fromUtc >= toUtc)
      return BadRequest(new { error = "fromUtc must be before toUtc" });

    var byServer = new Dictionary<string, List<string>>();
    foreach (var cameraId in cameraIds)
    {
      var cam = await manager.Get(cameraId, ct);
      if (cam?.ServerId is not { } serverId) continue;
      if (!byServer.TryGetValue(serverId, out var list))
        byServer[serverId] = list = [];
      list.Add(cameraId);
    }

    if (byServer.Count == 0)
      return Ok(new RecordingTimelineResponseDto());

    var calls = byServer.Select(async pair =>
    {
      var grpcReq = new GetRecordingTimelineRequest
      {
        FromTs = Timestamp.FromDateTime(fromUtc),
        ToTs = Timestamp.FromDateTime(toUtc),
        MinGapMs = (uint)Math.Max(0, query.MinGapMs),
      };
      grpcReq.CameraIds.AddRange(pair.Value);
      if (!string.IsNullOrEmpty(query.StreamName))
        grpcReq.StreamName = query.StreamName;

      var resp = await registry.GetFsClient(pair.Key)
        .GetRecordingTimelineAsync(grpcReq, cancellationToken: ct);
      return resp.Tracks;
    });

    var results = await Task.WhenAll(calls);

    var dto = new RecordingTimelineResponseDto
    {
      Tracks = results.SelectMany(t => t).Select(t => new RecordingTimelineTrackDto
      {
        CameraId = t.CameraId,
        Intervals = t.Intervals.Select(i => new RecordingIntervalDto
        {
          StartTime = i.StartTs.ToDateTime(),
          EndTime = i.EndTs.ToDateTime(),
          Origin = string.IsNullOrWhiteSpace(i.Origin) ? "live" : i.Origin,
          RoiState = RoiStateName(i.RoiState),
        }).ToList(),
      }).ToList(),
    };

    return Ok(dto);
  }

  // Opening or closing a retention episode changes what gets kept — a control action.
  [RequiresRight(RightActions.Control, Source = RightSource.Body)]
  [HttpPost("events")]
  public async Task<IActionResult> RetainEvent([FromBody] RetentionEventDto body, CancellationToken ct)
  {
    if (string.IsNullOrWhiteSpace(body.CameraId))
      return BadRequest(new { error = "cameraId is required" });
    if (!Guid.TryParse(body.CameraId, out _))
      return BadRequest(new { error = "cameraId must be a valid UUID" });

    var retainCam = await manager.Get(body.CameraId);
    if (retainCam is null)
      return NotFound();

    var fsClient = registry.GetFsClient(retainCam.ServerId);
    var grpcReq = new RetainEventRequest
    {
      CameraId        = body.CameraId,
      AlarmStartTs    = Timestamp.FromDateTime(ToUtc(body.AlarmStartTs)),
      TimeoutSeconds  = body.TimeoutSeconds,
      RaiseAlarm      = body.RaiseAlarm,
    };

    if (!string.IsNullOrWhiteSpace(body.EventId))
      grpcReq.EventId = body.EventId!;
    if (!string.IsNullOrWhiteSpace(body.StreamName))
      grpcReq.StreamName = body.StreamName!;
    if (body.AlarmEndTs.HasValue)
      grpcReq.AlarmEndTs = Timestamp.FromDateTime(ToUtc(body.AlarmEndTs.Value));

    var resp = await fsClient.RetainEventAsync(grpcReq, cancellationToken: ct);
    if (resp.Status != Vms.Fs.OperationStatus.Types.Status.Success)
      return StatusCode(500, new { success = false, message = resp.Message });

    return Ok(new ApiResponse(true, "ok"));
  }

  private static EpisodeDto ToEpisode(RetentionEventRow e) => FillEpisode(new EpisodeDto(), e);

  private static T FillEpisode<T>(T dto, RetentionEventRow e) where T : EpisodeDto
  {
    dto.EventUuid    = e.EventUuid;
    dto.EventId      = e.EventId;
    dto.ObjectId     = e.HasObjectId ? e.ObjectId : null;
    dto.CameraId     = e.CameraId;
    dto.StreamName   = e.HasStreamName ? e.StreamName : null;
    dto.AlarmStartTs = e.AlarmStartTs.ToDateTime();
    dto.Trigger      = e.HasTrigger ? e.Trigger : null;
    dto.AlarmEndTs   = e.AlarmEndTs?.ToDateTime();
    return dto;
  }


  // Events for one camera come from the single FS instance that owns it; without a camera the
  // query has to fan out. Returned in the shape FanOutFsAsync produces so the caller is unaware.
  private async Task<FsFanOutBatch<ListRetentionEventsResponse>> ListEventsSourcesAsync(
    string? cameraId, ListRetentionEventsRequest grpcReq, CancellationToken ct)
  {
    if (!string.IsNullOrWhiteSpace(cameraId))
    {
      var cam = await manager.Get(cameraId, ct);
      if (cam?.ServerId is { } serverId)
      {
        var fsId = registry.GetFsId(serverId);
        var client = registry.GetFsClient(serverId);
        try
        {
          var resp = await client.ListRetentionEventsAsync(grpcReq, cancellationToken: ct);
          return new FsFanOutBatch<ListRetentionEventsResponse>(
            [new FsFanOutResult<ListRetentionEventsResponse>(fsId, client, resp)], []);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
          throw new OperationCanceledException("retention events call cancelled", ct);
        }
        catch (RpcException ex) when (ct.IsCancellationRequested)
        {
          throw new OperationCanceledException("retention events call cancelled", ex, ct);
        }
        catch (RpcException ex)
        {
          return new FsFanOutBatch<ListRetentionEventsResponse>(
            [], [ServerPairRegistry.FailureFromRpc(fsId, ex)]);
        }
      }
      return new FsFanOutBatch<ListRetentionEventsResponse>([], []);
    }

    return await registry.FanOutFsAsync((c, o) => c.ListRetentionEventsAsync(grpcReq, o).ResponseAsync, ct);
  }

  private enum SourceVisibility { Visible, NotVisible, Unconfirmed }

  // How much of a failing source's name may be disclosed to this caller. Visible means a camera
  // in the caller's scope is currently assigned to a node paired with that FS; NotVisible means
  // this caller has no camera on it; Unconfirmed means the route could not be read (an unknown
  // server pairing, or VmsCfg failing) and therefore the identifier must not be disclosed.
  private async Task<SourceVisibility> SourceVisibilityAsync(
    string fsId, RightsScope scope, CancellationToken ct)
  {
    var serverIds = registry.ServerIdsForFs(fsId);
    if (serverIds.Count == 0)
      return SourceVisibility.Unconfirmed;

    foreach (var serverId in serverIds)
    {
      try
      {
        var cameraIds = await manager.CameraIdsOnServer(serverId, ct);
        if (cameraIds.Any(scope.Contains))
          return SourceVisibility.Visible;
      }
      catch (OperationCanceledException) when (ct.IsCancellationRequested)
      {
        throw;
      }
      catch (Exception ex)
      {
        logger.LogWarning(ex,
          "Could not read cameras on server '{ServerId}' for failing FS source '{FsId}'", serverId, fsId);
        return SourceVisibility.Unconfirmed;
      }
    }
    return SourceVisibility.NotVisible;
  }

  // Reliability of the result and disclosure of source names are two separate answers: any
  // completeness-affecting failure makes the listing partial, while unavailableSources names only
  // the sources whose link to a camera in the caller's scope is confirmed. Retrieval is indexed
  // per server (camera_setup(server_id, camera_id)) instead of listing every camera.
  private async Task<(IReadOnlyList<string> VisibleSources, bool Incomplete)> ClassifyUnavailableAsync(
    IReadOnlyList<FsFanOutFailure> failures, RightsScope scope, CancellationToken ct)
  {
    var significant = failures.Where(f => f.AffectsCompleteness).ToList();
    if (significant.Count == 0)
      return ([], false);

    static List<string> Sorted(IEnumerable<string> ids) => ids
      .Distinct(StringComparer.Ordinal)
      .OrderBy(id => id, StringComparer.Ordinal)
      .ToList();

    if (scope.All)
      return (Sorted(significant.Select(f => f.FsId)), true);

    var visible = new List<string>();
    foreach (var failure in significant)
    {
      if (await SourceVisibilityAsync(failure.FsId, scope, ct) == SourceVisibility.Visible)
        visible.Add(failure.FsId);
    }
    return (Sorted(visible), true);
  }

  // cameraId is an optional filter here; without it the action scopes the fan-out itself.
  [RequiresRight(RightActions.ViewArchive, Source = RightSource.Action)]
  [HttpGet("retention-events")]
  public async Task<IActionResult> ListRetentionEvents(
    [FromQuery] int? limit,
    [FromQuery] string? before,
    [FromQuery] string? beforeEventId,
    [FromQuery] string? cameraId,
    [FromQuery] string? from,
    CancellationToken ct)
  {
    var eventScope = await access.ScopeAsync(User, RightActions.ViewArchive, ct);
    if (!string.IsNullOrWhiteSpace(cameraId) && !Guid.TryParse(cameraId, out _))
      return BadRequest(new { error = "cameraId must be a valid UUID" });
    if (!string.IsNullOrWhiteSpace(cameraId) && !eventScope.Contains(cameraId))
      return StatusCode(StatusCodes.Status403Forbidden);

    string[] scopeCameraIds = eventScope.All
      ? []
      : eventScope.Ids.Where(id => Guid.TryParse(id, out _)).ToArray();
    if (string.IsNullOrWhiteSpace(cameraId) && !eventScope.All && scopeCameraIds.Length == 0)
      return Ok(new RetentionEventGroupsListDto { HasMore = false, Groups = [] });

    var pageLimit = Math.Clamp(limit ?? 50, 1, 200);
    // Over-fetch episodes per instance so we can assemble reasonably complete groups from a fan-out
    // where one group's episodes may live on different FS instances. Pagination stays group-granular.
    var fetchLimit = (uint)Math.Min(200, pageLimit * 5);
    var grpcReq = new ListRetentionEventsRequest { Limit = fetchLimit };
    DateTime? beforeUtc = null;
    if (!string.IsNullOrWhiteSpace(before))
    {
      if (!DateTime.TryParse(before, null, System.Globalization.DateTimeStyles.RoundtripKind, out var bt))
        return BadRequest(new { error = "before must be RFC3339" });
      beforeUtc = ToUtc(bt);
      grpcReq.BeforeAlarmStartTs = Timestamp.FromDateTime(beforeUtc.Value);
      if (!string.IsNullOrWhiteSpace(beforeEventId))
        grpcReq.BeforeEventId = beforeEventId;
    }
    if (!string.IsNullOrWhiteSpace(from))
    {
      if (!DateTime.TryParse(from, null, System.Globalization.DateTimeStyles.RoundtripKind, out var ft))
        return BadRequest(new { error = "from must be RFC3339" });
      grpcReq.FromAlarmStartTs = Timestamp.FromDateTime(ToUtc(ft));
    }
    if (!string.IsNullOrWhiteSpace(cameraId))
      grpcReq.CameraId = cameraId;
    else if (!eventScope.All)
      // Push the caller's rights down so a limited local page is not filled with rows the merge
      // below would discard, hiding older events the caller may see.
      grpcReq.CameraIds.AddRange(scopeCameraIds);

    static EventGroupDto BuildGroup(FsFanOutMerge.RetentionEventGroup group) => new()
    {
      EventId                = group.EventId,
      ObjectId               = group.Episodes.Select(e => e.Row.HasObjectId ? e.Row.ObjectId : null).FirstOrDefault(o => o is not null),
      RepresentativeCameraId = group.Episodes[0].Row.CameraId,
      EarliestAlarmStart     = group.EarliestAlarmStart,
      LatestAlarmStart       = group.LatestAlarmStart,
      Episodes               = group.Episodes.Select(e => ToEpisode(e.Row)).ToList(),
    };

    // Fan-out to all FS instances, then group the merged episodes by event_id (the group label
    // minted by the single-DB VmsAnalytics, so it is globally consistent across instances).
    // A named camera lives on exactly one FS instance — ask it directly instead of fanning out to
    // every instance and discarding most of the answers.
    var responses = await ListEventsSourcesAsync(cameraId, grpcReq, ct);
    var listing = await RetentionEventsPager.BuildPageAsync(
      responses,
      // Repeated here as a guard even though the scope is pushed into the local query: a mocked or
      // older instance may still return episodes of cameras outside this caller's rights.
      id => eventScope.Contains(id),
      pageLimit,
      beforeUtc,
      string.IsNullOrWhiteSpace(beforeEventId) ? null : beforeEventId,
      async (eventIds, token) =>
      {
        var fullReq = new ListRetentionEventsRequest();
        fullReq.EventIds.AddRange(eventIds);
        // An analytics event_id groups one physical object, which may have been seen by SEVERAL
        // cameras — so the completion pass has to carry the camera filter too, or a camera-scoped
        // query would come back with other cameras' episodes attached.
        if (!string.IsNullOrWhiteSpace(cameraId))
          fullReq.CameraId = cameraId;
        else if (!eventScope.All)
          fullReq.CameraIds.AddRange(scopeCameraIds);
        return await ListEventsSourcesAsync(cameraId, fullReq, token);
      },
      ct);
    var groups = listing.Groups.Select(BuildGroup).ToList();
    var (unavailableSources, incomplete) = await ClassifyUnavailableAsync(listing.Failures, eventScope, ct);
    // The cursor comes from the merge before completion (monotonic across pages); HasMore may also
    // be true with an empty page, when every group on it was filtered out by rights or the floor
    // stopped the page, and the client still needs the cursor to continue. When a source did not
    // answer the page is marked incomplete and carries the original boundary so the client can
    // retry from it after recovery, rather than treating the gap as covered by the cursor.
    return Ok(new RetentionEventGroupsListDto
    {
      HasMore = listing.HasMore,
      Groups  = groups,
      NextBeforeAlarmStart = listing.HasMore ? listing.NextBeforeAlarmStart : null,
      NextBeforeEventId = listing.HasMore ? listing.NextBeforeEventId : null,
      Incomplete = incomplete,
      UnavailableSources = unavailableSources.ToList(),
      RetryBeforeAlarmStart = listing.RetryBeforeAlarmStart,
      RetryBeforeEventId = listing.RetryBeforeEventId,
    });
  }

  private enum EventLookupOutcome { Found, Absent, Unavailable, RequestError }

  private sealed record EventLookup(
    EventLookupOutcome Outcome,
    GetRecordingsResponse? Clips,
    IReadOnlyList<string> UnavailableSources);

  // The one lookup both event endpoints share. A source answering NotFound is a legitimate
  // "not on this source" (absent), not an outage: only a source that really failed turns an
  // unanswered event into 503. A denied episode answers exactly like a missing one (Absent), so
  // its existence is not disclosed through a different status or body.
  private async Task<EventLookup> LookupEventClipsAsync(
    string eventUuid, RightsScope scope, CancellationToken ct)
  {
    var clipBatch = await registry.FanOutFsAsync(
      (c, o) => c.GetClipsForEventAsync(new GetClipsForEventRequest { EventUuid = eventUuid }, o).ResponseAsync, ct);
    var clipResponses = clipBatch.Results;
    var clipsResp = (clipResponses.FirstOrDefault(r => r.Value.Recordings.Count > 0)
      ?? clipResponses.FirstOrDefault())?.Value;

    if (clipsResp is not null)
    {
      // An episode belongs to exactly one camera, so this is a check rather than a filter.
      var episodeCamera = clipsResp.Recordings.FirstOrDefault()?.CameraId;
      if (episodeCamera is not null && !scope.Contains(episodeCamera))
        return new EventLookup(EventLookupOutcome.Absent, null, []);
      return new EventLookup(EventLookupOutcome.Found, clipsResp, []);
    }

    if (clipBatch.Failures.Any(f => f.Kind == FsFanOutFailureKind.RequestError))
      return new EventLookup(EventLookupOutcome.RequestError, null, []);

    var (visibleSources, incomplete) = await ClassifyUnavailableAsync(clipBatch.Failures, scope, ct);
    return incomplete
      ? new EventLookup(EventLookupOutcome.Unavailable, null, visibleSources)
      : new EventLookup(EventLookupOutcome.Absent, null, []);
  }

  private static IActionResult? EventLookupError(EventLookup lookup) => lookup.Outcome switch
  {
    EventLookupOutcome.Absent => new NotFoundObjectResult(new { error = "event not found" }),
    EventLookupOutcome.RequestError => new BadRequestObjectResult(new { error = "the archive rejected the event query" }),
    EventLookupOutcome.Unavailable => new ObjectResult(new
    {
      error = "an archive source did not answer; the event may be on it",
      unavailableSources = lookup.UnavailableSources,
    })
    { StatusCode = StatusCodes.Status503ServiceUnavailable },
    _ => null,
  };

  [RequiresRight(RightActions.ViewArchive, Source = RightSource.Action)]
  [HttpGet("event-playlists")]
  public async Task<IActionResult> GetEventPlaylists([FromQuery] string eventUuid, CancellationToken ct)
  {
    // Validate before fan-out: a malformed uuid would be rejected by VmsFs as InvalidArgument, which
    // FanOutFsAsync would treat as an unreachable instance and cool it down — hiding data from other
    // requests. A bad link/typo must not do that.
    if (!Guid.TryParse(eventUuid, out _))
      return BadRequest(new { error = "valid eventUuid is required" });

    var scope = await access.ScopeAsync(User, RightActions.ViewArchive, ct);
    var lookup = await LookupEventClipsAsync(eventUuid, scope, ct);
    if (EventLookupError(lookup) is { } lookupError)
      return lookupError;
    var clipsResp = lookup.Clips!;

    // Split a long event into <=3-min playback chunks: building one HLS source over hundreds of
    // clips reads a sidx per clip and trips the player's manifest timeout. Each (chunk, stream) is a
    // separate selectable source; a short event stays a single whole-event source per stream.
    var chunks = ChunkWindows(clipsResp.Recordings, TimeSpan.FromMinutes(3));

    string Url(string? stream, (DateTime From, DateTime To)? win)
    {
      var qs = $"eventUuid={Uri.EscapeDataString(eventUuid)}";
      if (stream is not null) qs += $"&streamName={Uri.EscapeDataString(stream)}";
      if (win is { } w) qs += $"&from={Uri.EscapeDataString(w.From.ToString("o"))}&to={Uri.EscapeDataString(w.To.ToString("o"))}";
      return $"/api/arch/hls/event.m3u8?{qs}";
    }

    object Entry(string? stream, (DateTime From, DateTime To)? win) => new
    {
      streamName  = stream,
      playlistUrl = Url(stream, win),
      fromTs      = win is { } w ? w.From : (DateTime?)null,
      toTs        = win is { } w2 ? w2.To : (DateTime?)null,
    };

    var entries = new List<object>();
    if (chunks.Count <= 1)
    {
      var streamNames = clipsResp.Recordings.Select(r => r.StreamName).Distinct().OrderBy(s => s).ToList();
      if (streamNames.Count > 1) entries.Add(Entry(null, null));
      entries.AddRange(streamNames.Select(s => Entry(s, null)));
    }
    else
    {
      foreach (var w in chunks)
      {
        var streamsInChunk = clipsResp.Recordings
          .Where(r => { var t = r.StartTs.ToDateTime().ToUniversalTime(); return t >= w.From && t <= w.To; })
          .Select(r => r.StreamName).Distinct().OrderBy(s => s).ToList();
        if (streamsInChunk.Count > 1) entries.Add(Entry(null, w));
        entries.AddRange(streamsInChunk.Select(s => Entry(s, w)));
      }
    }

    return Ok(new { streams = entries });
  }

  // Groups an event's clips into consecutive windows no longer than maxSpan, split on clip-start
  // boundaries so each clip belongs to exactly one window (returns [firstStart, lastStart] per window).
  private static List<(DateTime From, DateTime To)> ChunkWindows(IEnumerable<Vms.Fs.Recording> recordings, TimeSpan maxSpan)
  {
    var starts = recordings
      .Where(r => !string.IsNullOrWhiteSpace(r.ClipUid))
      .Select(r => r.StartTs.ToDateTime().ToUniversalTime())
      .OrderBy(t => t)
      .ToList();

    var chunks = new List<(DateTime From, DateTime To)>();
    if (starts.Count == 0) return chunks;

    var from = starts[0];
    var last = starts[0];
    foreach (var t in starts)
    {
      if (t - from >= maxSpan)
      {
        chunks.Add((from, last));
        from = t;
      }
      last = t;
    }
    chunks.Add((from, last));
    return chunks;
  }

  [RequiresRight(RightActions.ViewArchive, Source = RightSource.Action)]
  [HttpGet("event-clips")]
  public async Task<IActionResult> GetEventClips([FromQuery] string eventUuid, CancellationToken ct)
  {
    // Validate before fan-out: a malformed uuid would be rejected by VmsFs as InvalidArgument, which
    // FanOutFsAsync would treat as an unreachable instance and cool it down — hiding data from other
    // requests. A bad link/typo must not do that.
    if (!Guid.TryParse(eventUuid, out _))
      return BadRequest(new { error = "valid eventUuid is required" });

    var scope = await access.ScopeAsync(User, RightActions.ViewArchive, ct);
    var lookup = await LookupEventClipsAsync(eventUuid, scope, ct);
    if (EventLookupError(lookup) is { } lookupError)
      return lookupError;
    var clipsResp = lookup.Clips!;

    var clips = clipsResp.Recordings
      .Select(ToRecordingDto)
      .OrderBy(c => c.StartTime)
      .ThenBy(c => c.ClipUid, StringComparer.Ordinal)
      .ToList();

    return Ok(new EventClipsResponseDto { Clips = clips });
  }

  [Authorize(Policy = AuthPolicies.AdminOnly)]
  [HttpGet("activity")]
  public async Task<IActionResult> GetFsActivity([FromQuery] int? limit, CancellationToken ct)
  {
    var lim = (uint)(limit ?? 100);
    var batch = await registry.FanOutFsAsync((c, o) => c.GetFsActivityAsync(new GetFsActivityRequest { Limit = lim }, o).ResponseAsync, ct);
    var sorted = FsFanOutMerge.MergeFsActivity(batch.Results, (int)lim)
      .Select(x => new FsFileEventDto
      {
        ClipUid    = x.Event.ClipUid,
        FilePath   = x.Event.FilePath,
        CameraId   = x.Event.CameraId,
        StreamName = x.Event.StreamName,
        Retained   = x.Event.Retained,
        SizeBytes  = x.Event.SizeBytes,
        OccurredAt = x.Event.OccurredAt.ToDateTime(),
        EventType  = x.Event.EventType,
        EndTs      = x.Event.EndTs?.ToDateTime(),
      })
      .ToList();

    var significantFailures = batch.Failures.Where(f => f.AffectsCompleteness).ToList();
    return Ok(new FsActivityResponseDto
    {
      Events = sorted,
      Incomplete = significantFailures.Count > 0,
      UnavailableSources = significantFailures.Select(f => f.FsId).Distinct(StringComparer.Ordinal)
        .OrderBy(id => id, StringComparer.Ordinal).ToList(),
    });
  }

  [RequiresRight(RightActions.ViewArchive)]
  [HttpGet("frame-jpeg")]
  public async Task<IActionResult> GetFrameJpeg(
    [FromQuery] string cameraId,
    [FromQuery] string? streamName,
    [FromQuery] string timestamp,
    CancellationToken ct)
  {
    if (string.IsNullOrWhiteSpace(cameraId))
      return BadRequest(new { error = "cameraId is required" });

    if (string.IsNullOrWhiteSpace(timestamp))
      return BadRequest(new { error = "timestamp is required" });

    if (!DateTime.TryParse(timestamp, null, System.Globalization.DateTimeStyles.RoundtripKind, out var tsUtc))
      return BadRequest(new { error = "timestamp must be RFC3339 / ISO 8601" });

    tsUtc = ToUtc(tsUtc);

    var cam = await manager.Get(cameraId);
    if (cam is null)
      return NotFound(new { error = "camera not found" });

    if (string.IsNullOrWhiteSpace(cam.ServerId))
      return StatusCode(503, new { error = "camera has no assigned media server" });

    var jpegFsClient = registry.GetFsClient(cam.ServerId);
    var fsReq = new GetRecordingsAroundRequest
    {
      CameraId  = cameraId,
      Timestamp = Timestamp.FromDateTime(tsUtc),
      Limit     = 3
    };
    if (!string.IsNullOrWhiteSpace(streamName))
      fsReq.StreamName = streamName;

    var fsResp = await jpegFsClient.GetRecordingsAroundAsync(fsReq, cancellationToken: ct);

    var rec = fsResp.Recordings
      .Where(r => r.StartTs.ToDateTime() <= tsUtc)
      .OrderByDescending(r => r.StartTs.ToDateTime())
      .FirstOrDefault();

    if (rec is null)
      return NotFound(new { error = "no recording found for the given timestamp" });

    var offsetMs = (long)(tsUtc - rec.StartTs.ToDateTime()).TotalMilliseconds;
    if (offsetMs < 0) offsetMs = 0;

    ArchiveFrameJpegRequest frameRequest;
    if (registry.IsMediaForwarded(cam.ServerId))
    {
      // Over the link the Site passes the clip UID; the owning Node proves ownership and resolves
      // the file path locally, so the path never travels between contours.
      frameRequest = new ArchiveFrameJpegRequest { ClipUid = rec.ClipUid, OffsetMs = offsetMs };
    }
    else
    {
      var stat = await jpegFsClient.StatArchiveTsAsync(
        new StatArchiveTsRequest { ClipUid = rec.ClipUid }, cancellationToken: ct);

      if (!stat.Exists)
        return NotFound(new { error = stat.Message });
      frameRequest = new ArchiveFrameJpegRequest { FilePath = stat.FilePath, OffsetMs = offsetMs };
    }

    var mediaResp = await GetMediaClient(cam.ServerId).GetArchiveFrameJpegAsync(
      frameRequest, FrameCallOptions(ct));

    if (!mediaResp.Success)
      return StatusCode(500, new { error = mediaResp.Message });

    return File(mediaResp.Jpeg.ToByteArray(), "image/jpeg");
  }
}
