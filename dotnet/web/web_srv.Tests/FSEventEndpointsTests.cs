using System.Security.Claims;
using System.Text.Json;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Vms.Cfg;
using Vms.Fs;
using VmsLog;
using web_srv.Authorization;
using web_srv.Server.Controllers;
using web_srv.Types.Dto;

namespace web_srv.Tests;

// The event-clips / event-playlists lookup and the retention-event listing through the controller:
// a legitimate NotFound at a source is not an outage, failed sources are reported only within the
// caller's rights scope, and the body/status never names a foreign source or reveals a foreign
// event. Sources are driven by a scripted CallInvoker while the registry, fan-out and rights
// checks are the real code paths used in production.
public sealed class FSEventEndpointsTests
{
  private const string ServerA = "node-a";
  private const string ServerB = "node-b";
  private const string FsA = "vmsfs-a";
  private const string FsB = "vmsfs-b";
  private const string CameraA = "11111111-0000-0000-0000-00000000000a";
  private const string CameraB = "11111111-0000-0000-0000-00000000000b";
  private const string EventUuid = "aaaaaaaa-0000-0000-0000-000000000001";
  private const string EventId = "event-1";
  private const string NotFoundError = "event not found";
  private static readonly DateTime Base = new(2026, 12, 29, 10, 0, 0, DateTimeKind.Utc);

  private sealed class FakeInvokerFactory(
    Func<string, string, object?, CallOptions, object?> handler) : IServiceInvokerFactory
  {
    private readonly Dictionary<string, CallInvoker> _invokers = new(StringComparer.Ordinal);

    public CallInvoker Get(string appId)
    {
      if (!_invokers.TryGetValue(appId, out var invoker))
      {
        invoker = new HandlerInvoker(appId, handler);
        _invokers[appId] = invoker;
      }
      return invoker;
    }
  }

  private sealed class HandlerInvoker(
    string appId,
    Func<string, string, object?, CallOptions, object?> handler) : CallInvoker
  {
    public override AsyncUnaryCall<TResponse> AsyncUnaryCall<TRequest, TResponse>(
      Method<TRequest, TResponse> method, string? host, CallOptions options, TRequest request)
    {
      async Task<TResponse> Run()
      {
        var value = handler(appId, method.Name, request, options)
          ?? throw new InvalidOperationException("the test handler returned null");
        return (TResponse)value;
      }

      return new AsyncUnaryCall<TResponse>(
        Run(),
        Task.FromResult(new Metadata()),
        () => Status.DefaultSuccess,
        () => new Metadata(),
        () => { });
    }

    public override TResponse BlockingUnaryCall<TRequest, TResponse>(
      Method<TRequest, TResponse> method, string? host, CallOptions options, TRequest request) =>
      throw new NotSupportedException();

    public override AsyncServerStreamingCall<TResponse> AsyncServerStreamingCall<TRequest, TResponse>(
      Method<TRequest, TResponse> method, string? host, CallOptions options, TRequest request) =>
      throw new NotSupportedException();

    public override AsyncClientStreamingCall<TRequest, TResponse> AsyncClientStreamingCall<TRequest, TResponse>(
      Method<TRequest, TResponse> method, string? host, CallOptions options) =>
      throw new NotSupportedException();

    public override AsyncDuplexStreamingCall<TRequest, TResponse> AsyncDuplexStreamingCall<TRequest, TResponse>(
      Method<TRequest, TResponse> method, string? host, CallOptions options) =>
      throw new NotSupportedException();
  }

  private sealed class CfgInvoker(ListMediaServersResponse servers) : CallInvoker
  {
    public override AsyncUnaryCall<TResponse> AsyncUnaryCall<TRequest, TResponse>(
      Method<TRequest, TResponse> method, string? host, CallOptions options, TRequest request)
    {
      Task<TResponse> Run() => method.Name == "ListMediaServers"
        ? Task.FromResult((TResponse)(object)servers)
        : Task.FromException<TResponse>(new RpcException(new Status(StatusCode.Unimplemented, method.Name)));

      return new AsyncUnaryCall<TResponse>(
        Run(),
        Task.FromResult(new Metadata()),
        () => Status.DefaultSuccess,
        () => new Metadata(),
        () => { });
    }

    public override TResponse BlockingUnaryCall<TRequest, TResponse>(
      Method<TRequest, TResponse> method, string? host, CallOptions options, TRequest request) =>
      throw new NotSupportedException();

    public override AsyncServerStreamingCall<TResponse> AsyncServerStreamingCall<TRequest, TResponse>(
      Method<TRequest, TResponse> method, string? host, CallOptions options, TRequest request) =>
      throw new NotSupportedException();

    public override AsyncClientStreamingCall<TRequest, TResponse> AsyncClientStreamingCall<TRequest, TResponse>(
      Method<TRequest, TResponse> method, string? host, CallOptions options) =>
      throw new NotSupportedException();

    public override AsyncDuplexStreamingCall<TRequest, TResponse> AsyncDuplexStreamingCall<TRequest, TResponse>(
      Method<TRequest, TResponse> method, string? host, CallOptions options) =>
      throw new NotSupportedException();
  }

  private sealed class FakeCameras : ICameraManager
  {
    public Dictionary<string, string> ServerByCamera { get; } = new(StringComparer.Ordinal)
    {
      [CameraA] = ServerA,
      [CameraB] = ServerB,
    };
    public int ListCalls { get; private set; }
    public bool FailRouteLookup { get; set; }

    public Task<IReadOnlyList<string>> CameraIdsOnServer(string serverId, CancellationToken ct = default)
    {
      if (FailRouteLookup)
        throw new RpcException(new Status(StatusCode.Unavailable, "vmscfg down"));
      IReadOnlyList<string> ids = ServerByCamera
        .Where(pair => pair.Value == serverId)
        .Select(pair => pair.Key)
        .ToList();
      return Task.FromResult(ids);
    }

    public Task<List<CameraSetupDto>> List(CancellationToken ct = default)
    {
      ListCalls++;
      throw new InvalidOperationException("the full camera list must not be read for source visibility");
    }

    public Task<CameraMoveDto> BeginCameraMove(string cameraId, string toServerId, CancellationToken ct = default) =>
      throw new NotSupportedException();
    public Task<CameraMoveDto?> GetCameraMove(string cameraId, CancellationToken ct = default) =>
      throw new NotSupportedException();
    public Task<CameraMoveDto> CancelCameraMove(string moveId, CancellationToken ct = default) =>
      throw new NotSupportedException();

    public Task<CameraSetupDto?> Get(string id, CancellationToken ct = default)
    {
      return Task.FromResult(ServerByCamera.TryGetValue(id, out var serverId)
        ? new CameraSetupDto { CameraId = id, Name = id, ServerId = serverId }
        : null);
    }

    public Task<bool> Add(CameraSetupDto dto, CancellationToken ct = default) => throw new NotSupportedException();
    public Task<bool> Remove(string id, CancellationToken ct = default) => throw new NotSupportedException();
    public Task<HashSet<string>> AnalyticsEnabledCameraIds(CancellationToken ct = default) => Task.FromResult(new HashSet<string>());
    public Task<bool> HasEnabledAnalyticsWatch(string cameraId, CancellationToken ct = default) => Task.FromResult(false);
    public Task<List<MediaServerNodeDto>> ListServers(CancellationToken ct = default) => throw new NotSupportedException();
    public Task<bool> SetSetup(CameraSetupDto dto, CancellationToken ct = default) => throw new NotSupportedException();
    public Task<bool?> GetArmed(string cameraId, CancellationToken ct = default) => Task.FromResult<bool?>(null);
    public Task<List<MediaMtxServerDto>> ListMediaMtxServers(CancellationToken ct = default) => throw new NotSupportedException();
    public Task<(bool Success, string Message)> UpsertMediaMtxServer(MediaMtxServerDto dto, CancellationToken ct = default) => throw new NotSupportedException();
    public Task<(bool Success, string Message)> RemoveMediaMtxServer(string id, CancellationToken ct = default) => throw new NotSupportedException();
    public Task<MediaMtxServerDto?> GetCameraMediaMtxServer(string cameraId, CancellationToken ct = default) => throw new NotSupportedException();
    public Task<ulong> GetNodeConfigGeneration(string serverId, CancellationToken ct = default) => Task.FromResult(0UL);
  }

  private sealed class FakeRights(RightsScope scope) : IRightsService
  {
    public Task<bool> IsAllowedAsync(ClaimsPrincipal user, string cameraId, string action, CancellationToken ct) =>
      Task.FromResult(scope.Contains(cameraId));

    public Task<RightsScope> ScopeAsync(ClaimsPrincipal user, string action, CancellationToken ct) =>
      Task.FromResult(scope);

    public void Invalidate(string username) { }
  }

  private sealed class Harness
  {
    public FakeCameras Cameras { get; } = new();
    public ServerPairRegistry Registry { get; private set; } = null!;
    public int FsACalls { get; private set; }
    public int FsBCalls { get; private set; }

    public static async Task<Harness> CreateAsync(
      Func<string, string, object?, CallOptions, object?> handler)
    {
      var harness = new Harness();
      var servers = new ListMediaServersResponse
      {
        Servers =
        {
          new MediaServerNode { ServerId = ServerA, FsId = FsA },
          new MediaServerNode { ServerId = ServerB, FsId = FsB },
        },
      };
      var factory = new FakeInvokerFactory((fsId, method, request, options) =>
      {
        if (fsId == FsA) harness.FsACalls++;
        if (fsId == FsB) harness.FsBCalls++;
        return handler(fsId, method, request, options);
      });
      harness.Registry = new ServerPairRegistry(
        new CfgService.CfgServiceClient(new CfgInvoker(servers)),
        NullLogger<ServerPairRegistry>.Instance,
        factory);
      await harness.Registry.InitAsync();
      return harness;
    }

    public FSController Controller(RightsScope scope)
    {
      var controller = new FSController(
        Cameras,
        Registry,
        new FakeRights(scope),
        NullLogger<FSController>.Instance);
      controller.ControllerContext = new ControllerContext
      {
        HttpContext = new DefaultHttpContext
        {
          User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "tester")], "test")),
        },
      };
      return controller;
    }
  }

  private static RightsScope ScopeOf(params string[] cameras) =>
    RightsScope.Of(cameras.ToHashSet(StringComparer.Ordinal));

  private static GetRecordingsResponse ClipsFor(string cameraId)
  {
    var response = new GetRecordingsResponse();
    response.Recordings.Add(new Recording
    {
      CameraId = cameraId,
      StreamName = "main",
      FilePath = "clip.mp4",
      StartTs = Timestamp.FromDateTime(Base),
      EndTs = Timestamp.FromDateTime(Base.AddMinutes(1)),
      SizeBytes = 1024,
      ClipUid = "bbbbbbbb-0000-0000-0000-000000000001",
    });
    return response;
  }

  private static ListRetentionEventsResponse Rows(params RetentionEventRow[] rows)
  {
    var response = new ListRetentionEventsResponse();
    response.Events.AddRange(rows);
    return response;
  }

  private static RetentionEventRow Row(string eventId, string cameraId, DateTime start, string eventUuid) =>
    new()
    {
      EventId = eventId,
      CameraId = cameraId,
      AlarmStartTs = Timestamp.FromDateTime(start),
      EventUuid = eventUuid,
    };

  private static JsonElement Body(IActionResult result)
  {
    var value = ((ObjectResult)result).Value;
    var json = JsonSerializer.Serialize(value, new JsonSerializerOptions(JsonSerializerDefaults.Web));
    return JsonDocument.Parse(json).RootElement.Clone();
  }

  private static void AssertNotFound(IActionResult result)
  {
    var notFound = Assert.IsType<NotFoundObjectResult>(result);
    Assert.Equal(StatusCodes.Status404NotFound, notFound.StatusCode);
    var body = Body(result);
    Assert.Equal(NotFoundError, body.GetProperty("error").GetString());
    Assert.False(body.TryGetProperty("unavailableSources", out _));
  }

  private static void AssertBadRequest(IActionResult result)
  {
    var bad = Assert.IsType<BadRequestObjectResult>(result);
    Assert.Equal(StatusCodes.Status400BadRequest, bad.StatusCode);
  }

  private static void AssertUnavailable(IActionResult result, params string[] unavailableSources)
  {
    var status = Assert.IsType<ObjectResult>(result);
    Assert.Equal(StatusCodes.Status503ServiceUnavailable, status.StatusCode);
    var body = Body(result);
    Assert.False(string.IsNullOrWhiteSpace(body.GetProperty("error").GetString()));
    var sources = body.GetProperty("unavailableSources").EnumerateArray()
      .Select(e => e.GetString()!)
      .ToArray();
    Assert.Equal(unavailableSources, sources);
  }

  [Fact]
  public async Task Event_clips_all_sources_report_not_found_is_404_not_503()
  {
    var harness = await Harness.CreateAsync((_, method, _, _) =>
      method == "GetClipsForEvent"
        ? throw new RpcException(new Status(StatusCode.NotFound, "event not found"))
        : throw new NotSupportedException(method));

    var result = await harness.Controller(RightsScope.Everything)
      .GetEventClips(EventUuid, CancellationToken.None);

    AssertNotFound(result);
  }

  [Fact]
  public async Task Event_clips_one_allowed_source_found_is_200()
  {
    var harness = await Harness.CreateAsync((fsId, method, _, _) =>
      fsId == FsA && method == "GetClipsForEvent"
        ? ClipsFor(CameraA)
        : throw new RpcException(new Status(StatusCode.NotFound, "event not found")));

    var result = await harness.Controller(ScopeOf(CameraA))
      .GetEventClips(EventUuid, CancellationToken.None);

    var ok = Assert.IsType<OkObjectResult>(result);
    var dto = Assert.IsType<EventClipsResponseDto>(ok.Value);
    Assert.Single(dto.Clips);
    Assert.Equal("clip.mp4", dto.Clips[0].FilePath);
  }

  [Fact]
  public async Task Event_clips_no_result_with_relevant_source_unavailable_is_503()
  {
    var harness = await Harness.CreateAsync((fsId, method, _, _) =>
      fsId == FsA
        ? throw new RpcException(new Status(StatusCode.Unavailable, "node offline"))
        : throw new RpcException(new Status(StatusCode.NotFound, "event not found")));

    var result = await harness.Controller(ScopeOf(CameraA))
      .GetEventClips(EventUuid, CancellationToken.None);

    AssertUnavailable(result, FsA);
  }

  [Fact]
  public async Task Event_playlists_shares_the_same_typed_outcomes()
  {
    var harness = await Harness.CreateAsync((fsId, method, _, _) =>
      fsId == FsA
        ? throw new RpcException(new Status(StatusCode.Unavailable, "node offline"))
        : throw new RpcException(new Status(StatusCode.NotFound, "event not found")));

    var unavailable = await harness.Controller(ScopeOf(CameraA))
      .GetEventPlaylists(EventUuid, CancellationToken.None);
    AssertUnavailable(unavailable, FsA);
  }

  [Fact]
  public async Task Event_playlists_all_sources_report_not_found_is_404()
  {
    var harness = await Harness.CreateAsync((_, method, _, _) =>
      method == "GetClipsForEvent"
        ? throw new RpcException(new Status(StatusCode.NotFound, "event not found"))
        : throw new NotSupportedException(method));

    var result = await harness.Controller(ScopeOf(CameraA))
      .GetEventPlaylists(EventUuid, CancellationToken.None);

    AssertNotFound(result);
  }

  [Fact]
  public async Task Event_playlists_found_allowed_event_is_200()
  {
    var harness = await Harness.CreateAsync((fsId, method, _, _) =>
      fsId == FsA && method == "GetClipsForEvent"
        ? ClipsFor(CameraA)
        : throw new RpcException(new Status(StatusCode.NotFound, "event not found")));

    var result = await harness.Controller(ScopeOf(CameraA))
      .GetEventPlaylists(EventUuid, CancellationToken.None);

    Assert.IsType<OkObjectResult>(result);
  }

  [Fact]
  public async Task Event_clips_invalid_uuid_is_400_before_any_fan_out()
  {
    var harness = await Harness.CreateAsync((_, method, _, _) =>
      throw new NotSupportedException(method));

    var result = await harness.Controller(RightsScope.Everything)
      .GetEventClips("not-a-uuid", CancellationToken.None);

    AssertBadRequest(result);
    Assert.Equal(0, harness.FsACalls);
    Assert.Equal(0, harness.FsBCalls);
  }

  [Fact]
  public async Task Event_clips_request_error_from_source_is_400_and_does_not_trip_cooldown()
  {
    var invalid = true;
    var harness = await Harness.CreateAsync((fsId, method, _, _) =>
    {
      if (method != "GetClipsForEvent")
        throw new NotSupportedException(method);
      if (fsId == FsA)
        return invalid
          ? throw new RpcException(new Status(StatusCode.InvalidArgument, "bad request"))
          : ClipsFor(CameraA);
      throw new RpcException(new Status(StatusCode.NotFound, "event not found"));
    });

    var controller = harness.Controller(ScopeOf(CameraA));
    AssertBadRequest(await controller.GetEventClips(EventUuid, CancellationToken.None));

    invalid = false;
    var recovered = await controller.GetEventClips(EventUuid, CancellationToken.None);
    Assert.IsType<OkObjectResult>(recovered);
    Assert.Equal(2, harness.FsACalls);
  }

  [Fact]
  public async Task Event_clips_foreign_event_answers_like_a_missing_one_even_with_another_source_down()
  {
    var foreignFound = true;
    var sourceADown = false;
    var harness = await Harness.CreateAsync((fsId, method, _, _) =>
    {
      if (method != "GetClipsForEvent")
        throw new NotSupportedException(method);
      if (fsId == FsB)
      {
        if (foreignFound)
          return ClipsFor(CameraB);
        throw new RpcException(new Status(StatusCode.NotFound, "event not found"));
      }
      if (sourceADown)
        throw new RpcException(new Status(StatusCode.Unavailable, "node offline"));
      throw new RpcException(new Status(StatusCode.NotFound, "event not found"));
    });

    var controller = harness.Controller(ScopeOf(CameraA));
    var foundOnForeign = await controller.GetEventClips(EventUuid, CancellationToken.None);
    AssertNotFound(foundOnForeign);

    foreignFound = false;
    var missing = await controller.GetEventClips(EventUuid, CancellationToken.None);
    // The caller had no rights on the camera holding the event, so both answer the same 404 body.
    AssertNotFound(missing);
    Assert.Equal(Body(foundOnForeign).GetRawText(), Body(missing).GetRawText());

    // Even when a source that could hold the caller's data is down, a found foreign episode answers
    // 404 (not 503): its existence is not disclosed through the status difference.
    sourceADown = true;
    foreignFound = true;
    var foreignWithOwnSourceDown = await controller.GetEventClips(EventUuid, CancellationToken.None);
    AssertNotFound(foreignWithOwnSourceDown);
  }

  [Fact]
  public async Task Event_clips_unavailable_source_is_named_only_when_the_caller_has_a_visible_camera_there()
  {
    var harness = await Harness.CreateAsync((fsId, method, _, _) =>
    {
      if (method != "GetClipsForEvent")
        throw new NotSupportedException(method);
      if (fsId == FsB)
        throw new RpcException(new Status(StatusCode.Unavailable, "node offline"));
      throw new RpcException(new Status(StatusCode.NotFound, "event not found"));
    });

    var operatorA = await harness.Controller(ScopeOf(CameraA))
      .GetEventClips(EventUuid, CancellationToken.None);
    AssertUnavailable(operatorA);

    var admin = await harness.Controller(RightsScope.Everything)
      .GetEventClips(EventUuid, CancellationToken.None);
    AssertUnavailable(admin, FsB);
  }

  [Fact]
  public async Task Event_clips_client_cancellation_propagates_and_does_not_put_the_source_in_cooldown()
  {
    var cancel = true;
    var harness = await Harness.CreateAsync((fsId, method, _, options) =>
    {
      if (method != "GetClipsForEvent")
        throw new NotSupportedException(method);
      if (cancel && options.CancellationToken.IsCancellationRequested)
        throw new RpcException(new Status(StatusCode.Cancelled, "cancelled"));
      if (fsId == FsA)
        return ClipsFor(CameraA);
      throw new RpcException(new Status(StatusCode.NotFound, "event not found"));
    });
    using var cts = new CancellationTokenSource();
    cts.Cancel();

    var controller = harness.Controller(ScopeOf(CameraA));
    await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
      controller.GetEventClips(EventUuid, cts.Token));

    cancel = false;
    var repeated = await controller.GetEventClips(EventUuid, CancellationToken.None);
    Assert.IsType<OkObjectResult>(repeated);
    Assert.Equal(2, harness.FsACalls);
  }

  [Fact]
  public async Task Event_clips_cancellation_is_not_a_gap_in_retention_listing()
  {
    var cancel = true;
    var harness = await Harness.CreateAsync((fsId, method, _, options) =>
    {
      if (method != "ListRetentionEvents")
        throw new NotSupportedException(method);
      if (cancel && options.CancellationToken.IsCancellationRequested)
        throw new RpcException(new Status(StatusCode.Cancelled, "cancelled"));
      return fsId == FsA ? Rows(Row(EventId, CameraA, Base, EventUuid)) : new ListRetentionEventsResponse();
    });
    using var cts = new CancellationTokenSource();
    cts.Cancel();

    var controller = harness.Controller(ScopeOf(CameraA));
    await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
      controller.ListRetentionEvents(null, null, null, null, null, cts.Token));

    cancel = false;
    var repeated = await controller.ListRetentionEvents(null, null, null, null, null, CancellationToken.None);
    var ok = Assert.IsType<OkObjectResult>(repeated);
    var dto = Assert.IsType<RetentionEventGroupsListDto>(ok.Value);
    Assert.False(dto.Incomplete);
    Assert.Empty(dto.UnavailableSources);
    Assert.Single(dto.Groups);
    Assert.Equal(0, harness.Cameras.ListCalls);
  }

  [Fact]
  public async Task Event_clips_cancellation_single_camera_path_is_not_a_failure()
  {
    var cancel = true;
    var harness = await Harness.CreateAsync((fsId, method, _, options) =>
    {
      if (method != "ListRetentionEvents")
        throw new NotSupportedException(method);
      if (cancel && options.CancellationToken.IsCancellationRequested)
        throw new RpcException(new Status(StatusCode.Cancelled, "cancelled"));
      return Rows(Row(EventId, CameraA, Base, EventUuid));
    });
    using var cts = new CancellationTokenSource();
    cts.Cancel();

    var controller = harness.Controller(ScopeOf(CameraA));
    await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
      controller.ListRetentionEvents(null, null, null, CameraA, null, cts.Token));

    cancel = false;
    var repeated = await controller.ListRetentionEvents(null, null, null, CameraA, null, CancellationToken.None);
    var dto = Assert.IsType<RetentionEventGroupsListDto>(Assert.IsType<OkObjectResult>(repeated).Value);
    Assert.False(dto.Incomplete);
    Assert.Single(dto.Groups);
    Assert.Equal(2, harness.FsACalls);
  }

  [Fact]
  public async Task Retention_listing_keeps_reliability_separate_from_source_name_disclosure()
  {
    var harness = await Harness.CreateAsync((fsId, method, _, _) =>
    {
      if (method != "ListRetentionEvents")
        throw new NotSupportedException(method);
      if (fsId == FsA)
        return Rows(Row(EventId, CameraA, Base, EventUuid));
      throw new RpcException(new Status(StatusCode.Unavailable, "node offline"));
    });

    var operatorResult = await harness.Controller(ScopeOf(CameraA))
      .ListRetentionEvents(null, null, null, null, null, CancellationToken.None);
    var operatorDto = Assert.IsType<RetentionEventGroupsListDto>(
      Assert.IsType<OkObjectResult>(operatorResult).Value);
    Assert.True(operatorDto.Incomplete);
    Assert.Empty(operatorDto.UnavailableSources);
    Assert.Single(operatorDto.Groups);
    Assert.Equal(0, harness.Cameras.ListCalls);

    // A caller who may see a camera on the failing source is told its identifier; the admin too.
    var operatorBResult = await harness.Controller(ScopeOf(CameraB))
      .ListRetentionEvents(null, null, null, null, null, CancellationToken.None);
    var operatorBDto = Assert.IsType<RetentionEventGroupsListDto>(
      Assert.IsType<OkObjectResult>(operatorBResult).Value);
    Assert.True(operatorBDto.Incomplete);
    Assert.Equal([FsB], operatorBDto.UnavailableSources);

    var adminResult = await harness.Controller(RightsScope.Everything)
      .ListRetentionEvents(null, null, null, null, null, CancellationToken.None);
    var adminDto = Assert.IsType<RetentionEventGroupsListDto>(
      Assert.IsType<OkObjectResult>(adminResult).Value);
    Assert.True(adminDto.Incomplete);
    Assert.Equal([FsB], adminDto.UnavailableSources);
  }

  [Fact]
  public async Task Retention_listing_incomplete_page_preserves_the_whole_request_cursor_for_retry()
  {
    var harness = await Harness.CreateAsync((fsId, method, _, _) =>
    {
      if (method != "ListRetentionEvents")
        throw new NotSupportedException(method);
      if (fsId == FsA)
        return Rows(Row(EventId, CameraA, Base, EventUuid));
      throw new RpcException(new Status(StatusCode.Unavailable, "node offline"));
    });
    var beforeCursor = "2026-12-29T10:00:00Z";
    var beforeEventId = "event-0";

    var dto = Assert.IsType<RetentionEventGroupsListDto>(
      Assert.IsType<OkObjectResult>(
        await harness.Controller(ScopeOf(CameraA))
          .ListRetentionEvents(50, beforeCursor, beforeEventId, null, null, CancellationToken.None)).Value);

    Assert.True(dto.Incomplete);
    Assert.Equal(Base, dto.RetryBeforeAlarmStart);
    Assert.Equal(beforeEventId, dto.RetryBeforeEventId);
    Assert.Single(dto.Groups);
  }

  [Fact]
  public async Task Retention_listing_cooldown_skips_the_dead_source_and_still_marks_the_page_incomplete()
  {
    var harness = await Harness.CreateAsync((fsId, method, _, _) =>
    {
      if (method != "ListRetentionEvents")
        throw new NotSupportedException(method);
      if (fsId == FsA)
        return Rows(Row(EventId, CameraA, Base, EventUuid));
      throw new RpcException(new Status(StatusCode.Unavailable, "node offline"));
    });
    var controller = harness.Controller(ScopeOf(CameraA));

    var first = Assert.IsType<RetentionEventGroupsListDto>(
      Assert.IsType<OkObjectResult>(
        await controller.ListRetentionEvents(null, null, null, null, null, CancellationToken.None)).Value);
    var second = Assert.IsType<RetentionEventGroupsListDto>(
      Assert.IsType<OkObjectResult>(
        await controller.ListRetentionEvents(null, null, null, null, null, CancellationToken.None)).Value);

    Assert.True(first.Incomplete);
    Assert.True(second.Incomplete);
    Assert.Empty(second.UnavailableSources);
    Assert.Equal(1, harness.FsBCalls);
  }

  [Fact]
  public async Task Retention_listing_hides_a_source_whose_camera_route_cannot_be_confirmed()
  {
    var harness = await Harness.CreateAsync((fsId, method, _, _) =>
    {
      if (method != "ListRetentionEvents")
        throw new NotSupportedException(method);
      if (fsId == FsA)
        return Rows(Row(EventId, CameraA, Base, EventUuid));
      throw new RpcException(new Status(StatusCode.Unavailable, "node offline"));
    });
    harness.Cameras.FailRouteLookup = true;

    var dto = Assert.IsType<RetentionEventGroupsListDto>(
      Assert.IsType<OkObjectResult>(
        await harness.Controller(ScopeOf(CameraA))
          .ListRetentionEvents(null, null, null, null, null, CancellationToken.None)).Value);

    Assert.True(dto.Incomplete);
    Assert.Empty(dto.UnavailableSources);
  }

  [Fact]
  public async Task Retention_listing_after_a_camera_move_discloses_only_the_source_that_now_holds_it()
  {
    var failing = FsA;
    var harness = await Harness.CreateAsync((fsId, method, _, _) =>
    {
      if (method != "ListRetentionEvents")
        throw new NotSupportedException(method);
      if (fsId == failing)
        throw new RpcException(new Status(StatusCode.Unavailable, "node offline"));
      return Rows(Row(EventId, CameraA, Base, EventUuid));
    });
    var controller = harness.Controller(ScopeOf(CameraA));

    // Before the move: camera-a is on node-a, so FsA is its source.
    var before = Assert.IsType<RetentionEventGroupsListDto>(
      Assert.IsType<OkObjectResult>(
        await controller.ListRetentionEvents(null, null, null, null, null, CancellationToken.None)).Value);
    Assert.True(before.Incomplete);
    Assert.Equal([FsA], before.UnavailableSources);

    // Move camera-a to node-b. Its old source no longer proves a visible link, so its name is not
    // disclosed; the page stays incomplete because historical rows may still live there.
    harness.Cameras.ServerByCamera[CameraA] = ServerB;
    var afterMoveOldFails = Assert.IsType<RetentionEventGroupsListDto>(
      Assert.IsType<OkObjectResult>(
        await controller.ListRetentionEvents(null, null, null, null, null, CancellationToken.None)).Value);
    Assert.True(afterMoveOldFails.Incomplete);
    Assert.Empty(afterMoveOldFails.UnavailableSources);

    // Now the new source fails: the link is confirmed, so its name is disclosed.
    failing = FsB;
    var newSourceFails = Assert.IsType<RetentionEventGroupsListDto>(
      Assert.IsType<OkObjectResult>(
        await controller.ListRetentionEvents(null, null, null, null, null, CancellationToken.None)).Value);
    Assert.True(newSourceFails.Incomplete);
    Assert.Equal([FsB], newSourceFails.UnavailableSources);
    Assert.Equal(0, harness.Cameras.ListCalls);
  }

  [Fact]
  public async Task Retention_completion_failure_is_reported_without_naming_a_foreign_source()
  {
    var harness = await Harness.CreateAsync((fsId, method, request, _) =>
    {
      if (method != "ListRetentionEvents")
        throw new NotSupportedException(method);
      var req = (ListRetentionEventsRequest)request!;
      if (fsId == FsA)
      {
        var response = Rows(Row(EventId, CameraA, Base, EventUuid));
        response.HasMore = req.EventIds.Count == 0;
        return response;
      }
      if (req.EventIds.Count > 0)
        throw new RpcException(new Status(StatusCode.Unavailable, "completion offline"));
      return new ListRetentionEventsResponse();
    });

    var operatorA = Assert.IsType<RetentionEventGroupsListDto>(
      Assert.IsType<OkObjectResult>(
        await harness.Controller(ScopeOf(CameraA))
          .ListRetentionEvents(null, null, null, null, null, CancellationToken.None)).Value);
    Assert.True(operatorA.Incomplete);
    Assert.Empty(operatorA.UnavailableSources);
    Assert.Single(operatorA.Groups);

    var admin = Assert.IsType<RetentionEventGroupsListDto>(
      Assert.IsType<OkObjectResult>(
        await harness.Controller(RightsScope.Everything)
          .ListRetentionEvents(null, null, null, null, null, CancellationToken.None)).Value);
    Assert.True(admin.Incomplete);
    Assert.Equal([FsB], admin.UnavailableSources);
    Assert.Equal(0, harness.Cameras.ListCalls);
  }
}
