using Google.Protobuf;
using Grpc.Core;
using Vms.Fs;
using Vms.Link;
using VmsLog;
using VmsSingleton.Link;

namespace VmsSingleton.Tests;

/// <summary>
/// Live transport checks through real daprd sidecars: Site client -> Site daprd -> Site
/// VmsSingleton -> mTLS link -> Node VmsSingleton -> Node daprd -> VmsFs fixture. Every test
/// creates its own processes; the whole class is skipped when daprd is not installed.
/// </summary>
[Collection("link-transport")]
public sealed class LinkDaprLiveTests
{
  private const uint AllowedLimit = LiveLinkData.AllowedLimit;
  private const int ChunkSize = 4096;
  private const int SlowReaderChunkSize = 64 * 1024;
  private const int SlowReaderChunkCount = 192; // 12 MiB, above every sidecar's flow-control buffer
  private const int PauseHeartbeats = 12;
  private const ulong MinimumReplacementSessionNumber = 2;
  private const int SlowReaderPacingInterval = 16;
  private static readonly TimeSpan WaitTimeout = TimeSpan.FromSeconds(10);
  private static readonly TimeSpan Pause = TimeSpan.FromMilliseconds(LiveLinkData.HeartbeatMs * PauseHeartbeats);
  private static readonly TimeSpan SlowReaderPacingDelay = TimeSpan.FromMilliseconds(1);
  private const string GetFsActivityMethod = "GetFsActivity";
  private const string ReadArchiveTsMethod = "ReadArchiveTs";
  private const string GetRecordingByUidMethod = LinkTestData.GetRecordingByUidMethod;
  private const string OnvifServiceKind = "onvif";

  private static async Task<(RpcException Error, int Bytes)> CollectRefusedArchiveAsync(
    FsService.FsServiceClient client, Guid clipUid)
  {
    using var call = client.ReadArchiveTs(ArchiveRequest(clipUid));
    var bytes = 0;
    var error = await Assert.ThrowsAsync<RpcException>(async () =>
    {
      while (await call.ResponseStream.MoveNext(CancellationToken.None).WaitAsync(WaitTimeout))
        bytes += call.ResponseStream.Current.Data.Length;
    });
    return (error, bytes);
  }

  private static async Task<byte[]> CollectArchiveAsync(
    FsService.FsServiceClient client, Guid clipUid)
  {
    using var call = client.ReadArchiveTs(ArchiveRequest(clipUid));
    var bytes = new List<byte>();
    while (await call.ResponseStream.MoveNext(CancellationToken.None).WaitAsync(WaitTimeout))
      bytes.AddRange(call.ResponseStream.Current.Data.ToByteArray());
    return bytes.ToArray();
  }
  private const string CalleeAppIdHeader = "dapr-callee-app-id";
  private const string CallerAppIdHeader = "dapr-caller-app-id";
  private const string AuthorizationHeader = "authorization";

  private static byte[] PatternBytes(int length, int seed) =>
    Enumerable.Range(0, length).Select(i => (byte)((i * 31 + seed) % 251)).ToArray();

  private static LiveRecordedFsCall SingleCall(LiveLinkWorld world, string method) =>
    Assert.Single(world.Fixture.Calls.Where(c => c.Method == method));

  private static ReadArchiveTsRequest ArchiveRequest(Guid clipUid, ulong length = 0) => new()
  {
    ClipUid = clipUid.ToString(),
    Length = length,
  };

  [DaprFact]
  public async Task Get_fs_activity_goes_through_real_daprd_on_both_hops_and_filters_scope()
  {
    await using var world = new LiveLinkWorld();
    await world.StartAsync();
    world.Fixture.GetFsActivityHandler = (_, _) =>
    {
      var response = new GetFsActivityResponse();
      response.Events.Add(new FsFileEvent
      {
        CameraId = LiveLinkData.AllowedCamera,
        ClipUid = LiveLinkData.AllowedClip.ToString(),
      });
      // Denied by the clip axis only: the camera is allowed.
      response.Events.Add(new FsFileEvent
      {
        CameraId = LiveLinkData.AllowedCamera,
        ClipUid = LiveLinkData.OutsideClip.ToString(),
      });
      // Denied by the camera axis only: the clip uid is allowed.
      response.Events.Add(new FsFileEvent
      {
        CameraId = LiveLinkData.DeniedCamera,
        ClipUid = LiveLinkData.AllowedClip.ToString(),
      });
      response.Events.Add(new FsFileEvent
      {
        CameraId = LiveLinkData.DeniedCamera,
        ClipUid = LiveLinkData.DeniedClip.ToString(),
      });
      return Task.FromResult(response);
    };

    var client = world.CreateSiteFsClient();
    var headers = new Metadata
    {
      { AuthorizationHeader, LiveLinkData.UserSecret },
      { LiveLinkData.RequestIdHeader, LiveLinkData.RequestId },
    };
    using var call = client.GetFsActivityAsync(
      new GetFsActivityRequest { Limit = AllowedLimit },
      new CallOptions(headers: headers));
    var response = await call.ResponseAsync.WaitAsync(WaitTimeout);

    var visible = Assert.Single(response.Events);
    Assert.Equal(LiveLinkData.AllowedCamera, visible.CameraId);
    Assert.Equal(LiveLinkData.AllowedClip.ToString(), visible.ClipUid);

    var recorded = Assert.Single(world.Fixture.Calls, c => c.Method == GetFsActivityMethod);
    var request = Assert.IsType<GetFsActivityRequest>(recorded.Request);
    Assert.Equal(AllowedLimit, request.Limit);
    Assert.Equal([LiveLinkData.NodeFsAppToken], recorded.Values(DaprAppToken.HeaderName));
    Assert.False(recorded.Has(AuthorizationHeader));
    Assert.DoesNotContain(recorded.Headers.Values.SelectMany(v => v), v =>
      v.Contains("user-secret", StringComparison.Ordinal) ||
      v.Contains(LiveLinkData.SiteSingletonAppToken, StringComparison.Ordinal) ||
      v.Contains(LiveLinkData.SiteSingletonDaprToken, StringComparison.Ordinal));
    Assert.False(recorded.Has(LinkInvocation.TargetAppIdHeader));
    Assert.False(recorded.Has(LinkInvocation.TargetServerIdHeader));
    Assert.False(recorded.Has(LinkInvocation.SessionHeader));
    Assert.Empty(recorded.Values(DaprInvocation.StreamHeader));
  }

  [DaprFact]
  public async Task Archive_stream_delivers_first_chunk_before_end_through_real_daprd()
  {
    await using var world = new LiveLinkWorld();
    await world.StartAsync();
    var firstBytes = PatternBytes(ChunkSize, 0);
    var secondBytes = PatternBytes(ChunkSize, 1);
    var releaseSecond = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var secondChunkSent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    world.Fixture.ReadArchiveTsHandler = async (_, stream, context) =>
    {
      await stream.WriteAsync(
        new ReadArchiveTsChunk { Data = ByteString.CopyFrom(firstBytes) }, context.CancellationToken);
      await releaseSecond.Task.WaitAsync(context.CancellationToken);
      await stream.WriteAsync(
        new ReadArchiveTsChunk { Data = ByteString.CopyFrom(secondBytes) }, context.CancellationToken);
      secondChunkSent.TrySetResult();
    };

    var client = world.CreateSiteFsClient();
    using var call = client.ReadArchiveTs(ArchiveRequest(LiveLinkData.AllowedClip));
    Assert.True(await call.ResponseStream.MoveNext(CancellationToken.None).WaitAsync(WaitTimeout));
    Assert.Equal(firstBytes, call.ResponseStream.Current.Data.ToByteArray());
    Assert.False(releaseSecond.Task.IsCompleted);
    Assert.False(secondChunkSent.Task.IsCompleted);

    releaseSecond.SetResult();
    Assert.True(await call.ResponseStream.MoveNext(CancellationToken.None).WaitAsync(WaitTimeout));
    Assert.Equal(secondBytes, call.ResponseStream.Current.Data.ToByteArray());
    Assert.False(await call.ResponseStream.MoveNext(CancellationToken.None).WaitAsync(WaitTimeout));
    await secondChunkSent.Task.WaitAsync(WaitTimeout);
    Assert.Equal(StatusCode.OK, call.GetStatus().StatusCode);

    var recorded = Assert.Single(world.Fixture.Calls, c => c.Method == ReadArchiveTsMethod);
    Assert.Equal([LiveLinkData.NodeFsAppToken], recorded.Values(DaprAppToken.HeaderName));
    Assert.Equal(["true"], recorded.Values(DaprInvocation.StreamHeader));
    Assert.False(recorded.Has(AuthorizationHeader));
    Assert.False(recorded.Has(LinkInvocation.TargetAppIdHeader));
    Assert.False(recorded.Has(LinkInvocation.SessionHeader));
    // Both boundaries prove the clip owner from the local index: the Site lookup served by the
    // Node, and the Node's own independent check before the first byte.
    Assert.Equal(2, world.Fixture.Calls.OfMethod(GetRecordingByUidMethod).Count);
  }

  [DaprFact]
  public async Task Wire_metadata_has_one_stream_header_per_dapr_hop_and_plain_sdk_has_none()
  {
    await using var world = new LiveMetadataWorld();
    await world.StartAsync();
    var inspector = world.InspectorState;

    var forwarded = world.CreateForwardedClient();
    using (var call = forwarded.ReadArchiveTs(ArchiveRequest(LiveLinkData.AllowedClip)))
    {
      while (await call.ResponseStream.MoveNext(CancellationToken.None).WaitAsync(WaitTimeout))
      {
      }
    }
    var forwardedCall = Assert.Single(inspector.Calls);
    Assert.Equal(["true"], forwardedCall.Values(DaprInvocation.StreamHeader));
    Assert.Equal([LiveLinkData.FsAppId], forwardedCall.Values(LinkInvocation.TargetAppIdHeader));
    Assert.Equal([LiveLinkData.InspectorAppId], forwardedCall.Values(CalleeAppIdHeader));
    Assert.Equal([LiveLinkData.SiteClientAppId], forwardedCall.Values(CallerAppIdHeader));
    Assert.Equal([LiveLinkData.InspectorAppToken], forwardedCall.Values(DaprAppToken.HeaderName));
    Assert.False(forwardedCall.Has(DaprInvocation.AppIdHeader));

    inspector.Reset();
    var wrapped = world.CreateWrappedClient();
    using (var call = wrapped.ReadArchiveTs(
             ArchiveRequest(LiveLinkData.AllowedClip),
             new CallOptions(headers: new Metadata { { DaprInvocation.StreamHeader, "true" } })))
    {
      while (await call.ResponseStream.MoveNext(CancellationToken.None).WaitAsync(WaitTimeout))
      {
      }
    }
    var duplicateInputCall = Assert.Single(inspector.Calls);
    Assert.Equal(["true"], duplicateInputCall.Values(DaprInvocation.StreamHeader));

    inspector.Reset();
    var plain = world.CreatePlainSdkClient();
    using (var call = plain.ReadArchiveTs(ArchiveRequest(LiveLinkData.AllowedClip)))
    {
      while (await call.ResponseStream.MoveNext(CancellationToken.None).WaitAsync(WaitTimeout))
      {
      }
    }
    var plainCall = Assert.Single(inspector.Calls);
    Assert.Empty(plainCall.Values(DaprInvocation.StreamHeader));

    inspector.Reset();
    wrapped = world.CreateWrappedClient();
    using (var call = wrapped.GetFsActivityAsync(new GetFsActivityRequest { Limit = AllowedLimit }))
      await call.ResponseAsync.WaitAsync(WaitTimeout);
    var unaryCall = Assert.Single(inspector.Calls);
    Assert.Empty(unaryCall.Values(DaprInvocation.StreamHeader));
  }

  [DaprFact]
  public async Task Slow_reader_keeps_backpressure_and_heartbeats_while_streaming_through_real_daprd()
  {
    await using var world = new LiveLinkWorld();
    await world.StartAsync();
    var written = 0;
    var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    world.Fixture.ReadArchiveTsHandler = async (_, stream, context) =>
    {
      started.TrySetResult();
      for (var index = 0; index < SlowReaderChunkCount; index++)
      {
        var bytes = PatternBytes(SlowReaderChunkSize, index);
        await stream.WriteAsync(
          new ReadArchiveTsChunk { Data = ByteString.CopyFrom(bytes) }, context.CancellationToken);
        Interlocked.Increment(ref written);
      }
    };

    var client = world.CreateSiteFsClient();
    var totalBytes = (ulong)(SlowReaderChunkSize * SlowReaderChunkCount);
    using var call = client.ReadArchiveTs(ArchiveRequest(LiveLinkData.AllowedClip, totalBytes));
    var firstMove = call.ResponseStream.MoveNext(CancellationToken.None);
    await started.Task.WaitAsync(WaitTimeout);
    await Task.Delay(Pause);
    Assert.True(Volatile.Read(ref written) < SlowReaderChunkCount,
      $"fixture buffered all {SlowReaderChunkCount} chunks; backpressure did not reach it");

    Assert.True(await firstMove.WaitAsync(WaitTimeout));
    Assert.Equal(PatternBytes(SlowReaderChunkSize, 0), call.ResponseStream.Current.Data.ToByteArray());
    for (var index = 1; index < SlowReaderChunkCount; index++)
    {
      Assert.True(await call.ResponseStream.MoveNext(CancellationToken.None).WaitAsync(WaitTimeout));
      Assert.Equal(PatternBytes(SlowReaderChunkSize, index), call.ResponseStream.Current.Data.ToByteArray());
      if (index % SlowReaderPacingInterval == 0)
        await Task.Delay(SlowReaderPacingDelay);
    }
    Assert.False(await call.ResponseStream.MoveNext(CancellationToken.None).WaitAsync(WaitTimeout));
    Assert.Equal(StatusCode.OK, call.GetStatus().StatusCode);
    Assert.Equal(SlowReaderChunkCount, Volatile.Read(ref written));
    SingleCall(world, ReadArchiveTsMethod);
  }

  [DaprFact]
  public async Task Client_cancellation_reaches_local_pair_and_releases_call_slot()
  {
    await using var world = new LiveLinkWorld();
    await world.StartAsync();
    var canceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    world.Fixture.ReadArchiveTsHandler = async (_, stream, context) =>
    {
      await stream.WriteAsync(
        new ReadArchiveTsChunk { Data = ByteString.CopyFrom(PatternBytes(ChunkSize, 0)) },
        context.CancellationToken);
      try
      {
        await Task.Delay(Timeout.Infinite, context.CancellationToken);
      }
      catch (OperationCanceledException)
      {
        canceled.TrySetResult();
        throw;
      }
    };

    var client = world.CreateSiteFsClient();
    using var cts = new CancellationTokenSource();
    using var call = client.ReadArchiveTs(
      ArchiveRequest(LiveLinkData.AllowedClip), new CallOptions(cancellationToken: cts.Token));
    Assert.True(await call.ResponseStream.MoveNext(cts.Token).WaitAsync(WaitTimeout));
    cts.Cancel();
    var ex = await Record.ExceptionAsync(async () =>
      await call.ResponseStream.MoveNext(cts.Token).WaitAsync(WaitTimeout));
    Assert.True(ex is RpcException or OperationCanceledException, $"unexpected cancellation result: {ex}");
    await canceled.Task.WaitAsync(WaitTimeout);
    SingleCall(world, ReadArchiveTsMethod);

    using var next = client.GetFsActivityAsync(new GetFsActivityRequest { Limit = AllowedLimit });
    await next.ResponseAsync.WaitAsync(WaitTimeout);
  }

  [DaprFact]
  public async Task Deadline_propagates_and_cancels_downstream_through_real_daprd()
  {
    await using var world = new LiveLinkWorld();
    await world.StartAsync();
    var seenDeadline = new TaskCompletionSource<DateTime>(TaskCreationOptions.RunContinuationsAsynchronously);
    var canceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    world.Fixture.GetFsActivityHandler = async (_, context) =>
    {
      seenDeadline.TrySetResult(context.Deadline == DateTime.MaxValue ? DateTime.MaxValue : context.Deadline);
      try
      {
        await Task.Delay(Timeout.Infinite, context.CancellationToken);
      }
      catch (OperationCanceledException)
      {
        canceled.TrySetResult();
        throw;
      }
      return new GetFsActivityResponse();
    };

    var client = world.CreateSiteFsClient();
    var deadline = DateTime.UtcNow.AddMilliseconds(300);
    using var call = client.GetFsActivityAsync(
      new GetFsActivityRequest { Limit = AllowedLimit }, new CallOptions(deadline: deadline));
    var ex = await Assert.ThrowsAsync<RpcException>(async () => await call.ResponseAsync.WaitAsync(WaitTimeout));
    Assert.True(ex.StatusCode is StatusCode.DeadlineExceeded or StatusCode.Cancelled,
      $"unexpected deadline status: {ex.StatusCode} {ex.Status.Detail}");
    var downstreamDeadline = await seenDeadline.Task.WaitAsync(WaitTimeout);
    Assert.True(downstreamDeadline <= deadline.AddMilliseconds(100),
      $"downstream deadline {downstreamDeadline:O} exceeded caller {deadline:O}");
    await canceled.Task.WaitAsync(WaitTimeout);
  }

  [DaprFact]
  public async Task Server_cancellation_after_first_chunk_propagates_to_client()
  {
    await using var world = new LiveLinkWorld();
    await world.StartAsync();
    var firstBytes = PatternBytes(ChunkSize, 0);
    world.Fixture.ReadArchiveTsHandler = async (_, stream, context) =>
    {
      await stream.WriteAsync(
        new ReadArchiveTsChunk { Data = ByteString.CopyFrom(firstBytes) }, context.CancellationToken);
      throw new RpcException(new Status(StatusCode.Cancelled, "downstream cancelled"));
    };

    var client = world.CreateSiteFsClient();
    using var call = client.ReadArchiveTs(ArchiveRequest(LiveLinkData.AllowedClip));
    Assert.True(await call.ResponseStream.MoveNext(CancellationToken.None).WaitAsync(WaitTimeout));
    Assert.Equal(firstBytes, call.ResponseStream.Current.Data.ToByteArray());
    var ex = await Assert.ThrowsAsync<RpcException>(async () =>
      await call.ResponseStream.MoveNext(CancellationToken.None).WaitAsync(WaitTimeout));
    Assert.Equal(StatusCode.Cancelled, ex.StatusCode);
    SingleCall(world, ReadArchiveTsMethod);
  }

  [DaprFact]
  public async Task Error_after_first_chunk_keeps_status_and_only_allowed_trailers()
  {
    await using var world = new LiveLinkWorld();
    await world.StartAsync();
    var firstBytes = PatternBytes(ChunkSize, 0);
    world.Fixture.ReadArchiveTsHandler = async (_, stream, context) =>
    {
      await stream.WriteAsync(
        new ReadArchiveTsChunk { Data = ByteString.CopyFrom(firstBytes) }, context.CancellationToken);
      throw new RpcException(
        new Status(StatusCode.Internal, "downstream failed"),
        new Metadata
        {
          { LiveLinkData.WarningTrailer, LiveLinkData.WarningValue },
          { AuthorizationHeader, "secret-trailer" },
        });
    };

    var client = world.CreateSiteFsClient();
    using var call = client.ReadArchiveTs(ArchiveRequest(LiveLinkData.AllowedClip));
    Assert.True(await call.ResponseStream.MoveNext(CancellationToken.None).WaitAsync(WaitTimeout));
    Assert.Equal(firstBytes, call.ResponseStream.Current.Data.ToByteArray());
    var ex = await Assert.ThrowsAsync<RpcException>(async () =>
      await call.ResponseStream.MoveNext(CancellationToken.None).WaitAsync(WaitTimeout));
    Assert.Equal(StatusCode.Internal, ex.StatusCode);
    Assert.Equal("downstream failed", ex.Status.Detail);
    Assert.Contains(ex.Trailers, e => e.Key == LiveLinkData.WarningTrailer && e.Value == LiveLinkData.WarningValue);
    Assert.DoesNotContain(ex.Trailers, e => e.Key.Equals(AuthorizationHeader, StringComparison.OrdinalIgnoreCase));
    SingleCall(world, ReadArchiveTsMethod);
  }

  [DaprFact]
  public async Task Reverse_link_disconnect_mid_stream_fails_call_and_next_call_recovers()
  {
    await using var world = new LiveLinkWorld();
    await world.StartAsync();
    var canceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    world.Fixture.ReadArchiveTsHandler = async (_, stream, context) =>
    {
      await stream.WriteAsync(
        new ReadArchiveTsChunk { Data = ByteString.CopyFrom(PatternBytes(ChunkSize, 0)) },
        context.CancellationToken);
      started.TrySetResult();
      try
      {
        await Task.Delay(Timeout.Infinite, context.CancellationToken);
      }
      catch (OperationCanceledException)
      {
        canceled.TrySetResult();
        throw;
      }
    };

    var client = world.CreateSiteFsClient();
    using var call = client.ReadArchiveTs(ArchiveRequest(LiveLinkData.AllowedClip));
    Assert.True(await call.ResponseStream.MoveNext(CancellationToken.None).WaitAsync(WaitTimeout));
    await started.Task.WaitAsync(WaitTimeout);

    world.NodeLinkFront.DropConnections();
    var ex = await Record.ExceptionAsync(async () =>
      await call.ResponseStream.MoveNext(CancellationToken.None).WaitAsync(WaitTimeout));
    Assert.NotNull(ex);
    await canceled.Task.WaitAsync(WaitTimeout);
    SingleCall(world, ReadArchiveTsMethod);

    world.Fixture.GetFsActivityHandler = (_, _) => Task.FromResult(new GetFsActivityResponse());
    await world.WaitUntilChainCallSucceedsAsync();
  }

  [DaprFact]
  public async Task Control_link_disconnect_recovers_with_a_new_session()
  {
    await using var world = new LiveLinkWorld();
    await world.StartAsync();
    var client = world.CreateSiteFsClient();
    using (var baseline = client.GetFsActivityAsync(new GetFsActivityRequest { Limit = AllowedLimit }))
      await baseline.ResponseAsync.WaitAsync(WaitTimeout);

    world.SiteLinkFront.PauseAccepting();
    world.SiteLinkFront.DropConnections();
    var deadline = Environment.TickCount64 + 5_000;
    RpcException? offline = null;
    while (Environment.TickCount64 < deadline)
    {
      try
      {
        using var probe = client.GetFsActivityAsync(new GetFsActivityRequest { Limit = AllowedLimit });
        await probe.ResponseAsync.WaitAsync(TimeSpan.FromSeconds(2));
        await Task.Delay(50);
      }
      catch (RpcException ex)
      {
        offline = ex;
        break;
      }
      catch (Exception)
      {
        await Task.Delay(50);
      }
    }
    Assert.NotNull(offline);
    Assert.True(offline!.StatusCode is StatusCode.Unavailable or StatusCode.Aborted or StatusCode.Cancelled,
      $"unexpected offline failure: {offline}");

    world.SiteLinkFront.ResumeAccepting();
    await world.WaitUntilChainCallSucceedsAsync();
  }

  [DaprFact]
  public async Task Second_control_stream_replaces_session_cancels_active_call_and_rejects_old_session()
  {
    await using var world = new LiveLinkWorld();
    await world.StartAsync();
    var canceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    world.Fixture.ReadArchiveTsHandler = async (_, stream, context) =>
    {
      await stream.WriteAsync(
        new ReadArchiveTsChunk { Data = ByteString.CopyFrom(PatternBytes(ChunkSize, 0)) },
        context.CancellationToken);
      started.TrySetResult();
      try
      {
        await Task.Delay(Timeout.Infinite, context.CancellationToken);
      }
      catch (OperationCanceledException)
      {
        canceled.TrySetResult();
        throw;
      }
    };

    var client = world.CreateSiteFsClient();
    using var active = client.ReadArchiveTs(ArchiveRequest(LiveLinkData.AllowedClip));
    Assert.True(await active.ResponseStream.MoveNext(CancellationToken.None).WaitAsync(WaitTimeout));
    await started.Task.WaitAsync(WaitTimeout);

    // Keep the worker from reconnecting while the replacement session is checked.
    world.SiteLinkFront.PauseAccepting();
    using var secondChannel = world.CreateSiteLinkChannelFromNode();
    var control = new LinkControl.LinkControlClient(secondChannel);
    using var second = control.OpenSession();
    await second.RequestStream.WriteAsync(new LinkFrame
    {
      Hello = new SessionHello
      {
        AuthorityId = LiveLinkData.AuthorityId,
        MemberId = LiveLinkData.ServerId,
        MembershipId = LiveLinkData.MembershipId,
        LinkId = LiveLinkData.LinkId,
        ProtocolMin = SiteLinkControlService.ProtocolVersion,
        ProtocolMax = SiteLinkControlService.ProtocolVersion,
        Capabilities = { LinkRoutes.RequiredCapabilities },
        ConnectionNumber = 2,
      },
    });
    Assert.True(await second.ResponseStream.MoveNext(CancellationToken.None).WaitAsync(WaitTimeout));
    Assert.Equal(LinkFrame.BodyOneofCase.Welcome, second.ResponseStream.Current.BodyCase);
    var welcome = second.ResponseStream.Current.Welcome;
    Assert.True(welcome.SessionNumber >= MinimumReplacementSessionNumber,
      $"replacement session number was {welcome.SessionNumber}");
    var replacementSessionId = welcome.SessionId;
    using var heartbeatCts = new CancellationTokenSource();
    var heartbeats = Task.Run(async () =>
    {
      ulong sequence = 0;
      try
      {
        while (!heartbeatCts.IsCancellationRequested)
        {
          await Task.Delay(LiveLinkData.HeartbeatMs, heartbeatCts.Token);
          await second.RequestStream.WriteAsync(new LinkFrame
          {
            Heartbeat = new Heartbeat { Sequence = ++sequence },
          }, heartbeatCts.Token);
        }
      }
      catch (Exception)
      {
      }
    });

    var activeError = await Record.ExceptionAsync(async () =>
      await active.ResponseStream.MoveNext(CancellationToken.None).WaitAsync(WaitTimeout));
    Assert.NotNull(activeError);
    await canceled.Task.WaitAsync(WaitTimeout);
    SingleCall(world, ReadArchiveTsMethod);

    world.Fixture.GetFsActivityHandler = (_, _) => Task.FromResult(new GetFsActivityResponse());
    world.SiteLinkFront.ResumeAccepting();
    await world.WaitUntilChainCallSucceedsAsync();
    var secondClosed = await Record.ExceptionAsync(async () =>
    {
      while (await second.ResponseStream.MoveNext(CancellationToken.None).WaitAsync(WaitTimeout)) { }
    });
    Assert.NotNull(secondClosed);
    heartbeatCts.Cancel();
    await heartbeats;

    using var nodeChannel = world.CreateNodeLinkChannelFromSite();
    var directFs = new FsService.FsServiceClient(nodeChannel);
    var stale = await Assert.ThrowsAsync<RpcException>(async () =>
      await directFs.GetFsActivityAsync(
        new GetFsActivityRequest { Limit = AllowedLimit },
        new CallOptions(headers: new Metadata
        {
          { LinkInvocation.TargetServerIdHeader, LiveLinkData.ServerId },
          { LinkInvocation.SessionHeader, replacementSessionId },
        })));
    Assert.Equal(StatusCode.Aborted, stale.StatusCode);
    Assert.Contains("stale", stale.Status.Detail, StringComparison.OrdinalIgnoreCase);

    var missingSession = await Assert.ThrowsAsync<RpcException>(async () =>
      await directFs.GetFsActivityAsync(
        new GetFsActivityRequest { Limit = AllowedLimit },
        new CallOptions(headers: new Metadata
        {
          { LinkInvocation.TargetServerIdHeader, LiveLinkData.ServerId },
        })));
    Assert.Equal(StatusCode.Aborted, missingSession.StatusCode);
  }

  [DaprFact]
  public async Task Target_substitution_bypass_inactive_membership_and_spoofed_headers_are_rejected()
  {
    await using var world = new LiveLinkWorld();
    await world.StartAsync();

    var client = world.CreateSiteFsClient();
    var spoofed = new Metadata
    {
      { LinkInvocation.TargetServerIdHeader, "other-node" },
      { LinkInvocation.SessionHeader, "other-session" },
    };
    using (var call = client.GetFsActivityAsync(
             new GetFsActivityRequest { Limit = AllowedLimit }, new CallOptions(headers: spoofed)))
      await call.ResponseAsync.WaitAsync(WaitTimeout);
    var recorded = Assert.Single(world.Fixture.Calls);
    Assert.False(recorded.Has(LinkInvocation.TargetServerIdHeader));
    Assert.False(recorded.Has(LinkInvocation.SessionHeader));

    var raw = world.CreateSiteSingletonFsClient();
    var wrongTarget = await Assert.ThrowsAsync<RpcException>(async () =>
      await raw.GetFsActivityAsync(
        new GetFsActivityRequest { Limit = AllowedLimit },
        new CallOptions(headers: new Metadata
        {
          { LinkInvocation.TargetAppIdHeader, LiveLinkData.ConfigAppId },
        })));
    Assert.Equal(StatusCode.NotFound, wrongTarget.StatusCode);
    Assert.Contains("not a linked node service", wrongTarget.Status.Detail, StringComparison.OrdinalIgnoreCase);

    var missingTarget = await Assert.ThrowsAsync<RpcException>(async () =>
      await raw.GetFsActivityAsync(new GetFsActivityRequest { Limit = AllowedLimit }));
    Assert.Equal(StatusCode.InvalidArgument, missingTarget.StatusCode);

    var duplicateTarget = await Assert.ThrowsAsync<RpcException>(async () =>
      await raw.GetFsActivityAsync(
        new GetFsActivityRequest { Limit = AllowedLimit },
        new CallOptions(headers: new Metadata
        {
          { LinkInvocation.TargetAppIdHeader, LiveLinkData.FsAppId },
          { LinkInvocation.TargetAppIdHeader, LiveLinkData.FsAppId },
        })));
    // Dapr joins repeated gRPC metadata values into one comma-separated value, which is still not a
    // linked node service id; the duplicate-header refusal itself is covered in-process.
    Assert.Equal(StatusCode.NotFound, duplicateTarget.StatusCode);
    Assert.Contains("not a linked node service", duplicateTarget.Status.Detail, StringComparison.OrdinalIgnoreCase);

    world.Fixture.Reset();
    var bypass = world.CreateDirectSiteFsClient(LiveLinkData.FsAppId);
    var bypassError = await Record.ExceptionAsync(async () =>
    {
      using var call = bypass.GetFsActivityAsync(new GetFsActivityRequest { Limit = AllowedLimit });
      await call.ResponseAsync.WaitAsync(WaitTimeout);
    });
    Assert.NotNull(bypassError);
    Assert.Empty(world.Fixture.Calls.Where(c => c.Method == GetFsActivityMethod));

    world.WriteMembership(world.BuildDocument(memberActive: false));
    var inactive = await Assert.ThrowsAsync<RpcException>(async () =>
    {
      using var call = client.GetFsActivityAsync(new GetFsActivityRequest { Limit = AllowedLimit });
      await call.ResponseAsync.WaitAsync(WaitTimeout);
    });
    Assert.Equal(StatusCode.PermissionDenied, inactive.StatusCode);
    Assert.Contains("not active", inactive.Status.Detail, StringComparison.OrdinalIgnoreCase);

    world.WriteMembership(world.BuildDocument(memberActive: true));
    // Revocation closed the open session; the exchange resumes only after a new handshake.
    await world.WaitUntilChainCallSucceedsAsync();
    using var restored = client.GetFsActivityAsync(new GetFsActivityRequest { Limit = AllowedLimit });
    await restored.ResponseAsync.WaitAsync(WaitTimeout);
  }

  [DaprFact]
  public async Task Fs_activity_response_above_the_request_limit_is_refused_through_real_daprd()
  {
    await using var world = new LiveLinkWorld();
    await world.StartAsync();
    world.Fixture.GetFsActivityHandler = (_, _) =>
    {
      var response = new GetFsActivityResponse();
      for (var i = 0u; i <= AllowedLimit; i++)
      {
        response.Events.Add(new FsFileEvent
        {
          CameraId = LiveLinkData.AllowedCamera,
          ClipUid = LiveLinkData.AllowedClip.ToString(),
        });
      }
      return Task.FromResult(response);
    };

    var client = world.CreateSiteFsClient();
    using var call = client.GetFsActivityAsync(new GetFsActivityRequest { Limit = AllowedLimit });
    var ex = await Assert.ThrowsAsync<RpcException>(
      async () => await call.ResponseAsync.WaitAsync(WaitTimeout));

    Assert.Equal(StatusCode.ResourceExhausted, ex.StatusCode);
    Assert.Contains("limit", ex.Status.Detail, StringComparison.OrdinalIgnoreCase);
    SingleCall(world, GetFsActivityMethod);
  }

  [DaprFact]
  public async Task Archive_read_refuses_clips_outside_either_scope_axis_before_reading()
  {
    await using var world = new LiveLinkWorld();
    await world.StartAsync();
    var payload = PatternBytes(ChunkSize, 0);
    world.Fixture.ReadArchiveTsHandler = async (_, stream, context) =>
    {
      await stream.WriteAsync(
        new ReadArchiveTsChunk { Data = ByteString.CopyFrom(payload) }, context.CancellationToken);
    };
    var client = world.CreateSiteFsClient();

    // DeniedClip is listed in ClipUids but owned by camera-2, outside CameraIds.
    var (cameraError, cameraBytes) = await CollectRefusedArchiveAsync(client, LiveLinkData.DeniedClip);
    Assert.True(cameraError.StatusCode is StatusCode.PermissionDenied or StatusCode.NotFound,
      $"unexpected denial: {cameraError.StatusCode} {cameraError.Status.Detail}");
    Assert.Equal(0, cameraBytes);
    Assert.Empty(world.Fixture.Calls.OfMethod(ReadArchiveTsMethod));

    // OutsideClip is not in ClipUids at all.
    var (clipError, clipBytes) = await CollectRefusedArchiveAsync(client, LiveLinkData.OutsideClip);
    Assert.Equal(StatusCode.PermissionDenied, clipError.StatusCode);
    Assert.Equal(0, clipBytes);
    Assert.Empty(world.Fixture.Calls.OfMethod(ReadArchiveTsMethod));

    // The allowed clip still streams through both boundaries.
    Assert.Equal(payload, await CollectArchiveAsync(client, LiveLinkData.AllowedClip));
    SingleCall(world, ReadArchiveTsMethod);
  }

  [DaprFact]
  public async Task Target_app_id_under_another_kind_is_refused_before_the_local_pair()
  {
    await using var world = new LiveLinkWorld();
    await world.StartAsync();
    world.WriteMembership(world.BuildDocument(services: new Dictionary<string, string>(StringComparer.Ordinal)
    {
      [LinkRoutes.ServiceKindFs] = LiveLinkData.FsAppId,
      [OnvifServiceKind] = LiveLinkData.OnvifAppId,
    }));

    var raw = world.CreateSiteSingletonFsClient();
    using var call = raw.GetFsActivityAsync(
      new GetFsActivityRequest { Limit = AllowedLimit },
      new CallOptions(headers: new Metadata
      {
        { LinkInvocation.TargetAppIdHeader, LiveLinkData.OnvifAppId },
      }));
    var ex = await Assert.ThrowsAsync<RpcException>(
      async () => await call.ResponseAsync.WaitAsync(WaitTimeout));

    Assert.True(ex.StatusCode is StatusCode.PermissionDenied or StatusCode.NotFound,
      $"unexpected refusal: {ex.StatusCode} {ex.Status.Detail}");
    Assert.Empty(world.Fixture.Calls);
  }
}
