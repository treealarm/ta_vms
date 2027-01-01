using Google.Protobuf;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using Vms.Analytics;
using Vms.Fs;
using Vms.Integration;
using Vms.Logger;
using Vms.Onvif;
using VmsLog;
using VmsSingleton.Link;

namespace VmsSingleton.Tests;

/// <summary>Generic typed reverse routes for the live device, analytics and logger groups: the
/// request is checked against the member scope before reaching the Node and streamed rows or
/// response lists are filtered on both boundaries.</summary>
[Collection("link-transport")]
public sealed class LinkLiveRouteTests
{
  private const string SnapshotMethod = "GetSnapshot";
  private const string ContinuousMoveMethod = "ContinuousMove";
  private const string StreamDeviceIoMethod = "StreamDeviceIoStates";
  private const string StreamDetectionsMethod = "StreamCameraDetections";
  private const string ListDetectionsMethod = "ListDetections";
  private const string GetLogsMethod = "GetLogs";
  private const string HealthMethod = "Health";
  private const string RetentionEventsMethod = "ListRetentionEvents";
  private const string IntegrationAppId = LinkTestData.IntegrationAppId;
  private const string EmptyCamera = "";
  private static readonly byte[] SnapshotBytes = [1, 2, 3];

  private static Metadata Target(string targetAppId, string? serverId = null)
  {
    var headers = new Metadata { { LinkTestData.TargetHeader, targetAppId } };
    if (serverId is not null)
      headers.Add(LinkInvocation.TargetServerIdHeader, serverId);
    return headers;
  }

  private static Metadata OnvifTarget() =>
    Target(LinkTestData.OnvifAppId, LinkTestData.MemberServerId);

  [Fact]
  public async Task Onvif_unary_reaches_the_node_pair_and_refuses_a_camera_outside_scope()
  {
    await using var world = new LinkTestWorld();
    var invoker = world.NodeInvokerFactory.Invoker;
    invoker.UnaryHandlers[SnapshotMethod] = (_, _) => new GetSnapshotResponse
    {
      Data = ByteString.CopyFrom(SnapshotBytes),
      MimeType = "image/jpeg",
    };
    await world.StartBothAsync();

    using var channel = world.CreateSiteLocalChannel();
    var client = new OnvifService.OnvifServiceClient(channel);
    using var call = client.GetSnapshotAsync(
      new CameraRequest { SourceId = LinkTestData.AllowedCamera },
      new CallOptions(headers: OnvifTarget()));
    var response = await call.ResponseAsync;
    Assert.Equal(SnapshotBytes, response.Data.ToByteArray());
    Assert.Equal(1, invoker.Calls.Count(c => c.Method == SnapshotMethod));

    using var denied = client.GetSnapshotAsync(
      new CameraRequest { SourceId = LinkTestData.DeniedCamera },
      new CallOptions(headers: OnvifTarget()));
    var error = await Assert.ThrowsAsync<RpcException>(async () => await denied.ResponseAsync);
    Assert.Equal(StatusCode.PermissionDenied, error.StatusCode);
    Assert.Equal(1, invoker.Calls.Count(c => c.Method == SnapshotMethod));
  }

  [Fact]
  public async Task Ptz_command_reaches_the_node_pair_and_denies_a_foreign_camera()
  {
    await using var world = new LinkTestWorld();
    var invoker = world.NodeInvokerFactory.Invoker;
    invoker.UnaryHandlers[ContinuousMoveMethod] = (_, _) => new PtzResponse { Success = true };
    await world.StartBothAsync();

    using var channel = world.CreateSiteLocalChannel();
    var client = new PtzService.PtzServiceClient(channel);
    using var call = client.ContinuousMoveAsync(
      new PtzContinuousMoveRequest { SourceId = LinkTestData.AllowedCamera, Pan = 0.5f },
      new CallOptions(headers: OnvifTarget()));
    Assert.True((await call.ResponseAsync).Success);

    using var denied = client.ContinuousMoveAsync(
      new PtzContinuousMoveRequest { SourceId = LinkTestData.DeniedCamera, Pan = 0.5f },
      new CallOptions(headers: OnvifTarget()));
    var error = await Assert.ThrowsAsync<RpcException>(async () => await denied.ResponseAsync);
    Assert.Equal(StatusCode.PermissionDenied, error.StatusCode);
    Assert.Equal(1, invoker.Calls.Count(c => c.Method == ContinuousMoveMethod));
  }

  [Fact]
  public async Task Device_io_stream_drops_rows_for_foreign_or_unnamed_cameras()
  {
    await using var world = new LinkTestWorld();
    var invoker = world.NodeInvokerFactory.Invoker;
    invoker.StreamHandlers[StreamDeviceIoMethod] = (_, _) => new ListEnumerator<object>(
    [
      new DeviceIoStateUpdate { SourceId = LinkTestData.AllowedCamera, PartKind = "relay", Token = "r1" },
      new DeviceIoStateUpdate { SourceId = LinkTestData.DeniedCamera, PartKind = "relay", Token = "r2" },
      new DeviceIoStateUpdate { SourceId = EmptyCamera, PartKind = "relay", Token = "r3" },
    ]);
    await world.StartBothAsync();

    using var channel = world.CreateSiteLocalChannel();
    var client = new DeviceIoService.DeviceIoServiceClient(channel);
    using var call = client.StreamDeviceIoStates(
      new StreamDeviceIoStatesRequest { SourceId = EmptyCamera },
      new CallOptions(headers: OnvifTarget()));
    var rows = new List<DeviceIoStateUpdate>();
    while (await call.ResponseStream.MoveNext(CancellationToken.None))
      rows.Add(call.ResponseStream.Current);

    var row = Assert.Single(rows);
    Assert.Equal(LinkTestData.AllowedCamera, row.SourceId);
    Assert.Equal("r1", row.Token);
  }

  [Fact]
  public async Task Analytics_detection_stream_filters_each_row_for_the_empty_camera_request()
  {
    await using var world = new LinkTestWorld();
    var invoker = world.NodeInvokerFactory.Invoker;
    invoker.StreamHandlers[StreamDetectionsMethod] = (_, _) => new ListEnumerator<object>(
    [
      new AnalyticsActivityEntry { CameraId = LinkTestData.AllowedCamera, TrackId = 1 },
      new AnalyticsActivityEntry { CameraId = LinkTestData.DeniedCamera, TrackId = 2 },
      new AnalyticsActivityEntry { CameraId = EmptyCamera, TrackId = 3 },
    ]);
    await world.StartBothAsync();

    using var channel = world.CreateSiteLocalChannel();
    var client = new VmsAnalyticsService.VmsAnalyticsServiceClient(channel);
    var options = new CallOptions(headers: Target(LinkTestData.AnalyticsAppId, LinkTestData.MemberServerId));
    using var call = client.StreamCameraDetections(
      new StreamCameraDetectionsRequest { CameraId = EmptyCamera }, options);
    var rows = new List<AnalyticsActivityEntry>();
    while (await call.ResponseStream.MoveNext(CancellationToken.None))
      rows.Add(call.ResponseStream.Current);

    var row = Assert.Single(rows);
    Assert.Equal(LinkTestData.AllowedCamera, row.CameraId);
    Assert.Equal(1, row.TrackId);
  }

  [Fact]
  public async Task Analytics_unary_list_filters_disallowed_detections_from_the_response()
  {
    await using var world = new LinkTestWorld();
    var invoker = world.NodeInvokerFactory.Invoker;
    invoker.UnaryHandlers[ListDetectionsMethod] = (_, _) =>
    {
      var response = new ListDetectionsResponse();
      response.Detections.Add(new Detection { CameraId = LinkTestData.AllowedCamera, Uid = "d1" });
      response.Detections.Add(new Detection { CameraId = LinkTestData.DeniedCamera, Uid = "d2" });
      return response;
    };
    await world.StartBothAsync();

    using var channel = world.CreateSiteLocalChannel();
    var client = new VmsAnalyticsService.VmsAnalyticsServiceClient(channel);
    using var call = client.ListDetectionsAsync(
      new ListDetectionsRequest(),
      new CallOptions(headers: Target(LinkTestData.AnalyticsAppId, LinkTestData.MemberServerId)));
    var response = await call.ResponseAsync;

    var detection = Assert.Single(response.Detections);
    Assert.Equal("d1", detection.Uid);
    Assert.Equal(LinkTestData.AllowedCamera, detection.CameraId);
  }

  [Fact]
  public async Task Fs_generic_list_filters_repeated_response_rows_by_member_scope()
  {
    await using var world = new LinkTestWorld();
    var invoker = world.NodeInvokerFactory.Invoker;
    invoker.UnaryHandlers[RetentionEventsMethod] = (_, _) =>
    {
      var response = new ListRetentionEventsResponse();
      response.Events.Add(new RetentionEventRow
      {
        EventId = "allowed", CameraId = LinkTestData.AllowedCamera, EventUuid = "e1",
      });
      response.Events.Add(new RetentionEventRow
      {
        EventId = "denied", CameraId = LinkTestData.DeniedCamera, EventUuid = "e2",
      });
      return response;
    };
    await world.StartBothAsync();

    using var channel = world.CreateSiteLocalChannel();
    var client = new FsService.FsServiceClient(channel);
    using var call = client.ListRetentionEventsAsync(
      new ListRetentionEventsRequest { Limit = 10 },
      new CallOptions(headers: Target(LinkTestData.FsAppId, LinkTestData.MemberServerId)));
    var response = await call.ResponseAsync;

    var row = Assert.Single(response.Events);
    Assert.Equal("allowed", row.EventId);
    Assert.Equal(1, invoker.Calls.Count(c => c.Method == RetentionEventsMethod));
  }

  [Fact]
  public async Task Integration_calls_route_by_placement_node_and_check_local_placement()
  {
    await using var world = new LinkTestWorld();
    world.LocalIntegrations.Placed.Add(IntegrationAppId);
    var invoker = world.NodeInvokerFactory.Invoker;
    invoker.UnaryHandlers[HealthMethod] = (request, _) => new HealthResponse
    {
      Ok = true,
      Version = "1.0.0",
      ActiveDevices = 2,
    };
    await world.StartBothAsync();

    using var channel = world.CreateSiteLocalChannel();
    var client = new DeviceIntegration.DeviceIntegrationClient(channel);
    var headers = new Metadata
    {
      { LinkTestData.TargetHeader, IntegrationAppId },
      { LinkInvocation.TargetServerIdHeader, LinkTestData.MemberServerId },
    };
    using var call = client.HealthAsync(new HealthRequest(), new CallOptions(headers: headers));
    var response = await call.ResponseAsync;
    Assert.True(response.Ok);
    Assert.Equal(2u, response.ActiveDevices);
    Assert.Equal(1, invoker.Calls.Count(c => c.Method == HealthMethod));

    var unknownHeaders = new Metadata
    {
      { LinkTestData.TargetHeader, "vmsother-east" },
      { LinkInvocation.TargetServerIdHeader, LinkTestData.MemberServerId },
    };
    using var unknown = client.HealthAsync(new HealthRequest(), new CallOptions(headers: unknownHeaders));
    var error = await Assert.ThrowsAsync<RpcException>(async () => await unknown.ResponseAsync);
    Assert.True(error.StatusCode is StatusCode.NotFound or StatusCode.PermissionDenied);
    Assert.Equal(1, invoker.Calls.Count(c => c.Method == HealthMethod));
  }

  [Fact]
  public async Task Integration_observations_are_bound_to_the_authenticated_member_and_session()
  {
    await using var world = new LinkTestWorld();
    await world.StartBothAsync();
    var session = world.SiteState!.Get(LinkTestData.MemberServerId)!;
    using var channel = world.CreateSiteLinkChannelFromNode();
    var client = new Vms.Link.LinkControl.LinkControlClient(channel);
    var batch = new Vms.Link.LinkIntegrationObservationBatch
    {
      Observations =
      {
        new Vms.Link.LinkIntegrationObservation
        {
          IntegrationId = "bacnet",
          AppId = "vmsbacnet-east",
          ApiVersion = 1,
          Version = "1.0.0",
          ManifestJson = "{}",
        },
      },
    };
    var headers = LinkInvocation.BuildCrossContourMetadata(
      null, LinkTestData.MemberServerId, session.SessionId);

    var response = await client.ReportIntegrationObservationsAsync(
      batch, new CallOptions(headers: headers));
    Assert.True(response.Success);
    var report = Assert.Single(world.IntegrationObservations.Reports);
    Assert.Equal(LinkTestData.MemberServerId, report.ServerId);
    var row = Assert.Single(report.Rows);
    Assert.Equal("vmsbacnet-east", row.AppId);

    using var noSession = client.ReportIntegrationObservationsAsync(
      batch, new CallOptions(headers: new Metadata
      {
        { LinkTestData.ServerHeader, LinkTestData.MemberServerId },
      }));
    var error = await Assert.ThrowsAsync<RpcException>(async () => await noSession.ResponseAsync);
    Assert.Equal(StatusCode.Aborted, error.StatusCode);
  }

  [Fact]
  public async Task Logger_calls_use_the_logger_service_route()
  {
    await using var world = new LinkTestWorld();
    var invoker = world.NodeInvokerFactory.Invoker;
    invoker.UnaryHandlers[GetLogsMethod] = (_, _) =>
    {
      var response = new LogResponse();
      response.Logs.Add(new LogEntry { AppId = "vmslogger-east", Message = "node log" });
      return response;
    };
    await world.StartBothAsync();

    using var channel = world.CreateSiteLocalChannel();
    var client = new LogService.LogServiceClient(channel);
    using var call = client.GetLogsAsync(
      new LogRequest { Limit = 10 },
      new CallOptions(headers: Target(LinkTestData.LoggerAppId, LinkTestData.MemberServerId)));
    var response = await call.ResponseAsync;

    var entry = Assert.Single(response.Logs);
    Assert.Equal("node log", entry.Message);
    Assert.Equal(1, invoker.Calls.Count(c => c.Method == GetLogsMethod));
  }
}
