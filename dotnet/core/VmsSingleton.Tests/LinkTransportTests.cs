using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Google.Protobuf;
using Grpc.Core;
using Microsoft.Extensions.DependencyInjection;
using Vms.Fs;
using Vms.Link;
using Vms.Singleton;
using VmsLog;
using VmsSingleton.Link;
using LinkOptions = VmsSingleton.Link.LinkOptions;

namespace VmsSingleton.Tests;

[Collection("link-transport")]
public sealed class LinkTransportTests
{
  private const uint AllowedLimit = 50;
  private const uint OverScopeLimit = 201;
  private const int TimeoutMs = 5_000;

  [Fact]
  public async Task Handshake_establishes_one_session_and_rejects_incompatible_version()
  {
    await using var world = new LinkTestWorld();
    await world.StartBothAsync();

    var siteSession = world.SiteState!.Get(LinkTestData.MemberServerId);
    var nodeSession = world.NodeState!.Current;
    Assert.NotNull(siteSession);
    Assert.NotNull(nodeSession);
    Assert.Equal(1UL, siteSession!.SessionNumber);
    Assert.Equal(siteSession.SessionId, nodeSession!.SessionId);
    Assert.Equal(LinkTestData.MembershipId, siteSession.MembershipId);

    using var channel = world.CreateSiteLinkChannelFromNode();
    var client = new LinkControl.LinkControlClient(channel);
    using var call = client.OpenSession();
    await call.RequestStream.WriteAsync(new LinkFrame
    {
      Hello = new SessionHello
      {
        AuthorityId = LinkTestData.AuthorityId,
        MemberId = LinkTestData.MemberServerId,
        MembershipId = LinkTestData.MembershipId,
        LinkId = LinkTestData.LinkId,
        ProtocolMin = 2,
        ProtocolMax = 2,
      },
    });

    var ex = await Assert.ThrowsAsync<RpcException>(
      async () => await call.ResponseStream.MoveNext(CancellationToken.None));
    Assert.Equal(StatusCode.FailedPrecondition, ex.StatusCode);
    Assert.Contains("incompatible", ex.Status.Detail, StringComparison.OrdinalIgnoreCase);
  }

  [Fact]
  public async Task Typed_fs_activity_call_is_filtered_and_carries_no_dapr_or_user_credentials()
  {
    await using var world = new LinkTestWorld();
    uint? receivedLimit = null;
    world.NodeInvokerFactory.Invoker.GetFsActivityHandler = (request, _) =>
    {
      receivedLimit = request.Limit;
      var response = new GetFsActivityResponse();
      response.Events.Add(new FsFileEvent { CameraId = LinkTestData.AllowedCamera, ClipUid = LinkTestData.AllowedClip });
      response.Events.Add(new FsFileEvent { CameraId = LinkTestData.DeniedCamera, ClipUid = LinkTestData.DeniedClip });
      return Task.FromResult(response);
    };
    await world.StartBothAsync();

    using var channel = world.CreateSiteLocalChannel();
    var client = new FsService.FsServiceClient(channel);
    var headers = new Metadata
    {
      { LinkTestData.TargetHeader, LinkTestData.FsAppId },
      { "authorization", "Bearer user-secret" },
      { DaprInvocation.AppIdHeader, LinkTestData.FsAppId },
      { DaprInvocation.StreamHeader, "true" },
    };
    using var call = client.GetFsActivityAsync(
      new GetFsActivityRequest { Limit = AllowedLimit }, new CallOptions(headers: headers));
    var response = await call.ResponseAsync;

    var visible = Assert.Single(response.Events);
    Assert.Equal(LinkTestData.AllowedCamera, visible.CameraId);
    Assert.Equal(AllowedLimit, receivedLimit);

    var localCall = Assert.Single(world.NodeInvokerFactory.Invoker.Calls);
    Assert.Equal("GetFsActivity", localCall.Method);
    Assert.True(localCall.Options.Headers is null || localCall.Options.Headers.Count == 0,
      "NodeLink must call its local pair with fresh metadata, not site/user metadata");
  }

  [Fact]
  public async Task Handshake_and_periodic_check_detect_generation_lag_without_a_config_signal()
  {
    await using var world = new LinkTestWorld(
      generationCheckInterval: TimeSpan.FromMilliseconds(50));
    world.SiteGeneration.Generation = 4;
    world.NodeGeneration.Generation = 4;
    await world.StartBothAsync();

    Assert.True(await WaitUntilAsync(() =>
      world.SiteState!.GetStatus(LinkTestData.MemberServerId) is
        { AppliedGeneration: 4, AuthorityGeneration: 4, GenerationLagging: false }));
    Assert.True(await WaitUntilAsync(() =>
      world.NodeState!.GetStatus() is
        { AppliedGeneration: 4, AuthorityGeneration: 4, GenerationLagging: false }));

    // No configuration-change signal is sent: only the Site's periodic check notices that its
    // desired generation moved while the Node still reports the previous applied generation.
    world.SiteGeneration.Generation = 7;
    Assert.True(await WaitUntilAsync(() =>
      world.SiteState!.GetStatus(LinkTestData.MemberServerId) is
        { AppliedGeneration: 4, AuthorityGeneration: 7, GenerationLagging: true }));
    Assert.True(await WaitUntilAsync(() =>
      world.NodeState!.GetStatus() is
        { AppliedGeneration: 4, AuthorityGeneration: 7, GenerationLagging: true }));

    // The Node applies the slice and reports the new generation in its heartbeat; both sides
    // converge without a reconnect.
    world.NodeGeneration.Generation = 7;
    Assert.True(await WaitUntilAsync(() =>
      world.SiteState!.GetStatus(LinkTestData.MemberServerId) is
        { AppliedGeneration: 7, AuthorityGeneration: 7, GenerationLagging: false }));
    Assert.True(await WaitUntilAsync(() =>
      world.NodeState!.GetStatus() is
        { AppliedGeneration: 7, AuthorityGeneration: 7, GenerationLagging: false }));
  }

  [Fact]
  public async Task Handshake_detects_lag_against_the_generation_reported_in_hello()
  {
    await using var world = new LinkTestWorld();
    world.SiteGeneration.Generation = 5;
    world.NodeGeneration.Generation = 3;
    await world.StartBothAsync();

    Assert.True(await WaitUntilAsync(() =>
      world.SiteState!.GetStatus(LinkTestData.MemberServerId) is
        { AppliedGeneration: 3, AuthorityGeneration: 5, GenerationLagging: true }));
    Assert.True(await WaitUntilAsync(() =>
      world.NodeState!.GetStatus() is
        { AppliedGeneration: 3, AuthorityGeneration: 5, GenerationLagging: true }));
  }

  private static async Task<bool> WaitUntilAsync(Func<bool> condition, int timeoutMs = 5_000)
  {
    var deadline = Environment.TickCount64 + timeoutMs;
    while (Environment.TickCount64 < deadline)
    {
      if (condition()) return true;
      await Task.Delay(20);
    }
    return condition();
  }

  [Fact]
  public async Task Node_config_state_and_consumer_confirmations_are_reported_over_the_link()
  {
    await using var world = new LinkTestWorld();
    world.SiteGeneration.Generation = 7;
    world.NodeGeneration.Generation = 7;
    world.NodeConfigReport.Report = new NodeConfigExecutionReport(
      "applied", "last artifact was rejected", 7,
      [
        new NodeConfigConsumerConfirmation("vms", 6, "camera 'camera-1' is unavailable"),
        new NodeConfigConsumerConfirmation("vmsfs", 7, string.Empty),
      ],
      [
        new LinkAssignmentStop(
          "44444444-4444-4444-4444-444444444444",
          LinkTestData.AllowedCamera,
          2,
          LinkTestData.MemberServerId,
          true,
          ["vms", "vmsfs"],
          [new LinkAssignmentExecutorStop("vms", string.Empty, null)]),
      ])
    {
      DevicePurges =
      [
        new LinkDevicePurgeBarrier(
          LinkTestData.AllowedCamera,
          "camera",
          LinkTestData.MemberServerId,
          "55555555-5555-5555-5555-555555555555",
          3,
          ["vms", "vmsfs"],
          [new LinkDevicePurgeExecutorStop("vms", string.Empty, null)]),
      ],
      NodeBackup = new NodeBackupExecutionReport(
        true, 3, "/backup/node", "/backup/node", new DateTime(2026, 12, 31, 10, 0, 0, DateTimeKind.Utc),
        "ready", "", "verified", "", "p3-7", "succeeded",
        new DateTime(2026, 12, 31, 10, 1, 0, DateTimeKind.Utc), "/backup/node/node-vms-p3-7.tvmb", "",
        new DateTime(2026, 12, 31, 10, 2, 0, DateTimeKind.Utc), true),
    };
    await world.StartBothAsync();

    Assert.True(await WaitUntilAsync(() =>
      world.SiteConfigReports.Reports.Any(r => r.ServerId == LinkTestData.MemberServerId)));
    var first = world.SiteConfigReports.Reports
      .Last(r => r.ServerId == LinkTestData.MemberServerId);
    Assert.Equal("applied", first.Report.Status);
    Assert.Equal("last artifact was rejected", first.Report.Detail);
    Assert.Equal(7UL, first.Report.AppliedGeneration);
    Assert.Equal(2, first.Report.Consumers.Count);
    Assert.Equal(6UL, first.Report.Consumers.Single(c => c.ConsumerId == "vms").Generation);
    Assert.Equal(
      "camera 'camera-1' is unavailable",
      first.Report.Consumers.Single(c => c.ConsumerId == "vms").Error);
    var stop = Assert.Single(first.Report.AssignmentStops);
    Assert.Equal(2UL, stop.AssignmentRevision);
    Assert.True(stop.Complete);
    Assert.Equal(["vms", "vmsfs"], stop.RequiredExecutors);
    Assert.Equal("vms", Assert.Single(stop.Executors).ExecutorId);
    var purge = Assert.Single(first.Report.DevicePurges);
    Assert.Equal(LinkTestData.AllowedCamera, purge.DeviceId);
    Assert.Equal("camera", purge.Kind);
    Assert.Equal(LinkTestData.MemberServerId, purge.ServerId);
    Assert.Equal("55555555-5555-5555-5555-555555555555", purge.DeviceGeneration);
    Assert.Equal(3UL, purge.AssignmentRevision);
    Assert.Equal(["vms", "vmsfs"], purge.RequiredExecutors);
    Assert.Equal("vms", Assert.Single(purge.Executors).ExecutorId);
    Assert.NotNull(first.Report.NodeBackup);
    Assert.True(first.Report.NodeBackup!.Enabled);
    Assert.Equal(3, first.Report.NodeBackup.PeriodDays);
    Assert.Equal("/backup/node", first.Report.NodeBackup.TargetVerifiedPath);
    Assert.Equal("succeeded", first.Report.NodeBackup.LastRunState);
    Assert.Equal("/backup/node/node-vms-p3-7.tvmb", first.Report.NodeBackup.LastBundlePath);
    Assert.True(first.Report.NodeBackup.Ready);

    // The confirmation advances on a later heartbeat and the whole snapshot replaces the old one.
    world.NodeConfigReport.Report = new NodeConfigExecutionReport(
      "applied", string.Empty, 7,
      [new NodeConfigConsumerConfirmation("vms", 7, string.Empty)], []);
    Assert.True(await WaitUntilAsync(() =>
      world.SiteConfigReports.Reports.Last(r => r.ServerId == LinkTestData.MemberServerId)
        .Report is { Detail: "", Consumers: [{ ConsumerId: "vms", Generation: 7, Error: "" }] }));
  }

  [Fact]
  public async Task Linked_directory_listing_is_limited_to_the_storage_base()
  {
    await using var world = new LinkTestWorld();
    ListDirectoriesRequest? received = null;
    world.NodeInvokerFactory.Invoker.ListDirectoriesHandler = (request, _) =>
    {
      received = request;
      var response = new ListDirectoriesResponse { Path = "/base", Writable = true };
      response.Entries.Add(new DirectoryEntry { Path = "/base", Name = "/base", Writable = true });
      return Task.FromResult(response);
    };
    await world.StartBothAsync();

    using var channel = world.CreateSiteLocalChannel();
    var client = new FsService.FsServiceClient(channel);
    var headers = new Metadata { { LinkTestData.TargetHeader, LinkTestData.FsAppId } };

    var response = await client.ListDirectoriesAsync(
      new ListDirectoriesRequest { StorageBaseOnly = true }, new CallOptions(headers: headers));
    Assert.True(response.Writable);
    Assert.True(Assert.Single(response.Entries).Writable);
    Assert.NotNull(received);
    Assert.True(received!.StorageBaseOnly);

    var refused = await Assert.ThrowsAsync<RpcException>(async () =>
      await client.ListDirectoriesAsync(
        new ListDirectoriesRequest(), new CallOptions(headers: headers)).ResponseAsync);
    Assert.Equal(StatusCode.PermissionDenied, refused.StatusCode);
    Assert.Contains("storage base", refused.Status.Detail, StringComparison.OrdinalIgnoreCase);
  }

  [Fact]
  public async Task Link_rejects_over_limit_unknown_target_and_inactive_membership()
  {
    await using var world = new LinkTestWorld();
    await world.StartBothAsync();
    using var channel = world.CreateSiteLocalChannel();
    var client = new FsService.FsServiceClient(channel);

    async Task<RpcException> CallWith(string target, uint limit)
    {
      using var call = client.GetFsActivityAsync(
        new GetFsActivityRequest { Limit = limit },
        new CallOptions(headers: new Metadata { { LinkTestData.TargetHeader, target } }));
      return await Assert.ThrowsAsync<RpcException>(async () => await call.ResponseAsync);
    }

    var overLimit = await CallWith(LinkTestData.FsAppId, OverScopeLimit);
    Assert.Equal(StatusCode.InvalidArgument, overLimit.StatusCode);
    Assert.Contains("limit", overLimit.Status.Detail, StringComparison.OrdinalIgnoreCase);

    var unknown = await CallWith("vmscfg", AllowedLimit);
    Assert.Equal(StatusCode.NotFound, unknown.StatusCode);

    using var deniedStream = client.ReadArchiveTs(
      new ReadArchiveTsRequest { ClipUid = LinkTestData.DeniedClip },
      new CallOptions(headers: new Metadata { { LinkTestData.TargetHeader, LinkTestData.FsAppId } }));
    var denied = await Assert.ThrowsAsync<RpcException>(
      async () => await deniedStream.ResponseStream.MoveNext(CancellationToken.None));
    Assert.Equal(StatusCode.PermissionDenied, denied.StatusCode);

    world.WriteMembership(world.BuildDocument(memberActive: false));
    var inactive = await CallWith(LinkTestData.FsAppId, AllowedLimit);
    Assert.Equal(StatusCode.PermissionDenied, inactive.StatusCode);
    Assert.Contains("not active", inactive.Status.Detail, StringComparison.OrdinalIgnoreCase);
  }

  [Fact]
  public async Task Archive_stream_delivers_first_chunk_before_end_and_copies_bytes_exactly()
  {
    await using var world = new LinkTestWorld();
    var firstBytes = Enumerable.Range(0, 4096).Select(i => (byte)(i % 251)).ToArray();
    var secondBytes = Enumerable.Range(0, 1024).Select(i => (byte)(i % 17)).ToArray();
    var releaseSecond = new ManualResetEventSlim(false);
    var secondReleased = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    world.NodeInvokerFactory.Invoker.ReadArchiveTsHandler = (_, options) =>
      new ScriptedArchiveEnumerator(
        ScriptedArchiveEnumerator.Chunk(firstBytes),
        () =>
        {
          try
          {
            releaseSecond.Wait(options.CancellationToken);
          }
          catch (OperationCanceledException)
          {
            throw;
          }
          secondReleased.TrySetResult();
          return new ReadArchiveTsChunk { Data = ByteString.CopyFrom(secondBytes) };
        });
    await world.StartBothAsync();

    using var channel = world.CreateSiteLocalChannel();
    var client = new FsService.FsServiceClient(channel);
    using var call = client.ReadArchiveTs(
      new ReadArchiveTsRequest { ClipUid = LinkTestData.AllowedClip },
      new CallOptions(headers: new Metadata { { LinkTestData.TargetHeader, LinkTestData.FsAppId } }));

    Assert.True(await call.ResponseStream.MoveNext(CancellationToken.None));
    Assert.Equal(firstBytes, call.ResponseStream.Current.Data.ToByteArray());
    Assert.False(secondReleased.Task.IsCompleted);

    releaseSecond.Set();
    Assert.True(await call.ResponseStream.MoveNext(CancellationToken.None));
    Assert.Equal(secondBytes, call.ResponseStream.Current.Data.ToByteArray());
    Assert.False(await call.ResponseStream.MoveNext(CancellationToken.None));
  }

  [Fact]
  public async Task Archive_stream_cancellation_reaches_the_local_pair_and_releases_the_slot()
  {
    await using var world = new LinkTestWorld();
    var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var downstreamCanceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    world.NodeInvokerFactory.Invoker.ReadArchiveTsHandler = (_, options) =>
    {
      started.TrySetResult();
      return new ScriptedArchiveEnumerator(
        ScriptedArchiveEnumerator.WaitForever(options.CancellationToken, downstreamCanceled));
    };
    await world.StartBothAsync();

    using var channel = world.CreateSiteLocalChannel();
    var client = new FsService.FsServiceClient(channel);
    using var cts = new CancellationTokenSource();
    using var call = client.ReadArchiveTs(
      new ReadArchiveTsRequest { ClipUid = LinkTestData.AllowedClip },
      new CallOptions(
        headers: new Metadata { { LinkTestData.TargetHeader, LinkTestData.FsAppId } },
        cancellationToken: cts.Token));
    var move = call.ResponseStream.MoveNext(cts.Token);
    await started.Task.WaitAsync(TimeSpan.FromSeconds(5));

    cts.Cancel();
    var ex = await Record.ExceptionAsync(async () => await move);
    Assert.True(ex is RpcException or OperationCanceledException);
    await downstreamCanceled.Task.WaitAsync(TimeSpan.FromSeconds(5));
  }

  [Fact]
  public async Task Archive_stream_propagates_deadline_and_partial_failure_trailers()
  {
    await using var world = new LinkTestWorld();
    var seenDeadline = new TaskCompletionSource<DateTime>(TaskCreationOptions.RunContinuationsAsynchronously);
    var downstreamCanceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    world.NodeInvokerFactory.Invoker.GetFsActivityHandler = async (_, options) =>
    {
      seenDeadline.TrySetResult(options.Deadline ?? DateTime.MaxValue);
      try
      {
        await Task.Delay(Timeout.Infinite, options.CancellationToken);
      }
      catch (OperationCanceledException)
      {
        downstreamCanceled.TrySetResult();
        throw;
      }
      return new GetFsActivityResponse();
    };
    await world.StartBothAsync();

    using var channel = world.CreateSiteLocalChannel();
    var client = new FsService.FsServiceClient(channel);
    var deadline = DateTime.UtcNow.AddMilliseconds(300);
    using var call = client.GetFsActivityAsync(
      new GetFsActivityRequest { Limit = 1 },
      new CallOptions(
        headers: new Metadata { { LinkTestData.TargetHeader, LinkTestData.FsAppId } },
        deadline: deadline));

    var ex = await Assert.ThrowsAsync<RpcException>(async () => await call.ResponseAsync);
    Assert.True(ex.StatusCode is StatusCode.DeadlineExceeded or StatusCode.Cancelled);
    var seen = await seenDeadline.Task.WaitAsync(TimeSpan.FromSeconds(5));
    // gRPC transmits a deadline as a duration, so a busy runner can shift the absolute
    // server-side deadline by the request latency; 1s still separates the propagated caller
    // deadline from the 30s default call timeout.
    Assert.True(seen <= deadline.AddSeconds(1), $"downstream deadline {seen:O} exceeded caller {deadline:O}");
    await downstreamCanceled.Task.WaitAsync(TimeSpan.FromSeconds(5));
  }

  [Fact]
  public async Task Archive_stream_error_after_first_chunk_keeps_status_and_allowed_trailer_only()
  {
    await using var world = new LinkTestWorld();
    var firstBytes = new byte[] { 1, 2, 3 };
    world.NodeInvokerFactory.Invoker.ReadArchiveTsHandler = (_, _) =>
      new ScriptedArchiveEnumerator(
        ScriptedArchiveEnumerator.Chunk(firstBytes),
        () => throw new RpcException(
          new Status(StatusCode.Internal, "downstream failed"),
          new Metadata
          {
            { "x-vms-warning", "partial" },
            { "authorization", "secret-trailer" },
          }));
    await world.StartBothAsync();

    using var channel = world.CreateSiteLocalChannel();
    var client = new FsService.FsServiceClient(channel);
    using var call = client.ReadArchiveTs(
      new ReadArchiveTsRequest { ClipUid = LinkTestData.AllowedClip },
      new CallOptions(headers: new Metadata { { LinkTestData.TargetHeader, LinkTestData.FsAppId } }));

    Assert.True(await call.ResponseStream.MoveNext(CancellationToken.None));
    Assert.Equal(firstBytes, call.ResponseStream.Current.Data.ToByteArray());
    var ex = await Assert.ThrowsAsync<RpcException>(
      async () => await call.ResponseStream.MoveNext(CancellationToken.None));
    Assert.Equal(StatusCode.Internal, ex.StatusCode);
    Assert.Equal("downstream failed", ex.Status.Detail);
    Assert.Contains(ex.Trailers, e => e.Key == "x-vms-warning" && e.Value == "partial");
    Assert.DoesNotContain(ex.Trailers, e => e.Key.Equals("authorization", StringComparison.OrdinalIgnoreCase));
  }

  [Fact]
  public async Task Local_site_interface_invokes_node_without_a_dapr_self_call()
  {
    await using var world = new LinkTestWorld();
    world.NodeInvokerFactory.Invoker.GetFsActivityHandler = (_, _) =>
    {
      var response = new GetFsActivityResponse();
      response.Events.Add(new FsFileEvent
      {
        CameraId = LinkTestData.AllowedCamera,
        ClipUid = LinkTestData.AllowedClip,
      });
      return Task.FromResult(response);
    };
    await world.StartBothAsync();

    var client = world.SiteHost!.Services.GetRequiredService<ISiteLinkFsClient>();
    var response = await client.GetFsActivityAsync(
      LinkTestData.FsAppId,
      new GetFsActivityRequest { Limit = 1 },
      null,
      null,
      null,
      CancellationToken.None);

    Assert.Single(response.Events);
    Assert.Equal(LinkTestData.AllowedCamera, response.Events[0].CameraId);
  }

  [Fact]
  public async Task Reverse_direction_failure_is_reported_separately_from_the_control_session()
  {
    await using var world = new LinkTestWorld();
    // The reverse entry is broken from the start, so the trust binding is stable and the control
    // session stays alive while the bounded reverse probe fails.
    world.WriteMembership(
      world.BuildDocument(reverseAddress: $"https://127.0.0.1:{world.SiteLocalPort}"));
    await world.StartBothAsync();

    using var channel = world.CreateSiteLocalChannel();
    var client = new FsService.FsServiceClient(channel);
    using var call = client.GetFsActivityAsync(
      new GetFsActivityRequest { Limit = 1 },
      new CallOptions(headers: new Metadata { { LinkTestData.TargetHeader, LinkTestData.FsAppId } }));
    var ex = await Assert.ThrowsAsync<RpcException>(async () => await call.ResponseAsync);
    Assert.True(ex.StatusCode is StatusCode.Unavailable or StatusCode.Internal or StatusCode.DeadlineExceeded);

    var status = world.SiteState!.GetStatus(LinkTestData.MemberServerId);
    Assert.True(status.ControlSessionActive);
    Assert.False(status.ReverseReachable);
  }

  [Fact]
  public async Task Listeners_have_separate_route_sets_and_reject_methods_outside_allowlist()
  {
    await using var world = new LinkTestWorld();
    await world.StartBothAsync();

    using var siteLink = world.CreateSiteLinkChannelFromNode();
    var fsOnSiteLink = new FsService.FsServiceClient(siteLink);
    var ex1 = await Assert.ThrowsAsync<RpcException>(async () =>
      await fsOnSiteLink.GetFsActivityAsync(
        new GetFsActivityRequest(),
        new CallOptions(headers: new Metadata { { LinkTestData.TargetHeader, LinkTestData.FsAppId } })));
    Assert.Equal(StatusCode.Unimplemented, ex1.StatusCode);

    using var nodeLocal = world.CreateNodeLocalChannel();
    var fsOnNodeLocal = new FsService.FsServiceClient(nodeLocal);
    var ex2 = await Assert.ThrowsAsync<RpcException>(async () =>
      await fsOnNodeLocal.GetFsActivityAsync(
        new GetFsActivityRequest(),
        new CallOptions(headers: new Metadata { { LinkTestData.TargetHeader, LinkTestData.FsAppId } })));
    Assert.Equal(StatusCode.Unimplemented, ex2.StatusCode);

    using var nodeLink = world.CreateNodeLinkChannelFromSite();
    var singletonOnNodeLink = new SingletonService.SingletonServiceClient(nodeLink);
    var ex3 = await Assert.ThrowsAsync<RpcException>(async () =>
      await singletonOnNodeLink.ListEntityStatesAsync(new Google.Protobuf.WellKnownTypes.Empty()));
    Assert.Equal(StatusCode.Unimplemented, ex3.StatusCode);
  }

  [Fact]
  public async Task Second_control_stream_replaces_session_cancels_active_call_and_old_session_is_rejected()
  {
    await using var world = new LinkTestWorld();
    var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var downstreamCanceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    world.NodeInvokerFactory.Invoker.ReadArchiveTsHandler = (_, options) =>
    {
      started.TrySetResult();
      return new ScriptedArchiveEnumerator(
        ScriptedArchiveEnumerator.WaitForever(options.CancellationToken, downstreamCanceled));
    };
    await world.StartBothAsync();

    var firstSession = world.SiteState!.Get(LinkTestData.MemberServerId)!;
    using var local = world.CreateSiteLocalChannel();
    var fs = new FsService.FsServiceClient(local);
    using var call = fs.ReadArchiveTs(
      new ReadArchiveTsRequest { ClipUid = LinkTestData.AllowedClip },
      new CallOptions(headers: new Metadata { { LinkTestData.TargetHeader, LinkTestData.FsAppId } }));
    var move = call.ResponseStream.MoveNext(CancellationToken.None);
    await started.Task.WaitAsync(TimeSpan.FromSeconds(5));

    using var secondChannel = world.CreateSiteLinkChannelFromNode();
    var control = new LinkControl.LinkControlClient(secondChannel);
    using var second = control.OpenSession();
    await second.RequestStream.WriteAsync(new LinkFrame
    {
      Hello = new SessionHello
      {
        AuthorityId = LinkTestData.AuthorityId,
        MemberId = LinkTestData.MemberServerId,
        MembershipId = LinkTestData.MembershipId,
        LinkId = LinkTestData.LinkId,
        ProtocolMin = SiteLinkControlService.ProtocolVersion,
        ProtocolMax = SiteLinkControlService.ProtocolVersion,
        Capabilities = { LinkRoutes.RequiredCapabilities },
        ConnectionNumber = 2,
      },
    });
    Assert.True(await second.ResponseStream.MoveNext(CancellationToken.None));
    Assert.Equal(LinkFrame.BodyOneofCase.Welcome, second.ResponseStream.Current.BodyCase);
    var welcome = second.ResponseStream.Current.Welcome;
    Assert.Equal(2UL, welcome.SessionNumber);

    var ex = await Record.ExceptionAsync(async () => await move);
    Assert.True(ex is RpcException or OperationCanceledException);
    await downstreamCanceled.Task.WaitAsync(TimeSpan.FromSeconds(5));
    Assert.NotEqual(firstSession.SessionId, welcome.SessionId);
    var deadline = Environment.TickCount64 + TimeoutMs;
    while (Environment.TickCount64 < deadline &&
           (world.NodeState!.Current is null || world.NodeState.Current.SessionId == firstSession.SessionId))
      await Task.Delay(20);

    using var nodeLink = world.CreateNodeLinkChannelFromSite();
    var directFs = new FsService.FsServiceClient(nodeLink);
    var stale = await Assert.ThrowsAsync<RpcException>(async () =>
      await directFs.GetFsActivityAsync(
        new GetFsActivityRequest { Limit = 1 },
        new CallOptions(headers: new Metadata
        {
          { LinkTestData.ServerHeader, LinkTestData.MemberServerId },
          { LinkTestData.SessionHeader, firstSession.SessionId },
        })));
    Assert.Equal(StatusCode.Aborted, stale.StatusCode);
  }

  [Fact]
  public async Task Peer_certificate_must_match_membership_fingerprint_and_identity()
  {
    await using var world = new LinkTestWorld();
    await world.StartSiteAsync();
    using var anotherNode = world.Pki.Issue(LinkTestData.MemberIdentity);
    var otherPath = Path.Combine(world.Root, "other-node.crt");
    var otherKey = Path.Combine(world.Root, "other-node.key");
    world.Pki.Write(anotherNode, otherPath, otherKey);
    var otherOptions = world.NodeOptions with
    {
      CertPath = otherPath,
      KeyPath = otherKey,
    };
    using var otherMaterial = LinkTlsMaterial.Load(otherOptions);
    using var channel = world.CreateMtlsChannel(
      $"https://127.0.0.1:{world.SiteLinkPort}", otherMaterial,
      LinkTlsMaterial.Sha256Fingerprint(world.SiteCertificate));
    var client = new LinkControl.LinkControlClient(channel);
    using var call = client.OpenSession();
    await call.RequestStream.WriteAsync(new LinkFrame
    {
      Hello = new SessionHello
      {
        AuthorityId = LinkTestData.AuthorityId,
        MemberId = LinkTestData.MemberServerId,
        MembershipId = LinkTestData.MembershipId,
        LinkId = LinkTestData.LinkId,
        ProtocolMin = SiteLinkControlService.ProtocolVersion,
        ProtocolMax = SiteLinkControlService.ProtocolVersion,
      },
    });

    var ex = await Assert.ThrowsAsync<RpcException>(
      async () => await call.ResponseStream.MoveNext(CancellationToken.None));
    Assert.Equal(StatusCode.Unauthenticated, ex.StatusCode);
    anotherNode.Dispose();
  }

  [Fact]
  public async Task Node_downloads_config_artifact_in_parts_and_stages_it_without_touching_the_database()
  {
    const ulong generation = 3;
    const int tailBytes = 123;
    var partBytes = NodeConfigArtifactRules.MaxChunkBytes;
    var ciphertext = TestNodeConfigArtifacts.Pattern(partBytes * 2 + tailBytes);
    var descriptor = TestNodeConfigArtifacts.Descriptor(
      LinkTestData.MemberServerId, generation, ciphertext);
    var expectedParts = (ciphertext.Length + partBytes - 1) / partBytes;
    var partsServed = 0;
    await using var world = new LinkTestWorld();
    world.SiteGeneration.Generation = generation;
    world.SiteArtifacts.PrepareHandler = (serverId, _) =>
    {
      Assert.Equal(LinkTestData.MemberServerId, serverId);
      return Task.FromResult(descriptor);
    };
    world.SiteArtifacts.FetchHandler = (authorityId, membershipId, serverId, requestedGeneration, ct) =>
    {
      Assert.Equal(LinkTestData.AuthorityId, authorityId);
      Assert.Equal(LinkTestData.MembershipId, membershipId);
      Assert.Equal(LinkTestData.MemberServerId, serverId);
      Assert.Equal(generation, requestedGeneration);
      return TestNodeConfigArtifacts.Stream(
        TestNodeConfigArtifacts.Chunk(ciphertext), ct, () => Interlocked.Increment(ref partsServed));
    };
    await world.StartBothAsync();

    var staging = world.NodeHost!.Services.GetRequiredService<NodeConfigArtifactStaging>();
    Assert.True(await WaitUntilAsync(() => staging.Latest?.Descriptor.Generation == generation));

    Assert.Equal(ciphertext, staging.Latest!.Ciphertext);
    Assert.Equal(descriptor.Sha256, staging.Latest.Descriptor.Sha256);
    Assert.Equal(expectedParts, Volatile.Read(ref partsServed));
    Assert.Contains(LinkTestData.MemberServerId, world.SiteArtifacts.PreparedServerIds);
    Assert.All(
      world.SiteArtifacts.PreparedServerIds,
      id => Assert.Equal(LinkTestData.MemberServerId, id));
    Assert.Equal(
      [LinkTestData.MemberServerId],
      world.SiteArtifacts.Fetches.Select(fetch => fetch.ServerId).Distinct().ToArray());
  }

  [Fact]
  public async Task Broken_artifact_stream_discards_the_partial_assembly_and_a_retry_completes()
  {
    const ulong generation = 2;
    var ciphertext = TestNodeConfigArtifacts.Pattern(NodeConfigArtifactRules.MaxChunkBytes + 512);
    var descriptor = TestNodeConfigArtifacts.Descriptor(
      LinkTestData.MemberServerId, generation, ciphertext);
    var fetchCalls = 0;
    var secondStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var releaseSecond = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    async IAsyncEnumerable<Vms.Cfg.NodeConfigArtifactChunk> BrokenStream(
      [EnumeratorCancellation] CancellationToken ct)
    {
      await Task.Yield();
      var parts = TestNodeConfigArtifacts.Chunk(ciphertext).ToList();
      yield return parts[0];
      await Task.Yield();
      if (parts.Count > 0)
        throw new RpcException(new Status(StatusCode.Unavailable, "connection reset"));
    }

    async IAsyncEnumerable<Vms.Cfg.NodeConfigArtifactChunk> GatedStream(
      [EnumeratorCancellation] CancellationToken ct)
    {
      await releaseSecond.Task.WaitAsync(ct);
      foreach (var part in TestNodeConfigArtifacts.Chunk(ciphertext))
      {
        ct.ThrowIfCancellationRequested();
        yield return part;
      }
    }

    await using var world = new LinkTestWorld();
    world.SiteGeneration.Generation = generation;
    world.SiteArtifacts.PrepareHandler = (_, _) => Task.FromResult(descriptor);
    world.SiteArtifacts.FetchHandler = (_, _, _, _, ct) =>
    {
      if (Interlocked.Increment(ref fetchCalls) == 1)
        return BrokenStream(ct);
      secondStarted.TrySetResult();
      return GatedStream(ct);
    };
    await world.StartBothAsync();

    var staging = world.NodeHost!.Services.GetRequiredService<NodeConfigArtifactStaging>();
    Assert.True(await WaitUntilAsync(() => secondStarted.Task.IsCompleted));
    Assert.Null(staging.Latest);

    releaseSecond.SetResult();
    Assert.True(await WaitUntilAsync(() => staging.Latest?.Descriptor.Generation == generation));
    Assert.Equal(ciphertext, staging.Latest!.Ciphertext);
    Assert.Equal(2, Volatile.Read(ref fetchCalls));
  }

  [Fact]
  public async Task Session_replacement_discards_the_incomplete_artifact_and_the_new_session_downloads_it()
  {
    const ulong generation = 1;
    var ciphertext = TestNodeConfigArtifacts.Pattern(NodeConfigArtifactRules.MaxChunkBytes + 256);
    var descriptor = TestNodeConfigArtifacts.Descriptor(
      LinkTestData.MemberServerId, generation, ciphertext);
    var firstChunkRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var firstStreamCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var fetchCalls = 0;
    async IAsyncEnumerable<Vms.Cfg.NodeConfigArtifactChunk> HungStream(
      [EnumeratorCancellation] CancellationToken ct)
    {
      var parts = TestNodeConfigArtifacts.Chunk(ciphertext).ToList();
      yield return parts[0];
      firstChunkRead.TrySetResult();
      try
      {
        await Task.Delay(Timeout.Infinite, ct);
      }
      catch (OperationCanceledException)
      {
        firstStreamCancelled.TrySetResult();
        throw;
      }
    }

    await using var world = new LinkTestWorld(callTimeout: TimeSpan.FromSeconds(30));
    world.SiteGeneration.Generation = generation;
    world.SiteArtifacts.PrepareHandler = (_, _) => Task.FromResult(descriptor);
    world.SiteArtifacts.FetchHandler = (_, _, _, _, ct) =>
      Interlocked.Increment(ref fetchCalls) == 1
        ? HungStream(ct)
        : TestNodeConfigArtifacts.Stream(TestNodeConfigArtifacts.Chunk(ciphertext), ct);
    await world.StartBothAsync();

    var staging = world.NodeHost!.Services.GetRequiredService<NodeConfigArtifactStaging>();
    await firstChunkRead.Task.WaitAsync(TimeSpan.FromSeconds(5));
    Assert.Null(staging.Latest);

    using var secondChannel = world.CreateSiteLinkChannelFromNode();
    var control = new LinkControl.LinkControlClient(secondChannel);
    using var second = control.OpenSession();
    await second.RequestStream.WriteAsync(new LinkFrame
    {
      Hello = new SessionHello
      {
        AuthorityId = LinkTestData.AuthorityId,
        MemberId = LinkTestData.MemberServerId,
        MembershipId = LinkTestData.MembershipId,
        LinkId = LinkTestData.LinkId,
        ProtocolMin = SiteLinkControlService.ProtocolVersion,
        ProtocolMax = SiteLinkControlService.ProtocolVersion,
        Capabilities = { LinkRoutes.RequiredCapabilities },
        ConnectionNumber = 2,
      },
    });
    Assert.True(await second.ResponseStream.MoveNext(CancellationToken.None));
    Assert.Equal(LinkFrame.BodyOneofCase.Welcome, second.ResponseStream.Current.BodyCase);

    await firstStreamCancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
    Assert.True(await WaitUntilAsync(() => staging.Latest?.Descriptor.Generation == generation));
    Assert.Equal(ciphertext, staging.Latest!.Ciphertext);
    Assert.True(Volatile.Read(ref fetchCalls) >= 2);
  }

  [Fact]
  public async Task Disappeared_artifact_version_is_prepared_again_before_download()
  {
    var firstBytes = TestNodeConfigArtifacts.Pattern(64, seed: 1);
    var secondBytes = TestNodeConfigArtifacts.Pattern(96, seed: 2);
    var firstDescriptor = TestNodeConfigArtifacts.Descriptor(
      LinkTestData.MemberServerId, 1, firstBytes);
    var secondDescriptor = TestNodeConfigArtifacts.Descriptor(
      LinkTestData.MemberServerId, 2, secondBytes);
    var prepareCalls = 0;
    await using var world = new LinkTestWorld();
    world.SiteGeneration.Generation = 2;
    world.SiteArtifacts.PrepareHandler = (_, _) =>
      Task.FromResult(Interlocked.Increment(ref prepareCalls) == 1 ? firstDescriptor : secondDescriptor);
    world.SiteArtifacts.FetchHandler = (_, _, _, generation, ct) =>
      generation == 1
        ? TestNodeConfigArtifacts.Fail(new RpcException(new Status(StatusCode.NotFound, "artifact does not exist")))
        : TestNodeConfigArtifacts.Stream(TestNodeConfigArtifacts.Chunk(secondBytes), ct);
    await world.StartBothAsync();

    var staging = world.NodeHost!.Services.GetRequiredService<NodeConfigArtifactStaging>();
    Assert.True(await WaitUntilAsync(() => staging.Latest?.Descriptor.Generation == 2));
    Assert.Equal(secondBytes, staging.Latest!.Ciphertext);
    Assert.Equal(2, Volatile.Read(ref prepareCalls));
    Assert.Equal(
      [1UL, 2UL],
      world.SiteArtifacts.Fetches.Select(fetch => fetch.Generation).ToArray());
  }

  [Fact]
  public async Task Artifact_above_the_staging_limit_is_refused_before_fetch()
  {
    const int stagingLimitBytes = 1024;
    var ciphertext = TestNodeConfigArtifacts.Pattern(stagingLimitBytes * 2);
    var descriptor = TestNodeConfigArtifacts.Descriptor(
      LinkTestData.MemberServerId, 1, ciphertext);
    await using var world = new LinkTestWorld(nodeStagingLimit: stagingLimitBytes);
    world.SiteGeneration.Generation = 1;
    world.SiteArtifacts.PrepareHandler = (_, _) => Task.FromResult(descriptor);
    world.SiteArtifacts.FetchHandler = (_, _, _, _, ct) =>
      TestNodeConfigArtifacts.Stream(TestNodeConfigArtifacts.Chunk(ciphertext), ct);
    await world.StartBothAsync();

    var staging = world.NodeHost!.Services.GetRequiredService<NodeConfigArtifactStaging>();
    Assert.Equal(stagingLimitBytes, staging.CapacityBytes);
    Assert.True(await WaitUntilAsync(() =>
      world.SiteArtifacts.PreparedServerIds.Count >= 2 &&
      staging.AvailableBytes == staging.CapacityBytes));
    Assert.Empty(world.SiteArtifacts.Fetches);
    Assert.Null(staging.Latest);
    Assert.Equal(stagingLimitBytes, staging.AvailableBytes);
  }

  [Fact]
  public async Task Oversized_artifact_part_is_refused()
  {
    var ciphertext = TestNodeConfigArtifacts.Pattern(NodeConfigArtifactRules.MaxChunkBytes + 10);
    var descriptor = TestNodeConfigArtifacts.Descriptor(
      LinkTestData.MemberServerId, 1, ciphertext);
    await using var world = new LinkTestWorld();
    world.SiteGeneration.Generation = 1;
    world.SiteArtifacts.PrepareHandler = (_, _) => Task.FromResult(descriptor);
    world.SiteArtifacts.FetchHandler = (_, _, _, _, ct) =>
      TestNodeConfigArtifacts.Stream(
        [
          new Vms.Cfg.NodeConfigArtifactChunk
          {
            Data = ByteString.CopyFrom(ciphertext),
            Offset = 0,
            TotalLength = (ulong)ciphertext.Length,
          },
        ], ct);
    await world.StartBothAsync();

    var staging = world.NodeHost!.Services.GetRequiredService<NodeConfigArtifactStaging>();
    Assert.True(await WaitUntilAsync(() =>
      world.SiteArtifacts.PreparedServerIds.Count >= 2 &&
      staging.AvailableBytes == staging.CapacityBytes));
    Assert.Null(staging.Latest);
    Assert.Equal(staging.CapacityBytes, staging.AvailableBytes);
  }

  [Fact]
  public async Task Non_contiguous_artifact_offset_is_refused()
  {
    const int partBytes = 32;
    var ciphertext = TestNodeConfigArtifacts.Pattern(partBytes * 2);
    var descriptor = TestNodeConfigArtifacts.Descriptor(
      LinkTestData.MemberServerId, 1, ciphertext);
    await using var world = new LinkTestWorld();
    world.SiteGeneration.Generation = 1;
    world.SiteArtifacts.PrepareHandler = (_, _) => Task.FromResult(descriptor);
    world.SiteArtifacts.FetchHandler = (_, _, _, _, ct) =>
      TestNodeConfigArtifacts.Stream(
        [
          new Vms.Cfg.NodeConfigArtifactChunk
          {
            Data = ByteString.CopyFrom(ciphertext, 0, partBytes),
            Offset = 0,
            TotalLength = (ulong)ciphertext.Length,
          },
          new Vms.Cfg.NodeConfigArtifactChunk
          {
            Data = ByteString.CopyFrom(ciphertext, partBytes, partBytes),
            Offset = partBytes / 2,
            TotalLength = (ulong)ciphertext.Length,
          },
        ], ct);
    await world.StartBothAsync();

    var staging = world.NodeHost!.Services.GetRequiredService<NodeConfigArtifactStaging>();
    Assert.True(await WaitUntilAsync(() =>
      world.SiteArtifacts.PreparedServerIds.Count >= 2 &&
      staging.AvailableBytes == staging.CapacityBytes));
    Assert.Null(staging.Latest);
    Assert.Equal(staging.CapacityBytes, staging.AvailableBytes);
  }

  [Fact]
  public async Task Artifact_stream_ending_before_the_declared_ciphertext_length_is_refused()
  {
    const int partBytes = 32;
    var ciphertext = TestNodeConfigArtifacts.Pattern(partBytes * 2);
    var descriptor = TestNodeConfigArtifacts.Descriptor(
      LinkTestData.MemberServerId, 1, ciphertext);
    await using var world = new LinkTestWorld();
    world.SiteGeneration.Generation = 1;
    world.SiteArtifacts.PrepareHandler = (_, _) => Task.FromResult(descriptor);
    world.SiteArtifacts.FetchHandler = (_, _, _, _, ct) =>
      TestNodeConfigArtifacts.Stream(
        [
          new Vms.Cfg.NodeConfigArtifactChunk
          {
            Data = ByteString.CopyFrom(ciphertext, 0, partBytes),
            Offset = 0,
            TotalLength = (ulong)ciphertext.Length,
          },
        ], ct);
    await world.StartBothAsync();

    var staging = world.NodeHost!.Services.GetRequiredService<NodeConfigArtifactStaging>();
    Assert.True(await WaitUntilAsync(() =>
      world.SiteArtifacts.PreparedServerIds.Count >= 2 &&
      staging.AvailableBytes == staging.CapacityBytes));
    Assert.Null(staging.Latest);
    Assert.Equal(staging.CapacityBytes, staging.AvailableBytes);
  }

  [Fact]
  public async Task Artifact_delivery_methods_are_allowed_only_on_the_site_link_entry()
  {
    await using var world = new LinkTestWorld();
    await world.StartBothAsync();

    using var nodeLink = world.CreateNodeLinkChannelFromSite();
    var nodeControl = new LinkControl.LinkControlClient(nodeLink);
    var nodeEx = await Assert.ThrowsAsync<RpcException>(async () =>
      await nodeControl.PrepareNodeConfigArtifactAsync(new LinkNodeConfigArtifactRequest()));
    Assert.Equal(StatusCode.Unimplemented, nodeEx.StatusCode);

    using var siteLocal = world.CreateSiteLocalChannel();
    var localControl = new LinkControl.LinkControlClient(siteLocal);
    var localEx = await Assert.ThrowsAsync<RpcException>(async () =>
      await localControl.PrepareNodeConfigArtifactAsync(new LinkNodeConfigArtifactRequest()));
    Assert.Equal(StatusCode.Unimplemented, localEx.StatusCode);
  }

  [Fact]
  public void Expired_or_foreign_certificate_is_rejected_by_tls_validation()
  {
    using var pki = new TestLinkPki();
    using var foreignPki = new TestLinkPki();
    using var expired = pki.Issue(
      LinkTestData.MemberIdentity, DateTimeOffset.UtcNow.AddDays(-10), DateTimeOffset.UtcNow.AddDays(-1));
    using var foreign = foreignPki.Issue(LinkTestData.MemberIdentity);
    using var valid = pki.Issue(LinkTestData.MemberIdentity);

    Assert.False(LinkTlsMaterial.Validate(expired, pki.Authority, client: true));
    Assert.False(LinkTlsMaterial.Validate(foreign, pki.Authority, client: true));
    Assert.True(LinkTlsMaterial.Validate(valid, pki.Authority, client: true));
    Assert.False(LinkTlsMaterial.Validate(
      valid, pki.Authority, client: true, expectedSha256: new string('0', 64)));
  }
}
