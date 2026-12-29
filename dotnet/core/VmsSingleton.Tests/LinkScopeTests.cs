using Grpc.Core;
using Microsoft.Extensions.DependencyInjection;
using Vms.Fs;
using VmsSingleton.Link;

namespace VmsSingleton.Tests;

/// <summary>
/// Regression tests for the 47abc 01-link-scope fixes: the link scope intersects the camera and
/// clip axes, archive ownership is proven on both boundaries before any byte is read, and a
/// target app id is resolved only by the exact (service kind, target app id) route.
/// </summary>
[Collection("link-transport")]
public sealed class LinkScopeTests
{
  private const uint AllowedLimit = 50;
  private const uint ShortLimit = 2;
  private const string ReadArchiveTsMethod = "ReadArchiveTs";
  private const string GetFsActivityMethod = "GetFsActivity";
  private const string IngestedEventType = "ingested";
  private const string OtherFsAppId = "vmsfs-other";
  private static readonly byte[] Payload = [1, 2, 3, 4];

  private static FsFileEvent FileEvent(string cameraId, string clipUid, string eventType = IngestedEventType) => new()
  {
    CameraId = cameraId,
    ClipUid = clipUid,
    EventType = eventType,
  };

  private static GetFsActivityResponse ActivityResponse(params FsFileEvent[] events)
  {
    var response = new GetFsActivityResponse();
    response.Events.AddRange(events);
    return response;
  }

  private static Metadata Target(string targetAppId) => new()
  {
    { LinkTestData.TargetHeader, targetAppId },
  };

  private static void ServeArchive(LinkTestWorld world)
  {
    world.NodeInvokerFactory.Invoker.ReadArchiveTsHandler = (_, _) =>
      new ScriptedArchiveEnumerator(ScriptedArchiveEnumerator.Chunk(Payload));
  }

  private static async Task<byte[]> ReadArchiveAsync(LinkTestWorld world, string clipUid)
  {
    using var channel = world.CreateSiteLocalChannel();
    var client = new FsService.FsServiceClient(channel);
    using var call = client.ReadArchiveTs(
      new ReadArchiveTsRequest { ClipUid = clipUid },
      new CallOptions(headers: Target(LinkTestData.FsAppId)));
    var bytes = new List<byte>();
    while (await call.ResponseStream.MoveNext(CancellationToken.None))
      bytes.AddRange(call.ResponseStream.Current.Data.ToByteArray());
    return bytes.ToArray();
  }

  private static async Task<(RpcException Error, int Bytes)> ReadArchiveRefusedAsync(
    LinkTestWorld world, string clipUid)
  {
    using var channel = world.CreateSiteLocalChannel();
    var client = new FsService.FsServiceClient(channel);
    using var call = client.ReadArchiveTs(
      new ReadArchiveTsRequest { ClipUid = clipUid },
      new CallOptions(headers: Target(LinkTestData.FsAppId)));
    var bytes = 0;
    var error = await Assert.ThrowsAsync<RpcException>(async () =>
    {
      while (await call.ResponseStream.MoveNext(CancellationToken.None))
        bytes += call.ResponseStream.Current.Data.Length;
    });
    return (error, bytes);
  }

  private static async Task<GetFsActivityResponse> GetFsActivityAsync(
    LinkTestWorld world, string targetAppId, uint limit = AllowedLimit)
  {
    using var channel = world.CreateSiteLocalChannel();
    var client = new FsService.FsServiceClient(channel);
    using var call = client.GetFsActivityAsync(
      new GetFsActivityRequest { Limit = limit },
      new CallOptions(headers: Target(targetAppId)));
    return await call.ResponseAsync;
  }

  private static int CountCalls(FakeFsInvoker invoker, string method) =>
    invoker.Calls.Count(c => c.Method == method);

  // ── C1: FsFileEvent filter intersects camera and clip ────────────────────────────────────────

  [Fact]
  public async Task Fs_activity_with_unrestricted_scope_returns_events_on_both_axes()
  {
    await using var world = new LinkTestWorld(new LinkMembershipScope());
    world.NodeInvokerFactory.Invoker.GetFsActivityHandler = (_, _) =>
      Task.FromResult(ActivityResponse(
        FileEvent(LinkTestData.AllowedCamera, LinkTestData.AllowedClip),
        FileEvent(LinkTestData.DeniedCamera, LinkTestData.DeniedClip)));
    await world.StartBothAsync();

    var response = await GetFsActivityAsync(world, LinkTestData.FsAppId);

    Assert.Equal(2, response.Events.Count);
  }

  [Fact]
  public async Task Fs_activity_filter_requires_allowed_camera_and_allowed_clip()
  {
    var scope = new LinkMembershipScope
    {
      CameraIds = [LinkTestData.AllowedCamera],
      ClipUids = [LinkTestData.AllowedClip],
      MaxLimit = AllowedLimit,
    };
    await using var world = new LinkTestWorld(scope);
    world.NodeInvokerFactory.Invoker.GetFsActivityHandler = (_, _) =>
      Task.FromResult(ActivityResponse(
        FileEvent(LinkTestData.AllowedCamera, LinkTestData.AllowedClip),
        FileEvent(LinkTestData.AllowedCamera, LinkTestData.DeniedClip),
        FileEvent(LinkTestData.DeniedCamera, LinkTestData.AllowedClip),
        FileEvent(LinkTestData.DeniedCamera, LinkTestData.DeniedClip)));
    await world.StartBothAsync();

    var response = await GetFsActivityAsync(world, LinkTestData.FsAppId);

    var visible = Assert.Single(response.Events);
    Assert.Equal(LinkTestData.AllowedCamera, visible.CameraId);
    Assert.Equal(LinkTestData.AllowedClip, visible.ClipUid);
  }

  [Fact]
  public async Task Fs_activity_with_only_camera_restriction_ignores_the_clip_axis()
  {
    var scope = new LinkMembershipScope
    {
      CameraIds = [LinkTestData.AllowedCamera],
      MaxLimit = AllowedLimit,
    };
    await using var world = new LinkTestWorld(scope);
    world.NodeInvokerFactory.Invoker.GetFsActivityHandler = (_, _) =>
      Task.FromResult(ActivityResponse(
        FileEvent(LinkTestData.AllowedCamera, LinkTestData.DeniedClip),
        FileEvent(LinkTestData.DeniedCamera, LinkTestData.AllowedClip)));
    await world.StartBothAsync();

    var response = await GetFsActivityAsync(world, LinkTestData.FsAppId);

    var visible = Assert.Single(response.Events);
    Assert.Equal(LinkTestData.AllowedCamera, visible.CameraId);
    Assert.Equal(LinkTestData.DeniedClip, visible.ClipUid);
  }

  [Fact]
  public async Task Fs_activity_with_only_clip_restriction_ignores_the_camera_axis()
  {
    var scope = new LinkMembershipScope
    {
      ClipUids = [LinkTestData.AllowedClip],
      MaxLimit = AllowedLimit,
    };
    await using var world = new LinkTestWorld(scope);
    world.NodeInvokerFactory.Invoker.GetFsActivityHandler = (_, _) =>
      Task.FromResult(ActivityResponse(
        FileEvent(LinkTestData.DeniedCamera, LinkTestData.AllowedClip),
        FileEvent(LinkTestData.AllowedCamera, LinkTestData.DeniedClip)));
    await world.StartBothAsync();

    var response = await GetFsActivityAsync(world, LinkTestData.FsAppId);

    var visible = Assert.Single(response.Events);
    Assert.Equal(LinkTestData.DeniedCamera, visible.CameraId);
    Assert.Equal(LinkTestData.AllowedClip, visible.ClipUid);
  }

  [Fact]
  public async Task Fs_activity_response_above_the_actual_request_limit_is_refused()
  {
    await using var world = new LinkTestWorld();
    world.NodeInvokerFactory.Invoker.GetFsActivityHandler = (_, _) =>
    {
      var events = new List<FsFileEvent>
      {
        FileEvent(LinkTestData.AllowedCamera, LinkTestData.AllowedClip),
        FileEvent(LinkTestData.AllowedCamera, LinkTestData.AllowedClip),
        // The raw response is already oversized; the check must not be hidden by filtering.
        FileEvent(LinkTestData.DeniedCamera, LinkTestData.DeniedClip),
      };
      return Task.FromResult(ActivityResponse([.. events]));
    };
    await world.StartBothAsync();

    using var channel = world.CreateSiteLocalChannel();
    var client = new FsService.FsServiceClient(channel);
    using var call = client.GetFsActivityAsync(
      new GetFsActivityRequest { Limit = ShortLimit },
      new CallOptions(headers: Target(LinkTestData.FsAppId)));
    var ex = await Assert.ThrowsAsync<RpcException>(async () => await call.ResponseAsync);

    Assert.Equal(StatusCode.ResourceExhausted, ex.StatusCode);
    Assert.Contains("limit", ex.Status.Detail, StringComparison.OrdinalIgnoreCase);
    Assert.Equal(1, CountCalls(world.NodeInvokerFactory.Invoker, GetFsActivityMethod));
  }

  [Fact]
  public async Task Scope_and_response_identifiers_match_canonical_guid_forms()
  {
    var scope = new LinkMembershipScope
    {
      CameraIds = [LinkTestData.AllowedCamera.ToUpperInvariant()],
      ClipUids = [Guid.Parse(LinkTestData.AllowedClip).ToString("N").ToUpperInvariant()],
      MaxLimit = AllowedLimit,
    };
    await using var world = new LinkTestWorld(scope);
    world.NodeInvokerFactory.Invoker.GetFsActivityHandler = (_, _) =>
      Task.FromResult(ActivityResponse(FileEvent(LinkTestData.AllowedCamera, LinkTestData.AllowedClip)));
    ServeArchive(world);
    await world.StartBothAsync();

    var activity = await GetFsActivityAsync(world, LinkTestData.FsAppId);
    Assert.Single(activity.Events);

    var upperD = Guid.Parse(LinkTestData.AllowedClip).ToString("D").ToUpperInvariant();
    Assert.Equal(Payload, await ReadArchiveAsync(world, upperD));
  }

  // ── C1: archive ownership proven on both boundaries before the first byte ────────────────────

  [Fact]
  public async Task Archive_read_with_unrestricted_scope_reads_any_existing_recording()
  {
    await using var world = new LinkTestWorld(new LinkMembershipScope());
    ServeArchive(world);
    await world.StartBothAsync();

    Assert.Equal(Payload, await ReadArchiveAsync(world, LinkTestData.DeniedClip));
  }

  [Fact]
  public async Task Archive_read_with_only_camera_scope_refuses_a_clip_of_another_camera()
  {
    var scope = new LinkMembershipScope { CameraIds = [LinkTestData.AllowedCamera] };
    await using var world = new LinkTestWorld(scope);
    ServeArchive(world);
    await world.StartBothAsync();

    Assert.Equal(Payload, await ReadArchiveAsync(world, LinkTestData.AllowedClip));

    var (error, bytes) = await ReadArchiveRefusedAsync(world, LinkTestData.DeniedClip);

    Assert.True(error.StatusCode is StatusCode.PermissionDenied or StatusCode.NotFound,
      $"unexpected denial status: {error.StatusCode} {error.Status.Detail}");
    Assert.Equal(0, bytes);
    Assert.Equal(1, CountCalls(world.NodeInvokerFactory.Invoker, ReadArchiveTsMethod));
  }

  [Fact]
  public async Task Archive_read_with_only_clip_scope_ignores_the_camera_axis()
  {
    var scope = new LinkMembershipScope { ClipUids = [LinkTestData.AllowedClip] };
    await using var world = new LinkTestWorld(scope);
    world.NodeInvokerFactory.Invoker.RecordingCameras[LinkTestData.AllowedClip] = LinkTestData.DeniedCamera;
    ServeArchive(world);
    await world.StartBothAsync();

    Assert.Equal(Payload, await ReadArchiveAsync(world, LinkTestData.AllowedClip));

    var (error, bytes) = await ReadArchiveRefusedAsync(world, LinkTestData.DeniedClip);

    Assert.Equal(StatusCode.PermissionDenied, error.StatusCode);
    Assert.Equal(0, bytes);
    Assert.Equal(1, CountCalls(world.NodeInvokerFactory.Invoker, ReadArchiveTsMethod));
  }

  [Fact]
  public async Task Archive_read_refuses_when_camera_and_clip_axes_contradict()
  {
    var scope = new LinkMembershipScope
    {
      CameraIds = [LinkTestData.AllowedCamera],
      ClipUids = [LinkTestData.DeniedClip],
    };
    await using var world = new LinkTestWorld(scope);
    ServeArchive(world);
    await world.StartBothAsync();

    var (error, bytes) = await ReadArchiveRefusedAsync(world, LinkTestData.DeniedClip);

    Assert.True(error.StatusCode is StatusCode.PermissionDenied or StatusCode.NotFound,
      $"unexpected denial status: {error.StatusCode} {error.Status.Detail}");
    Assert.Equal(0, bytes);
    Assert.Equal(0, CountCalls(world.NodeInvokerFactory.Invoker, ReadArchiveTsMethod));
  }

  [Fact]
  public async Task Archive_read_refuses_an_unknown_clip_uid_before_reading()
  {
    var scope = new LinkMembershipScope { CameraIds = [LinkTestData.AllowedCamera] };
    await using var world = new LinkTestWorld(scope);
    ServeArchive(world);
    await world.StartBothAsync();

    var (error, bytes) = await ReadArchiveRefusedAsync(world, LinkTestData.UnknownClip);

    Assert.Equal(StatusCode.NotFound, error.StatusCode);
    Assert.Equal(0, bytes);
    Assert.Equal(0, CountCalls(world.NodeInvokerFactory.Invoker, ReadArchiveTsMethod));
  }

  [Fact]
  public async Task Archive_read_refuses_when_the_owner_cannot_be_established()
  {
    await using var world = new LinkTestWorld(new LinkMembershipScope());
    world.NodeInvokerFactory.Invoker.GetRecordingByUidHandler = (request, _) =>
      Task.FromResult(new GetRecordingByUidResponse
      {
        Recordings = { new Recording { ClipUid = request.ClipUids[0], CameraId = "" } },
      });
    ServeArchive(world);
    await world.StartBothAsync();

    var (error, bytes) = await ReadArchiveRefusedAsync(world, LinkTestData.AllowedClip);

    Assert.True(error.StatusCode is StatusCode.PermissionDenied or StatusCode.NotFound,
      $"unexpected denial status: {error.StatusCode} {error.Status.Detail}");
    Assert.Equal(0, bytes);
    Assert.Equal(0, CountCalls(world.NodeInvokerFactory.Invoker, ReadArchiveTsMethod));
  }

  [Fact]
  public async Task Node_link_checks_the_local_owner_before_the_first_byte_when_called_directly()
  {
    var scope = new LinkMembershipScope
    {
      CameraIds = [LinkTestData.AllowedCamera],
      ClipUids = [LinkTestData.AllowedClip, LinkTestData.DeniedClip],
    };
    await using var world = new LinkTestWorld(scope);
    ServeArchive(world);
    await world.StartBothAsync();
    var session = world.NodeState!.Current!;

    using var nodeLink = world.CreateNodeLinkChannelFromSite();
    var directFs = new FsService.FsServiceClient(nodeLink);
    using var call = directFs.ReadArchiveTs(
      new ReadArchiveTsRequest { ClipUid = LinkTestData.DeniedClip },
      new CallOptions(headers: new Metadata
      {
        { LinkTestData.ServerHeader, LinkTestData.MemberServerId },
        { LinkTestData.SessionHeader, session.SessionId },
      }));
    var bytes = 0;
    var error = await Assert.ThrowsAsync<RpcException>(async () =>
    {
      while (await call.ResponseStream.MoveNext(CancellationToken.None))
        bytes += call.ResponseStream.Current.Data.Length;
    });

    Assert.Equal(StatusCode.PermissionDenied, error.StatusCode);
    Assert.Equal(0, bytes);
    Assert.Equal(0, CountCalls(world.NodeInvokerFactory.Invoker, ReadArchiveTsMethod));
    Assert.Equal(1, CountCalls(world.NodeInvokerFactory.Invoker, LinkTestData.GetRecordingByUidMethod));
  }

  // ── C2: target app id bound to the service kind of the route ─────────────────────────────────

  [Fact]
  public async Task Target_app_id_under_another_service_kind_is_refused_without_calling_local_fs()
  {
    await using var world = new LinkTestWorld();
    var services = new Dictionary<string, string>(StringComparer.Ordinal)
    {
      [LinkRoutes.ServiceKindFs] = LinkTestData.FsAppId,
      ["onvif"] = LinkTestData.OnvifAppId,
    };
    world.WriteMembership(world.BuildDocument(services: services));
    await world.StartBothAsync();

    var ex = await Assert.ThrowsAsync<RpcException>(async () =>
      await GetFsActivityAsync(world, LinkTestData.OnvifAppId));
    Assert.True(ex.StatusCode is StatusCode.PermissionDenied or StatusCode.NotFound,
      $"unexpected refusal status: {ex.StatusCode} {ex.Status.Detail}");

    using var channel = world.CreateSiteLocalChannel();
    var client = new FsService.FsServiceClient(channel);
    using var stream = client.ReadArchiveTs(
      new ReadArchiveTsRequest { ClipUid = LinkTestData.AllowedClip },
      new CallOptions(headers: Target(LinkTestData.OnvifAppId)));
    var streamError = await Assert.ThrowsAsync<RpcException>(
      async () => await stream.ResponseStream.MoveNext(CancellationToken.None));
    Assert.True(streamError.StatusCode is StatusCode.PermissionDenied or StatusCode.NotFound,
      $"unexpected refusal status: {streamError.StatusCode} {streamError.Status.Detail}");

    Assert.Empty(world.NodeInvokerFactory.Invoker.Calls);
  }

  [Fact]
  public async Task Local_site_link_interface_also_requires_the_service_kind_route()
  {
    await using var world = new LinkTestWorld();
    var services = new Dictionary<string, string>(StringComparer.Ordinal)
    {
      [LinkRoutes.ServiceKindFs] = LinkTestData.FsAppId,
      ["onvif"] = LinkTestData.OnvifAppId,
    };
    world.WriteMembership(world.BuildDocument(services: services));
    await world.StartBothAsync();

    var local = world.SiteHost!.Services.GetRequiredService<ISiteLinkFsClient>();
    var ex = await Assert.ThrowsAsync<RpcException>(() => local.GetFsActivityAsync(
      LinkTestData.OnvifAppId,
      new GetFsActivityRequest { Limit = AllowedLimit },
      null, null, null, CancellationToken.None));

    Assert.True(ex.StatusCode is StatusCode.PermissionDenied or StatusCode.NotFound,
      $"unexpected refusal status: {ex.StatusCode} {ex.Status.Detail}");
    Assert.Empty(world.NodeInvokerFactory.Invoker.Calls);
  }

  [Fact]
  public async Task Node_startup_refuses_membership_without_the_fs_service()
  {
    await using var world = new LinkTestWorld();
    world.WriteMembership(world.BuildDocument(services: new Dictionary<string, string>(StringComparer.Ordinal)
    {
      ["onvif"] = LinkTestData.OnvifAppId,
    }));

    var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => world.StartNodeAsync());

    Assert.Contains(LinkRoutes.ServiceKindFs, ex.Message, StringComparison.OrdinalIgnoreCase);
  }

  [Fact]
  public async Task Node_startup_refuses_a_local_pair_that_disagrees_with_membership()
  {
    await using var world = new LinkTestWorld();
    world.WriteMembership(world.BuildDocument(services: new Dictionary<string, string>(StringComparer.Ordinal)
    {
      [LinkRoutes.ServiceKindFs] = OtherFsAppId,
    }));

    var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => world.StartNodeAsync());

    Assert.Contains("does not match", ex.Message, StringComparison.OrdinalIgnoreCase);
  }

  [Fact]
  public async Task Node_refuses_a_request_when_membership_has_no_service_of_the_route_kind()
  {
    await using var world = new LinkTestWorld();
    await world.StartBothAsync();
    world.WriteMembership(world.BuildDocument(services: new Dictionary<string, string>(StringComparer.Ordinal)
    {
      ["onvif"] = LinkTestData.OnvifAppId,
    }));
    var session = world.NodeState!.Current!;

    using var nodeLink = world.CreateNodeLinkChannelFromSite();
    var fs = new FsService.FsServiceClient(nodeLink);
    using var call = fs.GetFsActivityAsync(
      new GetFsActivityRequest { Limit = AllowedLimit },
      new CallOptions(headers: new Metadata
      {
        { LinkTestData.ServerHeader, LinkTestData.MemberServerId },
        { LinkTestData.SessionHeader, session.SessionId },
      }));
    var ex = await Assert.ThrowsAsync<RpcException>(async () => await call.ResponseAsync);

    Assert.Equal(StatusCode.FailedPrecondition, ex.StatusCode);
    Assert.Empty(world.NodeInvokerFactory.Invoker.Calls);
  }

  [Fact]
  public async Task Node_refuses_a_request_when_its_local_pair_disagrees_with_membership()
  {
    await using var world = new LinkTestWorld();
    await world.StartBothAsync();
    world.WriteMembership(world.BuildDocument(services: new Dictionary<string, string>(StringComparer.Ordinal)
    {
      [LinkRoutes.ServiceKindFs] = OtherFsAppId,
    }));
    var session = world.NodeState!.Current!;

    using var nodeLink = world.CreateNodeLinkChannelFromSite();
    var fs = new FsService.FsServiceClient(nodeLink);
    using var call = fs.GetFsActivityAsync(
      new GetFsActivityRequest { Limit = AllowedLimit },
      new CallOptions(headers: new Metadata
      {
        { LinkTestData.ServerHeader, LinkTestData.MemberServerId },
        { LinkTestData.SessionHeader, session.SessionId },
      }));
    var ex = await Assert.ThrowsAsync<RpcException>(async () => await call.ResponseAsync);

    Assert.Equal(StatusCode.FailedPrecondition, ex.StatusCode);
    Assert.Empty(world.NodeInvokerFactory.Invoker.Calls);
  }

  [Fact]
  public async Task Two_identical_active_targets_in_one_site_scope_are_refused()
  {
    await using var world = new LinkTestWorld();
    var duplicate = new LinkMember
    {
      ServerId = "vms-west",
      MembershipId = "membership-west-1",
      LinkId = "link-west-1",
      Identity = "node:west",
      CertSha256 = LinkTlsMaterial.Sha256Fingerprint(world.NodeCertificate),
      ReverseAddress = $"https://127.0.0.1:{world.NodeLinkPort}",
      Active = true,
      Services = new Dictionary<string, string>(StringComparer.Ordinal)
      {
        [LinkRoutes.ServiceKindFs] = LinkTestData.FsAppId,
      },
      Scope = world.Scope,
    };
    world.WriteMembership(world.BuildDocument(extraMembers: [duplicate]));
    await world.StartBothAsync();

    var ex = await Assert.ThrowsAsync<RpcException>(async () =>
      await GetFsActivityAsync(world, LinkTestData.FsAppId));

    Assert.Equal(StatusCode.FailedPrecondition, ex.StatusCode);
    Assert.Empty(world.NodeInvokerFactory.Invoker.Calls);
  }

  [Fact]
  public async Task Two_isolated_contours_reuse_the_same_local_service_names_independently()
  {
    const string FirstEventType = "first";
    const string SecondEventType = "second";
    await using var first = new LinkTestWorld();
    await using var second = new LinkTestWorld();
    first.NodeInvokerFactory.Invoker.GetFsActivityHandler = (_, _) =>
      Task.FromResult(ActivityResponse(
        FileEvent(LinkTestData.AllowedCamera, LinkTestData.AllowedClip, FirstEventType)));
    second.NodeInvokerFactory.Invoker.GetFsActivityHandler = (_, _) =>
      Task.FromResult(ActivityResponse(
        FileEvent(LinkTestData.AllowedCamera, LinkTestData.AllowedClip, SecondEventType)));
    await first.StartBothAsync();
    await second.StartBothAsync();

    var firstResponse = await GetFsActivityAsync(first, LinkTestData.FsAppId);
    var secondResponse = await GetFsActivityAsync(second, LinkTestData.FsAppId);

    Assert.Equal(FirstEventType, Assert.Single(firstResponse.Events).EventType);
    Assert.Equal(SecondEventType, Assert.Single(secondResponse.Events).EventType);
    Assert.Equal(1, CountCalls(first.NodeInvokerFactory.Invoker, GetFsActivityMethod));
    Assert.Equal(1, CountCalls(second.NodeInvokerFactory.Invoker, GetFsActivityMethod));
  }
}
