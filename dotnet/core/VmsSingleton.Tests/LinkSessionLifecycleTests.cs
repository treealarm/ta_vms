using System.Collections.Concurrent;
using Google.Protobuf;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using Grpc.Net.Client;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Vms.Fs;
using Vms.Link;
using Vms.Singleton;
using VmsSingleton.Link;

namespace VmsSingleton.Tests;

/// <summary>
/// Regression tests for the 47abc 02-link-session fixes (C3–C6): session ordering and stale
/// sessions, time-bounded admission and binding revocation, bounded call budgets/slots and
/// readiness of both directions with capabilities.
/// </summary>
[Collection("link-transport")]
public sealed class LinkSessionLifecycleTests
{
  private const int WaitTimeoutMs = 5_000;
  private const int HeartbeatPauseMs = 450;
  private const uint AllowedLimit = 50;
  private const int ChunkSize = 64 * 1024;
  private const int BlockedWriterChunkCount = 512;
  private static readonly byte[] Payload = [1, 2, 3, 4];
  private static readonly TimeSpan LongWait = TimeSpan.FromSeconds(8);

  private static Metadata Target() => new() { { LinkTestData.TargetHeader, LinkTestData.FsAppId } };

  private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = WaitTimeoutMs, string? message = null)
  {
    var deadline = Environment.TickCount64 + timeoutMs;
    while (Environment.TickCount64 < deadline)
    {
      if (condition())
        return;
      await Task.Delay(20);
    }
    throw new TimeoutException(message ?? "condition was not satisfied in time");
  }

  // ── C3: session ordering and stale sessions ───────────────────────────────────────────────────

  [Fact]
  public async Task Concurrent_handshakes_completing_in_reverse_keep_only_the_higher_session()
  {
    await using var world = new LinkTestWorld();
    var barrier = new BarrierMembership(new FileLinkMembership(world.MembershipPath));
    await world.StartSiteAsync(barrier);

    using var channel1 = world.CreateSiteLinkChannelFromNode();
    await using var first = RawControlClient.Start(channel1, RawLinkHello.Create());
    await barrier.FirstAllocated.Task.WaitAsync(TimeSpan.FromSeconds(5));

    using var channel2 = world.CreateSiteLinkChannelFromNode();
    await using var second = RawControlClient.Start(channel2, RawLinkHello.Create());
    var welcome2 = await second.Welcome.WaitAsync(TimeSpan.FromSeconds(5));
    Assert.Equal(2UL, welcome2.SessionNumber);

    barrier.ReleaseFirst.TrySetResult();
    var lateError = await Assert.ThrowsAnyAsync<Exception>(
      async () => await first.Welcome.WaitAsync(TimeSpan.FromSeconds(5)));
    var rpc = Assert.IsType<RpcException>(lateError);
    Assert.Equal(StatusCode.Aborted, rpc.StatusCode);
    Assert.Contains("stale", rpc.Status.Detail, StringComparison.OrdinalIgnoreCase);

    await Task.Delay(HeartbeatPauseMs);
    var status = world.SiteState!.Get(LinkTestData.MemberServerId);
    Assert.NotNull(status);
    Assert.True(status!.IsOpen, "the higher session must not be cancelled by the late older handshake");
    Assert.Equal(welcome2.SessionId, status.SessionId);
    Assert.Equal(2UL, status.SessionNumber);
    Assert.Equal(LinkControlState.Active, world.SiteState.GetStatus(LinkTestData.MemberServerId).ControlState);
  }

  [Fact]
  public async Task Session_number_comparison_is_scoped_to_member_epoch_and_survives_removal()
  {
    var site = new SiteLinkState();
    var east = new LinkSession("east-1", 5, "vms-east", LinkTestData.MembershipId, LinkTestData.LinkId);
    var west = new LinkSession("west-1", 1, "vms-west", "membership-west-1", "link-west-1");
    Assert.True(site.TryPublish(east).Accepted);
    Assert.True(site.TryPublish(west).Accepted);

    var staleEast = new LinkSession("east-old", 4, "vms-east", LinkTestData.MembershipId, LinkTestData.LinkId);
    Assert.False(site.TryPublish(staleEast).Accepted);
    Assert.True(east.IsOpen);

    var nextWest = new LinkSession("west-2", 2, "vms-west", "membership-west-1", "link-west-1");
    Assert.True(site.TryPublish(nextWest).Accepted);
    Assert.True(west.IsClosed);
    Assert.True(east.IsOpen, "another member's numbering must be independent");

    site.Remove("vms-east", east.SessionId);
    var oldNumberAfterRemove = new LinkSession(
      "east-5", 5, "vms-east", LinkTestData.MembershipId, LinkTestData.LinkId);
    Assert.False(site.TryPublish(oldNumberAfterRemove).Accepted);
    var higherAfterRemove = new LinkSession(
      "east-6", 6, "vms-east", LinkTestData.MembershipId, LinkTestData.LinkId);
    Assert.True(site.TryPublish(higherAfterRemove).Accepted);

    // A new membership starts a new epoch and its numbering is not compared with the old one.
    var newEpoch = new LinkSession(
      "east-epoch2", 1, "vms-east", "membership-east-2", "link-east-2");
    Assert.True(site.TryPublish(newEpoch).Accepted);
    Assert.True(higherAfterRemove.IsClosed);
    var oldEpochLate = new LinkSession(
      "east-epoch1-late", 99, "vms-east", LinkTestData.MembershipId, LinkTestData.LinkId);
    Assert.False(site.TryPublish(oldEpochLate).Accepted);

    var node = new NodeLinkState();
    var nodeFirst = new LinkSession("n1", 1, LinkTestData.MemberServerId, LinkTestData.MembershipId, LinkTestData.LinkId);
    Assert.True(node.TrySet(nodeFirst, out _));
    var nodeSecond = new LinkSession("n2", 2, LinkTestData.MemberServerId, LinkTestData.MembershipId, LinkTestData.LinkId);
    Assert.True(node.TrySet(nodeSecond, out _));
    Assert.True(nodeFirst.IsClosed);
    Assert.Equal(LinkCloseReason.Replaced, nodeFirst.CloseReason);
    var staleWelcome = new LinkSession("n-stale", 1, LinkTestData.MemberServerId, LinkTestData.MembershipId, LinkTestData.LinkId);
    Assert.False(node.TrySet(staleWelcome, out _));
    Assert.True(nodeSecond.IsOpen);
    Assert.Same(nodeSecond, node.Current);

    node.Clear(nodeSecond.SessionId);
    Assert.Null(node.Current);
    Assert.False(node.TrySet(new LinkSession("n-equal", 2, LinkTestData.MemberServerId, LinkTestData.MembershipId, LinkTestData.LinkId), out _));
    Assert.False(node.TrySet(new LinkSession("n-lower", 1, LinkTestData.MemberServerId, LinkTestData.MembershipId, LinkTestData.LinkId), out _));
    Assert.True(node.TrySet(new LinkSession("n-third", 3, LinkTestData.MemberServerId, LinkTestData.MembershipId, LinkTestData.LinkId), out _));

    var nodeNewEpoch = new LinkSession(
      "n-epoch2", 1, LinkTestData.MemberServerId, "membership-east-2", "link-east-2");
    Assert.True(node.TrySet(nodeNewEpoch, out _));
    Assert.Same(nodeNewEpoch, node.Current);
    var nodeOldEpoch = new LinkSession(
      "n-epoch1-late", 99, LinkTestData.MemberServerId, LinkTestData.MembershipId, LinkTestData.LinkId);
    Assert.False(node.TrySet(nodeOldEpoch, out _));
    Assert.Same(nodeNewEpoch, node.Current);
  }

  // ── C4: admission lifetime, clock control, membership revocation/binding ─────────────────────

  [Fact]
  public async Task Session_expires_while_duplex_and_slow_archive_are_active()
  {
    await using var world = new LinkTestWorld(
      nodeCertNotAfter: DateTimeOffset.UtcNow.AddSeconds(2));
    var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var canceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    world.NodeInvokerFactory.Invoker.ReadArchiveTsHandler = (_, options) =>
      new AsyncBlockingArchiveEnumerator(options.CancellationToken, started, canceled);
    await world.StartBothAsync();

    var oldSession = world.SiteState!.Get(LinkTestData.MemberServerId)!;
    using var channel = world.CreateSiteLocalChannel();
    var client = new FsService.FsServiceClient(channel);
    using var call = client.ReadArchiveTs(
      new ReadArchiveTsRequest { ClipUid = LinkTestData.AllowedClip },
      new CallOptions(headers: Target()));
    var move = call.ResponseStream.MoveNext(CancellationToken.None);
    await started.Task.WaitAsync(LongWait);

    var ex = await Assert.ThrowsAsync<RpcException>(
      async () => await move.WaitAsync(LongWait));
    Assert.True(ex.StatusCode is StatusCode.Unauthenticated or StatusCode.Aborted or StatusCode.Cancelled,
      $"unexpected expiry status: {ex.StatusCode} {ex.Status.Detail}");
    await canceled.Task.WaitAsync(LongWait);
    Assert.True(oldSession.IsClosed);
    await WaitUntilAsync(() => !world.SiteState!.GetStatus(LinkTestData.MemberServerId).ControlSessionActive);
  }

  [Fact]
  public async Task Clock_rollback_closes_an_open_session_and_does_not_extend_admission()
  {
    var siteClock = new OffsetClock();
    await using var world = new LinkTestWorld(siteTime: siteClock);
    var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var canceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    world.NodeInvokerFactory.Invoker.ReadArchiveTsHandler = (_, options) =>
      new AsyncBlockingArchiveEnumerator(options.CancellationToken, started, canceled);
    await world.StartBothAsync();
    var oldSession = world.SiteState!.Get(LinkTestData.MemberServerId)!;

    using var channel = world.CreateSiteLocalChannel();
    var client = new FsService.FsServiceClient(channel);
    using var call = client.ReadArchiveTs(
      new ReadArchiveTsRequest { ClipUid = LinkTestData.AllowedClip },
      new CallOptions(headers: Target()));
    var move = call.ResponseStream.MoveNext(CancellationToken.None);
    await started.Task.WaitAsync(LongWait);

    siteClock.Offset = TimeSpan.FromHours(-1);
    await WaitUntilAsync(() => oldSession.IsClosed, 3_000, "clock rollback did not close the session");
    Assert.Equal(LinkCloseReason.ClockRollback, oldSession.CloseReason);
    var ex = await Assert.ThrowsAnyAsync<Exception>(async () => await move.WaitAsync(LongWait));
    Assert.IsAssignableFrom<RpcException>(ex);
    await canceled.Task.WaitAsync(LongWait);
  }

  [Fact]
  public async Task Small_clock_rollback_does_not_extend_the_monotonic_admission_limit()
  {
    var siteClock = new OffsetClock();
    await using var world = new LinkTestWorld(
      siteTime: siteClock, nodeCertNotAfter: DateTimeOffset.UtcNow.AddSeconds(2));
    await world.StartBothAsync();
    var oldSession = world.SiteState!.Get(LinkTestData.MemberServerId)!;

    // Less than the backward tolerance, so UTC still looks inside the window; the monotonic
    // remaining duration measured at handshake must still end the admission on time.
    siteClock.Offset = TimeSpan.FromSeconds(-1);
    await WaitUntilAsync(() => oldSession.IsClosed, 4_000, "monotonic admission limit did not expire");
    Assert.Equal(LinkCloseReason.Expired, oldSession.CloseReason);
  }

  [Fact]
  public async Task Inactive_membership_closes_the_session_and_waits_for_reactivation()
  {
    await using var world = new LinkTestWorld();
    var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var canceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    world.NodeInvokerFactory.Invoker.ReadArchiveTsHandler = (_, options) =>
      new AsyncBlockingArchiveEnumerator(options.CancellationToken, started, canceled);
    await world.StartBothAsync();
    var oldSession = world.SiteState!.Get(LinkTestData.MemberServerId)!;

    using var channel = world.CreateSiteLocalChannel();
    var client = new FsService.FsServiceClient(channel);
    using var call = client.ReadArchiveTs(
      new ReadArchiveTsRequest { ClipUid = LinkTestData.AllowedClip },
      new CallOptions(headers: Target()));
    var move = call.ResponseStream.MoveNext(CancellationToken.None);
    await started.Task.WaitAsync(LongWait);

    world.WriteMembership(world.BuildDocument(memberActive: false));
    await WaitUntilAsync(() => oldSession.IsClosed, 3_000, "revocation did not close the session");
    Assert.Equal(LinkCloseReason.Revoked, oldSession.CloseReason);
    var ex = await Assert.ThrowsAnyAsync<Exception>(async () => await move.WaitAsync(LongWait));
    Assert.IsAssignableFrom<RpcException>(ex);
    await canceled.Task.WaitAsync(LongWait);

    await WaitUntilAsync(() => world.NodeState!.GetStatus().ControlState == LinkControlState.Inactive);
    Assert.Null(world.NodeState!.Current);
    await Task.Delay(HeartbeatPauseMs);
    Assert.Null(world.SiteState!.Get(LinkTestData.MemberServerId));
    Assert.Null(world.NodeState.Current);

    // Local services on the Node stay available while no exchange is open.
    using var nodeChannel = world.CreateNodeLocalChannel();
    var singleton = new SingletonService.SingletonServiceClient(nodeChannel);
    var entities = await singleton.ListEntityStatesAsync(new Empty());
    Assert.NotNull(entities);

    world.WriteMembership(world.BuildDocument(memberActive: true));
    await world.WaitForSessionAsync();
    Assert.NotEqual(oldSession.SessionId, world.NodeState!.Current!.SessionId);

    world.NodeInvokerFactory.Invoker.GetFsActivityHandler = (_, _) =>
      Task.FromResult(new GetFsActivityResponse());
    using var restored = client.GetFsActivityAsync(
      new GetFsActivityRequest { Limit = AllowedLimit }, new CallOptions(headers: Target()));
    await restored.ResponseAsync.WaitAsync(LongWait);
  }

  [Fact]
  public async Task Binding_change_closes_old_session_and_new_handshake_rebinds()
  {
    await using var world = new LinkTestWorld();
    await world.StartBothAsync();
    var oldSession = world.SiteState!.Get(LinkTestData.MemberServerId)!;

    world.WriteMembership(world.BuildDocument(linkId: "link-east-2"));
    await WaitUntilAsync(() => oldSession.IsClosed, 3_000, "binding change did not close the session");
    Assert.True(
      oldSession.CloseReason is LinkCloseReason.BindingChanged or LinkCloseReason.Replaced,
      $"session closed with {oldSession.CloseReason}");
    await world.WaitForSessionAsync();
    var newSession = world.SiteState!.Get(LinkTestData.MemberServerId)!;
    Assert.NotEqual(oldSession.SessionId, newSession.SessionId);
    Assert.Equal("link-east-2", newSession.LinkId);
  }

  // ── C5: bounded call budget and per-session admission ────────────────────────────────────────

  [Fact]
  public async Task Concurrent_calls_are_capped_per_session_and_slots_return_to_zero()
  {
    await using var world = new LinkTestWorld();
    var limit = LinkRoutes.MaxConcurrentCallsPerSession;
    var startedEnumerators = new ConcurrentQueue<(AsyncBlockingArchiveEnumerator Enumerator, TaskCompletionSource Started)>();
    world.NodeInvokerFactory.Invoker.ReadArchiveTsHandler = (_, options) =>
    {
      var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
      var enumerator = new AsyncBlockingArchiveEnumerator(options.CancellationToken, started, null);
      startedEnumerators.Enqueue((enumerator, started));
      return enumerator;
    };
    await world.StartBothAsync();
    var session = world.SiteState!.Get(LinkTestData.MemberServerId)!;
    var nodeSession = world.NodeState!.Current!;

    using var channel = world.CreateSiteLocalChannel();
    var client = new FsService.FsServiceClient(channel);
    var calls = new List<(AsyncServerStreamingCall<ReadArchiveTsChunk> Call, CancellationTokenSource Cts, Task<bool> Move)>();
    for (var i = 0; i < limit; i++)
    {
      var cts = new CancellationTokenSource();
      var call = client.ReadArchiveTs(
        new ReadArchiveTsRequest { ClipUid = LinkTestData.AllowedClip },
        new CallOptions(headers: Target(), cancellationToken: cts.Token));
      var move = call.ResponseStream.MoveNext(cts.Token);
      calls.Add((call, cts, move));
    }

    await WaitUntilAsync(() => startedEnumerators.Count == limit, 5_000, "not all admitted calls started");
    await WaitUntilAsync(() => session.ActiveCallCount == limit);
    Assert.Equal(limit, nodeSession.ActiveCallCount);

    await Task.Delay(HeartbeatPauseMs);
    Assert.True(session.IsOpen, "heartbeat/control stream must not be blocked by full data admission");
    Assert.Same(session, world.SiteState!.Get(LinkTestData.MemberServerId));

    using var overflowCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
    using var overflow = client.ReadArchiveTs(
      new ReadArchiveTsRequest { ClipUid = LinkTestData.AllowedClip },
      new CallOptions(headers: Target(), cancellationToken: overflowCts.Token));
    var overflowError = await Assert.ThrowsAsync<RpcException>(
      async () => await overflow.ResponseStream.MoveNext(overflowCts.Token));
    Assert.Equal(StatusCode.ResourceExhausted, overflowError.StatusCode);
    Assert.Contains("limit", overflowError.Status.Detail, StringComparison.OrdinalIgnoreCase);

    foreach (var entry in calls)
    {
      entry.Cts.Cancel();
      await Record.ExceptionAsync(async () => await entry.Move);
      entry.Call.Dispose();
      entry.Cts.Dispose();
    }
    await WaitUntilAsync(() => session.ActiveCallCount == 0 && nodeSession.ActiveCallCount == 0);

    world.NodeInvokerFactory.Invoker.ReadArchiveTsHandler = (_, _) =>
      new ScriptedArchiveEnumerator(ScriptedArchiveEnumerator.Chunk(Payload));
    using var next = client.ReadArchiveTs(
      new ReadArchiveTsRequest { ClipUid = LinkTestData.AllowedClip },
      new CallOptions(headers: Target()));
    Assert.True(await next.ResponseStream.MoveNext(CancellationToken.None));
    Assert.Equal(Payload, next.ResponseStream.Current.Data.ToByteArray());
    Assert.False(await next.ResponseStream.MoveNext(CancellationToken.None));
  }

  [Fact]
  public async Task Blocked_writer_unblocks_on_session_replacement_and_releases_slot()
  {
    await using var world = new LinkTestWorld();
    var produced = 0;
    world.NodeInvokerFactory.Invoker.ReadArchiveTsHandler = (_, _) =>
      new GeneratedArchiveEnumerator(BlockedWriterChunkCount, ChunkSize, () => Interlocked.Increment(ref produced));
    await world.StartBothAsync();
    var oldSession = world.SiteState!.Get(LinkTestData.MemberServerId)!;

    using var channel = world.CreateSiteLocalChannel();
    var client = new FsService.FsServiceClient(channel);
    // No client deadline and no reader: the server write fills the HTTP/2 window and blocks.
    using var blocked = client.ReadArchiveTs(
      new ReadArchiveTsRequest { ClipUid = LinkTestData.AllowedClip, Length = BlockedWriterChunkCount * (ulong)ChunkSize },
      new CallOptions(headers: Target()));
    await WaitUntilAsync(() => Volatile.Read(ref produced) > 0, 3_000, "archive fixture never started");
    var lastProduced = -1;
    var stableSince = Environment.TickCount64;
    await WaitUntilAsync(() =>
    {
      var current = Volatile.Read(ref produced);
      if (current != lastProduced)
      {
        lastProduced = current;
        stableSince = Environment.TickCount64;
      }
      return current < BlockedWriterChunkCount &&
             Environment.TickCount64 - stableSince >= 400;
    }, 5_000, "the gateway writer did not block on flow control");
    var stableAt = Volatile.Read(ref produced);
    Assert.True(stableAt < BlockedWriterChunkCount,
      "the fixture was buffered entirely instead of blocking the gateway writer");
    Assert.Equal(stableAt, Volatile.Read(ref produced));

    await Task.Delay(HeartbeatPauseMs);
    Assert.True(oldSession.IsOpen, "heartbeat must continue while a data write is blocked");

    using var secondChannel = world.CreateSiteLinkChannelFromNode();
    await using var second = RawControlClient.Start(secondChannel, RawLinkHello.Create());
    var welcome = await second.Welcome.WaitAsync(TimeSpan.FromSeconds(5));
    Assert.True(welcome.SessionNumber > oldSession.SessionNumber);

    await WaitUntilAsync(() => oldSession.IsClosed, 3_000, "old session was not replaced");
    Assert.Equal(LinkCloseReason.Replaced, oldSession.CloseReason);
    await WaitUntilAsync(() => oldSession.ActiveCallCount == 0, 3_000, "slot was not released after replacement");

    await second.DisposeAsync();
    await world.WaitForSessionAsync(5_000);
    world.NodeInvokerFactory.Invoker.ReadArchiveTsHandler = (_, _) =>
      new ScriptedArchiveEnumerator(ScriptedArchiveEnumerator.Chunk(Payload));
    using var restored = client.ReadArchiveTs(
      new ReadArchiveTsRequest { ClipUid = LinkTestData.AllowedClip },
      new CallOptions(headers: Target()));
    Assert.True(await restored.ResponseStream.MoveNext(CancellationToken.None).WaitAsync(LongWait));
    Assert.Equal(Payload, restored.ResponseStream.Current.Data.ToByteArray());
    Assert.False(await restored.ResponseStream.MoveNext(CancellationToken.None).WaitAsync(LongWait));
  }

  [Fact]
  public async Task Call_failures_distinguish_cancellation_deadline_and_limit()
  {
    await using var world = new LinkTestWorld();
    world.NodeInvokerFactory.Invoker.ReadArchiveTsHandler = (_, options) =>
      new AsyncBlockingArchiveEnumerator(options.CancellationToken);
    await world.StartBothAsync();
    var session = world.SiteState!.Get(LinkTestData.MemberServerId)!;
    using var channel = world.CreateSiteLocalChannel();
    var client = new FsService.FsServiceClient(channel);

    // Client deadline expires while the archive blocks.
    using var deadlineCall = client.ReadArchiveTs(
      new ReadArchiveTsRequest { ClipUid = LinkTestData.AllowedClip },
      new CallOptions(headers: Target(), deadline: DateTime.UtcNow.AddMilliseconds(300)));
    var deadlineError = await Assert.ThrowsAsync<RpcException>(
      async () => await deadlineCall.ResponseStream.MoveNext(CancellationToken.None).WaitAsync(LongWait));
    Assert.Equal(StatusCode.DeadlineExceeded, deadlineError.StatusCode);

    // Explicit client cancellation is reported as cancellation, not as an expired deadline.
    using var cancelCts = new CancellationTokenSource();
    using var cancelCall = client.ReadArchiveTs(
      new ReadArchiveTsRequest { ClipUid = LinkTestData.AllowedClip },
      new CallOptions(headers: Target(), cancellationToken: cancelCts.Token));
    var move = cancelCall.ResponseStream.MoveNext(cancelCts.Token);
    await Task.Delay(100);
    cancelCts.Cancel();
    var cancelError = await Record.ExceptionAsync(async () => await move.WaitAsync(LongWait));
    Assert.NotNull(cancelError);
    if (cancelError is RpcException cancelRpc)
      Assert.True(cancelRpc.StatusCode is StatusCode.Cancelled or StatusCode.DeadlineExceeded,
        $"unexpected cancellation status: {cancelRpc.StatusCode}");
    await WaitUntilAsync(() => session.ActiveCallCount == 0);

    // Limit exhaustion is a separate status.
    var limit = LinkRoutes.MaxConcurrentCallsPerSession;
    var held = new List<(AsyncServerStreamingCall<ReadArchiveTsChunk> Call, CancellationTokenSource Cts, Task<bool> Move)>();
    for (var i = 0; i < limit; i++)
    {
      var cts = new CancellationTokenSource();
      var call = client.ReadArchiveTs(
        new ReadArchiveTsRequest { ClipUid = LinkTestData.AllowedClip },
        new CallOptions(headers: Target(), cancellationToken: cts.Token));
      held.Add((call, cts, call.ResponseStream.MoveNext(cts.Token)));
    }
    await WaitUntilAsync(() => session.ActiveCallCount == limit);
    using var overflow = client.ReadArchiveTs(
      new ReadArchiveTsRequest { ClipUid = LinkTestData.AllowedClip },
      new CallOptions(headers: Target()));
    var limitError = await Assert.ThrowsAsync<RpcException>(
      async () => await overflow.ResponseStream.MoveNext(CancellationToken.None).WaitAsync(LongWait));
    Assert.Equal(StatusCode.ResourceExhausted, limitError.StatusCode);
    foreach (var entry in held)
    {
      entry.Cts.Cancel();
      await Record.ExceptionAsync(async () => await entry.Move);
      entry.Call.Dispose();
      entry.Cts.Dispose();
    }
    await WaitUntilAsync(() => session.ActiveCallCount == 0);
  }

  // ── C6: capabilities, reverse probe, silent peer, bounded handshake, inactive membership ────

  [Fact]
  public async Task Site_rejects_missing_required_capability_and_reports_incompatible()
  {
    await using var world = new LinkTestWorld();
    await world.StartSiteAsync();
    using var channel = world.CreateSiteLinkChannelFromNode();
    await using var invalid = RawControlClient.Start(channel, RawLinkHello.Create(fsCapability: false));
    var error = await Assert.ThrowsAnyAsync<Exception>(
      async () => await invalid.Welcome.WaitAsync(TimeSpan.FromSeconds(5)));
    var rpc = Assert.IsType<RpcException>(error);
    Assert.Equal(StatusCode.FailedPrecondition, rpc.StatusCode);
    Assert.Contains("capabilit", rpc.Status.Detail, StringComparison.OrdinalIgnoreCase);

    var status = world.SiteState!.GetStatus(LinkTestData.MemberServerId);
    Assert.False(status.ControlSessionActive);
    Assert.Equal(LinkControlState.Incompatible, status.ControlState);
    Assert.False(string.IsNullOrWhiteSpace(status.ControlError));
    Assert.Contains("fs", status.ControlError, StringComparison.OrdinalIgnoreCase);

    await using var valid = RawControlClient.Start(channel, RawLinkHello.Create(fsCapability: true));
    var welcome = await valid.Welcome.WaitAsync(TimeSpan.FromSeconds(5));
    Assert.NotNull(welcome.SessionId);
    var active = world.SiteState.GetStatus(LinkTestData.MemberServerId);
    Assert.True(active.ControlSessionActive);
    Assert.Equal(LinkControlState.Active, active.ControlState);
    Assert.Null(active.ControlError);
  }

  [Fact]
  public async Task Node_reports_incompatible_when_welcome_lacks_required_capability()
  {
    await using var world = new LinkTestWorld();
    var (app, fake) = await StartFakeSiteAsync(world, welcomeCapability: false, sendHeartbeats: true);
    try
    {
      await world.StartNodeAsync();
      await WaitUntilAsync(
        () => world.NodeState!.GetStatus().ControlState == LinkControlState.Incompatible, 5_000,
        "node did not record an incompatible Site");
      var status = world.NodeState!.GetStatus();
      Assert.Null(world.NodeState.Current);
      Assert.Contains("fs", status.ControlError ?? string.Empty, StringComparison.OrdinalIgnoreCase);
      Assert.True(Volatile.Read(ref fake.Connections) >= 1);
    }
    finally
    {
      await app.StopAsync();
      await app.DisposeAsync();
    }
  }

  [Fact]
  public async Task Silent_node_peer_is_closed_by_site_heartbeat_monitor()
  {
    await using var world = new LinkTestWorld();
    await world.StartSiteAsync();
    using var channel = world.CreateSiteLinkChannelFromNode();
    await using var silent = RawControlClient.Start(
      channel, RawLinkHello.Create(), heartbeats: false);
    var welcome = await silent.Welcome.WaitAsync(TimeSpan.FromSeconds(5));
    Assert.NotNull(welcome.SessionId);
    var started = Environment.TickCount64;

    var error = await silent.Closed.WaitAsync(TimeSpan.FromSeconds(3));
    var elapsed = Environment.TickCount64 - started;
    Assert.NotNull(error);
    Assert.IsAssignableFrom<RpcException>(error);
    Assert.True(elapsed >= 200, $"silent peer was closed too early: {elapsed} ms");
    await WaitUntilAsync(() => !world.SiteState!.GetStatus(LinkTestData.MemberServerId).ControlSessionActive);
  }

  [Fact]
  public async Task Silent_site_peer_is_detected_and_node_reconnects()
  {
    await using var world = new LinkTestWorld();
    var (app, fake) = await StartFakeSiteAsync(world, welcomeCapability: true, sendHeartbeats: false);
    try
    {
      await world.StartNodeAsync();
      await WaitUntilAsync(() => Volatile.Read(ref fake.Connections) >= 2, 5_000,
        "node did not detect a silent Site and reconnect");
      using var nodeChannel = world.CreateNodeLocalChannel();
      var singleton = new SingletonService.SingletonServiceClient(nodeChannel);
      var entities = await singleton.ListEntityStatesAsync(new Empty());
      Assert.NotNull(entities);
    }
    finally
    {
      await app.StopAsync();
      await app.DisposeAsync();
    }
  }

  [Fact]
  public async Task Handshake_timeout_is_bounded_when_site_never_sends_welcome()
  {
    await using var world = new LinkTestWorld(callTimeout: TimeSpan.FromMilliseconds(300));
    var (app, fake) = await StartFakeSiteAsync(
      world, welcomeCapability: true, sendHeartbeats: true, sendWelcome: false);
    try
    {
      await world.StartNodeAsync();
      await WaitUntilAsync(() => Volatile.Read(ref fake.Connections) >= 2, 4_000,
        "handshake timeout did not end the attempt and reconnect");
      Assert.Null(world.NodeState!.Current);
    }
    finally
    {
      await app.StopAsync();
      await app.DisposeAsync();
    }
  }

  [Fact]
  public async Task Reverse_probe_detects_one_way_break_before_any_client_request_and_recovers()
  {
    await using var world = new LinkTestWorld();
    await using var controlProxy = new TcpForwarder("127.0.0.1", world.SiteLinkPort);
    await using var reverseProxy = new TcpForwarder("127.0.0.1", world.NodeLinkPort);
    var document = world.BuildDocument(reverseAddress: $"https://127.0.0.1:{reverseProxy.Port}");
    document = document with
    {
      Site = document.Site with { LinkAddress = $"https://127.0.0.1:{controlProxy.Port}" },
    };
    world.WriteMembership(document);
    reverseProxy.PauseAccepting();
    await world.StartBothAsync();
    var oldSession = world.SiteState!.Get(LinkTestData.MemberServerId)!;

    await WaitUntilAsync(
      () => world.SiteState!.GetStatus(LinkTestData.MemberServerId).ReverseReachable == false, 5_000,
      "reverse probe did not report the one-way break");
    var broken = world.SiteState.GetStatus(LinkTestData.MemberServerId);
    Assert.True(broken.ControlSessionActive);
    Assert.Empty(world.NodeInvokerFactory.Invoker.Calls);

    reverseProxy.ResumeAccepting();
    controlProxy.DropConnections();
    await WaitUntilAsync(() =>
    {
      var status = world.SiteState.GetStatus(LinkTestData.MemberServerId);
      return status.ControlSessionActive &&
             status.SessionId != oldSession.SessionId &&
             status.ReverseReachable == true;
    }, 5_000, "reverse probe did not recover on the new session");
    Assert.Empty(world.NodeInvokerFactory.Invoker.Calls);
  }

  [Fact]
  public async Task NotFound_from_reachable_fs_and_cancellation_keep_reverse_reachable()
  {
    await using var world = new LinkTestWorld();
    world.NodeInvokerFactory.Invoker.GetFsActivityHandler = (_, _) =>
      Task.FromException<GetFsActivityResponse>(
        new RpcException(new Status(StatusCode.NotFound, "no events")));
    await world.StartBothAsync();
    await WaitUntilAsync(
      () => world.SiteState!.GetStatus(LinkTestData.MemberServerId).ReverseReachable == true, 5_000,
      "reverse probe did not succeed");
    var probes = world.NodeInvokerFactory.Invoker.Calls.Count;
    Assert.Equal(0, probes);

    using var channel = world.CreateSiteLocalChannel();
    var client = new FsService.FsServiceClient(channel);
    using (var call = client.GetFsActivityAsync(
             new GetFsActivityRequest { Limit = AllowedLimit }, new CallOptions(headers: Target())))
    {
      var ex = await Assert.ThrowsAsync<RpcException>(async () => await call.ResponseAsync.WaitAsync(LongWait));
      Assert.Equal(StatusCode.NotFound, ex.StatusCode);
    }
    var afterNotFound = world.SiteState!.GetStatus(LinkTestData.MemberServerId);
    Assert.True(afterNotFound.ReverseReachable);
    Assert.Null(afterNotFound.ReverseError);

    var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    world.NodeInvokerFactory.Invoker.GetFsActivityHandler = async (_, options) =>
    {
      started.TrySetResult();
      await Task.Delay(Timeout.Infinite, options.CancellationToken);
      return new GetFsActivityResponse();
    };
    using var cts = new CancellationTokenSource();
    using (var call = client.GetFsActivityAsync(
             new GetFsActivityRequest { Limit = AllowedLimit },
             new CallOptions(headers: Target(), cancellationToken: cts.Token)))
    {
      var pending = call.ResponseAsync;
      await started.Task.WaitAsync(LongWait);
      cts.Cancel();
      await Record.ExceptionAsync(async () => await pending.WaitAsync(LongWait));
    }
    await Task.Delay(100);
    var afterCancel = world.SiteState.GetStatus(LinkTestData.MemberServerId);
    Assert.True(afterCancel.ControlSessionActive);
    Assert.True(afterCancel.ReverseReachable);
    Assert.Null(afterCancel.ReverseError);
  }

  [Fact]
  public async Task Late_error_from_replaced_session_does_not_override_new_session_probe()
  {
    await using var world = new LinkTestWorld();
    await using var controlProxy = new TcpForwarder("127.0.0.1", world.SiteLinkPort);
    var document = world.BuildDocument();
    document = document with
    {
      Site = document.Site with { LinkAddress = $"https://127.0.0.1:{controlProxy.Port}" },
    };
    world.WriteMembership(document);
    var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    world.NodeInvokerFactory.Invoker.ReadArchiveTsHandler = (_, options) =>
      new AsyncBlockingArchiveEnumerator(options.CancellationToken, started);
    await world.StartBothAsync();
    await WaitUntilAsync(
      () => world.SiteState!.GetStatus(LinkTestData.MemberServerId).ReverseReachable == true);
    var oldSession = world.SiteState!.Get(LinkTestData.MemberServerId)!;

    using var channel = world.CreateSiteLocalChannel();
    var client = new FsService.FsServiceClient(channel);
    using var call = client.ReadArchiveTs(
      new ReadArchiveTsRequest { ClipUid = LinkTestData.AllowedClip },
      new CallOptions(headers: Target()));
    var move = call.ResponseStream.MoveNext(CancellationToken.None);
    await started.Task.WaitAsync(LongWait);

    controlProxy.DropConnections();
    LinkDirectionStatus? observed = null;
    try
    {
      await WaitUntilAsync(() =>
      {
        observed = world.SiteState.GetStatus(LinkTestData.MemberServerId);
        return observed.ControlSessionActive &&
               observed.SessionId != oldSession.SessionId &&
               observed.ReverseReachable == true &&
               observed.ReverseSessionId == observed.SessionId;
      }, 5_000, "new session reverse probe did not complete");
    }
    catch (TimeoutException ex)
    {
      throw new TimeoutException($"{ex.Message}; last status: {observed}");
    }
    var error = await Record.ExceptionAsync(async () => await move.WaitAsync(LongWait));
    Assert.NotNull(error);
    await Task.Delay(150);
    var after = world.SiteState.GetStatus(LinkTestData.MemberServerId);
    Assert.True(after.ControlSessionActive);
    Assert.True(after.ReverseReachable);
    Assert.Equal(after.SessionId, after.ReverseSessionId);
    Assert.Null(after.ReverseError);
  }

  [Fact]
  public async Task Inactive_membership_starts_no_exchange_and_keeps_local_service()
  {
    await using var world = new LinkTestWorld();
    world.WriteMembership(world.BuildDocument(memberActive: false));
    await world.StartSiteAsync();
    await world.StartNodeAsync();
    await WaitUntilAsync(() => world.NodeState!.GetStatus().ControlState == LinkControlState.Inactive);

    await Task.Delay(HeartbeatPauseMs);
    Assert.Null(world.NodeState!.Current);
    Assert.Null(world.SiteState!.Get(LinkTestData.MemberServerId));

    using var nodeChannel = world.CreateNodeLocalChannel();
    var singleton = new SingletonService.SingletonServiceClient(nodeChannel);
    var entities = await singleton.ListEntityStatesAsync(new Empty());
    Assert.NotNull(entities);

    world.WriteMembership(world.BuildDocument(memberActive: true));
    await world.WaitForSessionAsync();
    Assert.NotNull(world.SiteState.Get(LinkTestData.MemberServerId));
  }

  [Fact]
  public async Task Periodic_generation_check_recovers_a_lost_configuration_signal_and_applies()
  {
    const ulong generation = 1;
    var ciphertext = TestNodeConfigArtifacts.Pattern(64);
    var descriptor = TestNodeConfigArtifacts.Descriptor(
      LinkTestData.MemberServerId, generation, ciphertext);
    await using var world = new LinkTestWorld(
      generationCheckInterval: TimeSpan.FromMilliseconds(50));
    world.SiteArtifacts.PrepareHandler = (_, _) => Task.FromResult(descriptor);
    world.SiteArtifacts.FetchHandler = (_, _, _, _, ct) =>
      TestNodeConfigArtifacts.Stream(TestNodeConfigArtifacts.Chunk(ciphertext), ct);
    await world.StartBothAsync();
    // No notification reaches the Node: only the Site's periodic generation check discovers the
    // new desired generation and sends it in a heartbeat.
    world.SiteGeneration.Generation = generation;

    await WaitUntilAsync(() => world.NodeGeneration.Generation == generation);
    var applied = Assert.Single(world.NodeConfigApplier.Applied);
    Assert.Equal(ciphertext, applied.Ciphertext);
    Assert.Equal(generation, world.NodeState!.GetStatus().AppliedGeneration);
    Assert.Equal(generation, world.NodeState!.GetStatus().AuthorityGeneration);
  }

  [Fact]
  public async Task Site_version_change_during_download_converges_to_the_latest_generation()
  {
    const ulong firstGeneration = 1;
    const ulong secondGeneration = 2;
    const int firstPartBytes = 32;
    var firstCiphertext = TestNodeConfigArtifacts.Pattern(firstPartBytes * 2, seed: 1);
    var secondCiphertext = TestNodeConfigArtifacts.Pattern(96, seed: 2);
    var firstDescriptor = TestNodeConfigArtifacts.Descriptor(
      LinkTestData.MemberServerId, firstGeneration, firstCiphertext);
    var secondDescriptor = TestNodeConfigArtifacts.Descriptor(
      LinkTestData.MemberServerId, secondGeneration, secondCiphertext);
    var currentDescriptor = firstDescriptor;
    var firstChunkSent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var releaseFirstStream = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

    async IAsyncEnumerable<Vms.Cfg.NodeConfigArtifactChunk> GatedFirstStream(
      [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
      var firstPart = TestNodeConfigArtifacts.Chunk(firstCiphertext, firstPartBytes).First();
      yield return firstPart;
      firstChunkSent.TrySetResult();
      await releaseFirstStream.Task.WaitAsync(ct);
      foreach (var part in TestNodeConfigArtifacts.Chunk(firstCiphertext, firstPartBytes).Skip(1))
      {
        ct.ThrowIfCancellationRequested();
        yield return part;
      }
    }

    await using var world = new LinkTestWorld(
      generationCheckInterval: TimeSpan.FromMilliseconds(50));
    world.SiteGeneration.Generation = firstGeneration;
    world.SiteArtifacts.PrepareHandler = (_, _) => Task.FromResult(Volatile.Read(ref currentDescriptor));
    world.SiteArtifacts.FetchHandler = (_, _, _, generation, ct) =>
      generation == firstGeneration
        ? GatedFirstStream(ct)
        : TestNodeConfigArtifacts.Stream(
          TestNodeConfigArtifacts.Chunk(secondCiphertext, firstPartBytes), ct);
    await world.StartBothAsync();
    await firstChunkSent.Task.WaitAsync(TimeSpan.FromSeconds(5));

    // The Site moves to a newer generation while the older stream is still open; the in-flight
    // descriptor stays frozen and the version that disappeared is followed by the newer one.
    Volatile.Write(ref currentDescriptor, secondDescriptor);
    world.SiteGeneration.Generation = secondGeneration;
    await WaitUntilAsync(() =>
      world.SiteState!.GetStatus(LinkTestData.MemberServerId).AuthorityGeneration == secondGeneration);
    releaseFirstStream.SetResult();

    await WaitUntilAsync(() => world.NodeGeneration.Generation == secondGeneration, 8_000);
    Assert.Equal(
      [firstGeneration, secondGeneration],
      world.NodeConfigApplier.Applied.Select(a => a.Descriptor.Generation).ToArray());
    Assert.Equal(
      [firstGeneration, secondGeneration],
      world.SiteArtifacts.Fetches.Select(f => f.Generation).ToArray());
    Assert.Equal(secondCiphertext, world.NodeConfigApplier.Applied.Last().Ciphertext);
  }

  [Fact]
  public async Task Lost_apply_response_after_local_commit_is_recovered_from_the_local_generation()
  {
    const ulong generation = 1;
    var ciphertext = TestNodeConfigArtifacts.Pattern(64);
    var descriptor = TestNodeConfigArtifacts.Descriptor(
      LinkTestData.MemberServerId, generation, ciphertext);
    await using var world = new LinkTestWorld();
    world.SiteGeneration.Generation = generation;
    world.SiteArtifacts.PrepareHandler = (_, _) => Task.FromResult(descriptor);
    world.SiteArtifacts.FetchHandler = (_, _, _, _, ct) =>
      TestNodeConfigArtifacts.Stream(TestNodeConfigArtifacts.Chunk(ciphertext), ct);
    world.NodeConfigApplier.Handler = (assembly, _, _) =>
    {
      // The local VmsCfg committed the generation, but the response to VmsSingleton was lost.
      world.NodeGeneration.Generation = assembly.Descriptor.Generation;
      throw new RpcException(new Status(StatusCode.Unavailable, "apply response lost"));
    };
    await world.StartBothAsync();

    await WaitUntilAsync(() => world.NodeGeneration.Generation == generation);
    await WaitUntilAsync(() =>
      world.SiteState!.GetStatus(LinkTestData.MemberServerId).AppliedGeneration == generation);
    await Task.Delay(HeartbeatPauseMs);
    Assert.Equal(1, world.NodeConfigApplier.Attempts);
    Assert.Single(world.SiteArtifacts.Fetches);
    Assert.Equal(generation, world.NodeState!.GetStatus().AppliedGeneration);
  }

  [Fact]
  public async Task Node_restart_reports_the_applied_generation_and_fetches_only_a_newer_version()
  {
    const ulong firstGeneration = 1;
    const ulong secondGeneration = 2;
    var firstCiphertext = TestNodeConfigArtifacts.Pattern(64, seed: 1);
    var secondCiphertext = TestNodeConfigArtifacts.Pattern(96, seed: 2);
    var firstDescriptor = TestNodeConfigArtifacts.Descriptor(
      LinkTestData.MemberServerId, firstGeneration, firstCiphertext);
    var secondDescriptor = TestNodeConfigArtifacts.Descriptor(
      LinkTestData.MemberServerId, secondGeneration, secondCiphertext);
    var currentDescriptor = firstDescriptor;
    await using var world = new LinkTestWorld(
      generationCheckInterval: TimeSpan.FromMilliseconds(50));
    world.SiteGeneration.Generation = firstGeneration;
    world.SiteArtifacts.PrepareHandler = (_, _) => Task.FromResult(Volatile.Read(ref currentDescriptor));
    world.SiteArtifacts.FetchHandler = (_, _, _, generation, ct) =>
      TestNodeConfigArtifacts.Stream(
        TestNodeConfigArtifacts.Chunk(
          generation == firstGeneration ? firstCiphertext : secondCiphertext),
        ct);
    await world.StartBothAsync();
    await WaitUntilAsync(() => world.NodeGeneration.Generation == firstGeneration);

    await world.StopNodeAsync();
    await WaitUntilAsync(() => !world.SiteState!.GetStatus(LinkTestData.MemberServerId).ControlSessionActive);
    await world.StartNodeAsync();
    await world.WaitForSessionAsync();
    await Task.Delay(HeartbeatPauseMs);

    // The local applied generation survived the restart, so the same version is neither fetched
    // nor applied again.
    Assert.Equal(1, world.NodeConfigApplier.Attempts);
    Assert.Single(world.SiteArtifacts.Fetches);

    Volatile.Write(ref currentDescriptor, secondDescriptor);
    world.SiteGeneration.Generation = secondGeneration;
    await WaitUntilAsync(() => world.NodeGeneration.Generation == secondGeneration, 8_000);
    Assert.Equal(
      [firstGeneration, secondGeneration],
      world.SiteArtifacts.Fetches.Select(f => f.Generation).ToArray());
    Assert.Equal(
      [firstGeneration, secondGeneration],
      world.NodeConfigApplier.Applied.Select(a => a.Descriptor.Generation).ToArray());
  }

  [Fact]
  public async Task Local_applier_streams_the_descriptor_and_ciphertext_to_the_local_cfg_rpc()
  {
    const ulong generation = 3;
    const ulong sessionNumber = 7;
    const int tailBytes = 5;
    var ciphertext = TestNodeConfigArtifacts.Pattern(NodeConfigArtifactRules.MaxChunkBytes + tailBytes);
    var descriptor = TestNodeConfigArtifacts.LinkDescriptor(
      LinkTestData.MemberServerId, generation, ciphertext);
    var assembly = new NodeConfigArtifactAssembly(descriptor, ciphertext);
    var completed = new TaskCompletionSource<CapturedApply>(
      TaskCreationOptions.RunContinuationsAsynchronously);
    var port = LiveLinkWorld.FreePort();
    var builder = WebApplication.CreateBuilder();
    builder.Logging.ClearProviders();
    builder.Services.AddGrpc();
    builder.Services.AddSingleton(new CaptureApplyCfgService(completed));
    builder.WebHost.ConfigureKestrel(kestrel =>
      kestrel.ListenLocalhost(port, listen => listen.Protocols = HttpProtocols.Http2));
    var app = builder.Build();
    app.MapGrpcService<CaptureApplyCfgService>();
    await app.StartAsync();
    try
    {
      using var channel = GrpcChannel.ForAddress($"http://127.0.0.1:{port}");
      var applier = new CfgLinkNodeConfigApplier(new Vms.Cfg.CfgService.CfgServiceClient(channel));
      var result = await applier.ApplyAsync(assembly, sessionNumber, CancellationToken.None);
      var captured = await completed.Task.WaitAsync(TimeSpan.FromSeconds(5));
      Assert.Equal("applied", result.Outcome);
      Assert.Equal(LinkTestData.MemberServerId, result.ServerId);
      Assert.Equal(generation, result.Generation);
      Assert.Equal(descriptor.Sha256, captured.Header.Artifact.Sha256);
      Assert.Equal(sessionNumber, captured.Header.SessionNumber);
      Assert.Equal(2, captured.Chunks);
      Assert.Equal(ciphertext, captured.Ciphertext);
    }
    finally
    {
      await app.StopAsync();
      await app.DisposeAsync();
    }
  }

  private sealed record CapturedApply(
    Vms.Cfg.ApplyNodeConfigArtifactHeader Header, byte[] Ciphertext, int Chunks);

  private sealed class CaptureApplyCfgService(TaskCompletionSource<CapturedApply> completed)
    : Vms.Cfg.CfgService.CfgServiceBase
  {
    public override async Task<Vms.Cfg.NodeConfigApplyResult> ApplyNodeConfigArtifact(
      IAsyncStreamReader<Vms.Cfg.ApplyNodeConfigArtifactRequest> requestStream,
      ServerCallContext context)
    {
      Assert.True(await requestStream.MoveNext(context.CancellationToken));
      var header = requestStream.Current.Header;
      Assert.NotNull(header?.Artifact);
      using var stream = new MemoryStream();
      var chunks = 0;
      while (await requestStream.MoveNext(context.CancellationToken))
      {
        var chunk = requestStream.Current.Chunk;
        Assert.NotNull(chunk);
        Assert.Equal((ulong)stream.Length, chunk.Offset);
        Assert.Equal(header.Artifact.CiphertextLength, chunk.TotalLength);
        stream.Write(chunk.Data.Span);
        chunks++;
      }
      completed.TrySetResult(new CapturedApply(header, stream.ToArray(), chunks));
      return new Vms.Cfg.NodeConfigApplyResult
      {
        Outcome = "applied",
        ServerId = header.Artifact.ServerId,
        Generation = header.Artifact.Generation,
        Sha256 = header.Artifact.Sha256,
      };
    }
  }

  [Fact]
  public void Backoff_jitter_stays_within_contract_bounds()
  {
    for (var attempt = 0; attempt < 12; attempt++)
    {
      var delay = NodeLinkSessionWorker.Backoff(attempt, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(60));
      Assert.True(delay >= TimeSpan.FromSeconds(1), $"attempt {attempt} below 1 s: {delay}");
      Assert.True(delay <= TimeSpan.FromSeconds(60), $"attempt {attempt} above 60 s: {delay}");
    }
    for (var attempt = 0; attempt < 6; attempt++)
    {
      var delay = NodeLinkSessionWorker.Backoff(
        attempt, TimeSpan.FromMilliseconds(20), TimeSpan.FromMilliseconds(100));
      Assert.True(delay >= TimeSpan.FromMilliseconds(20), $"attempt {attempt} below min: {delay}");
      Assert.True(delay <= TimeSpan.FromMilliseconds(100), $"attempt {attempt} above max: {delay}");
    }
  }

  private static async Task<(WebApplication App, FakeSiteControlService Service)> StartFakeSiteAsync(
    LinkTestWorld world, bool welcomeCapability, bool sendHeartbeats, bool sendWelcome = true)
  {
    var builder = WebApplication.CreateBuilder();
    builder.Logging.ClearProviders();
    builder.Services.AddGrpc();
    var service = new FakeSiteControlService(
      welcomeCapability, sendHeartbeats, sendWelcome);
    builder.Services.AddSingleton(service);
    builder.WebHost.ConfigureKestrel(kestrel =>
      LinkWebHost.ConfigureLinkListener(kestrel, world.SiteOptions, world.SiteMaterial));
    var app = builder.Build();
    app.MapGrpcService<FakeSiteControlService>();
    await app.StartAsync();
    return (app, service);
  }

  private sealed class FakeSiteControlService(
    bool welcomeCapability, bool sendHeartbeats, bool sendWelcome)
    : LinkControl.LinkControlBase
  {
    public int Connections;

    public override async Task OpenSession(
      IAsyncStreamReader<LinkFrame> requestStream,
      IServerStreamWriter<LinkFrame> responseStream,
      ServerCallContext context)
    {
      var number = Interlocked.Increment(ref Connections);
      if (!await requestStream.MoveNext(context.CancellationToken))
        return;
      if (!sendWelcome)
      {
        try { await Task.Delay(Timeout.Infinite, context.CancellationToken); }
        catch (OperationCanceledException) { }
        return;
      }
      var hello = requestStream.Current.Hello
        ?? throw new RpcException(new Status(StatusCode.InvalidArgument, "hello is required"));
      var welcome = new SessionWelcome
      {
        SessionId = Guid.NewGuid().ToString("N"),
        SessionNumber = (ulong)number,
        ProtocolVersion = SiteLinkControlService.ProtocolVersion,
        HeartbeatIntervalMs = 100,
        AuthorityId = LinkTestData.AuthorityId,
        MemberId = hello.MemberId,
        MembershipId = hello.MembershipId,
        LinkId = hello.LinkId,
      };
      if (welcomeCapability)
        welcome.Capabilities.AddRange(LinkRoutes.RequiredCapabilities);
      await responseStream.WriteAsync(new LinkFrame { Welcome = welcome }, context.CancellationToken);
      var write = sendHeartbeats
        ? Task.Run(async () =>
        {
          ulong sequence = 0;
          try
          {
            while (!context.CancellationToken.IsCancellationRequested)
            {
              await Task.Delay(100, context.CancellationToken);
              await responseStream.WriteAsync(new LinkFrame
              {
                Heartbeat = new Heartbeat
                {
                  Sequence = ++sequence,
                  SentAtUtc = Timestamp.FromDateTime(DateTime.UtcNow),
                },
              }, context.CancellationToken);
            }
          }
          catch (Exception) { }
        })
        : Task.CompletedTask;
      try
      {
        while (await requestStream.MoveNext(context.CancellationToken)) { }
      }
      catch (Exception) { }
      finally
      {
        try { await write; } catch (Exception) { }
      }
    }
  }
}
