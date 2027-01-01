using Google.Protobuf;
using Grpc.Core;
using Vms.Control;
using Vms.Fs;
using VmsLog;
using VmsSingleton.Link;

namespace VmsSingleton.Tests;

/// <summary>Typed archive reverse-path routes added for 47g §3: owner lookup by UID, clip stat
/// with a Node-resolved path, export metadata and byte ranges, and the media archive frame
/// resolved from a clip UID on the owning Node.</summary>
[Collection("link-transport")]
public sealed class LinkArchiveRouteTests
{
  private const string ClipLookupMethod = "GetRecordingByUid";
  private const string StatArchiveMethod = "StatArchiveTs";
  private const string StatExportMethod = "StatExportFile";
  private const string ReadExportMethod = "ReadExportFile";
  private const string ArchiveFrameMethod = "GetArchiveFrameJpeg";
  private const string AllowedExportPath = "camera-1/export.mp4";
  private const string DeniedExportPath = "camera-2/export.mp4";
  private const string TraversalExportPath = "camera-1/../camera-2/export.mp4";
  private const string NodeArchivePath = "/var/lib/ta_vms/storage/clip.ts";
  private const string AllowedClipUid = LinkTestData.AllowedClip;
  private const string DeniedClipUid = LinkTestData.DeniedClip;
  private const uint ExpectedSize = 4096;
  private static readonly byte[] ExportPayload = [9, 8, 7, 6];
  private static readonly byte[] FrameJpeg = [0xff, 0xd8, 0xff, 0xd9];

  private static Metadata Target(string targetAppId, string? serverId = null)
  {
    var headers = new Metadata { { LinkTestData.TargetHeader, targetAppId } };
    if (serverId is not null)
      headers.Add(LinkInvocation.TargetServerIdHeader, serverId);
    return headers;
  }

  private static FakeFsInvoker SeedArchive(LinkTestWorld world)
  {
    var invoker = world.NodeInvokerFactory.Invoker;
    invoker.StatArchiveTsHandler = (request, _) => Task.FromResult(new StatArchiveTsResponse
    {
      Exists = true,
      SizeBytes = ExpectedSize,
      FilePath = NodeArchivePath,
      ContentType = "video/mp2t",
    });
    invoker.ReadExportFileHandler = (_, _) =>
      new ScriptedArchiveEnumerator(ScriptedArchiveEnumerator.Chunk(ExportPayload));
    invoker.GetArchiveFrameJpegHandler = (request, _) => Task.FromResult(new ArchiveFrameJpegResponse
    {
      Success = request.FilePath == NodeArchivePath && string.IsNullOrEmpty(request.ClipUid),
      Message = request.FilePath == NodeArchivePath ? "ok" : "path was not resolved on the Node",
      MimeType = "image/jpeg",
      Jpeg = ByteString.CopyFrom(FrameJpeg),
    });
    return invoker;
  }

  [Fact]
  public async Task Recording_lookup_by_uid_goes_through_the_link_and_keeps_scope_filtering()
  {
    await using var world = new LinkTestWorld();
    var invoker = SeedArchive(world);
    await world.StartBothAsync();

    using var channel = world.CreateSiteLocalChannel();
    var client = new FsService.FsServiceClient(channel);
    using var call = client.GetRecordingByUidAsync(
      new GetRecordingByUidRequest { ClipUids = { AllowedClipUid } },
      new CallOptions(headers: Target(LinkTestData.FsAppId, LinkTestData.MemberServerId)));
    var response = await call.ResponseAsync;

    var recording = Assert.Single(response.Recordings);
    Assert.Equal(AllowedClipUid, recording.ClipUid);
    Assert.Equal(LinkTestData.AllowedCamera, recording.CameraId);
    Assert.Equal(1, invoker.Calls.Count(c => c.Method == ClipLookupMethod));

    using var forbidden = client.GetRecordingByUidAsync(
      new GetRecordingByUidRequest { ClipUids = { DeniedClipUid } },
      new CallOptions(headers: Target(LinkTestData.FsAppId)));
    var error = await Assert.ThrowsAsync<RpcException>(async () => await forbidden.ResponseAsync);
    Assert.Equal(StatusCode.PermissionDenied, error.StatusCode);
  }

  [Fact]
  public async Task Archive_stat_resolves_owner_and_path_on_the_node_and_n_never_returns_the_path()
  {
    await using var world = new LinkTestWorld();
    var invoker = SeedArchive(world);
    await world.StartBothAsync();

    using var channel = world.CreateSiteLocalChannel();
    var client = new FsService.FsServiceClient(channel);
    using var call = client.StatArchiveTsAsync(
      new StatArchiveTsRequest { ClipUid = AllowedClipUid },
      new CallOptions(headers: Target(LinkTestData.FsAppId, LinkTestData.MemberServerId)));
    var response = await call.ResponseAsync;

    Assert.True(response.Exists);
    Assert.Equal(ExpectedSize, response.SizeBytes);
    Assert.Equal("video/mp2t", response.ContentType);
    Assert.Equal(string.Empty, response.FilePath);
    Assert.Equal(1, invoker.Calls.Count(c => c.Method == ClipLookupMethod));
    Assert.Equal(1, invoker.Calls.Count(c => c.Method == StatArchiveMethod));
  }

  [Fact]
  public async Task Export_read_streams_from_owner_and_refuses_denied_or_traversing_paths()
  {
    await using var world = new LinkTestWorld();
    var invoker = SeedArchive(world);
    await world.StartBothAsync();

    using var channel = world.CreateSiteLocalChannel();
    var client = new FsService.FsServiceClient(channel);
    using var call = client.ReadExportFile(
      new ReadExportFileRequest { RelPath = AllowedExportPath, Length = (ulong)ExportPayload.Length },
      new CallOptions(headers: Target(LinkTestData.FsAppId, LinkTestData.MemberServerId)));
    var bytes = new List<byte>();
    while (await call.ResponseStream.MoveNext(CancellationToken.None))
      bytes.AddRange(call.ResponseStream.Current.Data.ToByteArray());
    Assert.Equal(ExportPayload, bytes.ToArray());
    Assert.Equal(1, invoker.Calls.Count(c => c.Method == ReadExportMethod));

    foreach (var path in new[] { DeniedExportPath, TraversalExportPath })
    {
      using var refused = client.StatExportFileAsync(
        new ExportFileRequest { RelPath = path },
        new CallOptions(headers: Target(LinkTestData.FsAppId)));
      var error = await Assert.ThrowsAsync<RpcException>(async () => await refused.ResponseAsync);
      Assert.True(error.StatusCode is StatusCode.PermissionDenied or StatusCode.InvalidArgument);
    }
    Assert.Equal(0, invoker.Calls.Count(c => c.Method == StatExportMethod));
  }

  [Fact]
  public async Task Archive_frame_passes_clip_uid_and_only_the_node_resolves_and_calls_media()
  {
    await using var world = new LinkTestWorld();
    var invoker = SeedArchive(world);
    await world.StartBothAsync();

    using var channel = world.CreateSiteLocalChannel();
    var client = new CameraControlService.CameraControlServiceClient(channel);
    using var call = client.GetArchiveFrameJpegAsync(
      new ArchiveFrameJpegRequest { ClipUid = AllowedClipUid, OffsetMs = 1234 },
      new CallOptions(headers: Target(
        LinkTestData.MemberServerId, LinkTestData.MemberServerId)));
    var response = await call.ResponseAsync;

    Assert.True(response.Success);
    Assert.Equal(FrameJpeg, response.Jpeg.ToByteArray());
    Assert.Equal(1, invoker.Calls.Count(c => c.Method == ClipLookupMethod));
    Assert.Equal(1, invoker.Calls.Count(c => c.Method == StatArchiveMethod));
    var mediaCall = Assert.Single(invoker.Calls, c => c.Method == ArchiveFrameMethod);
    var mediaRequest = Assert.IsType<ArchiveFrameJpegRequest>(mediaCall.Request);
    Assert.Equal(NodeArchivePath, mediaRequest.FilePath);
    Assert.Equal(string.Empty, mediaRequest.ClipUid);
    Assert.Equal(1234, mediaRequest.OffsetMs);
  }

  [Fact]
  public async Task Archive_frame_refuses_a_site_supplied_path_or_denied_clip_before_any_node_call()
  {
    await using var world = new LinkTestWorld();
    var invoker = SeedArchive(world);
    await world.StartBothAsync();

    using var channel = world.CreateSiteLocalChannel();
    var client = new CameraControlService.CameraControlServiceClient(channel);

    using var withPath = client.GetArchiveFrameJpegAsync(
      new ArchiveFrameJpegRequest { ClipUid = AllowedClipUid, FilePath = NodeArchivePath },
      new CallOptions(headers: Target(
        LinkTestData.MemberServerId, LinkTestData.MemberServerId)));
    var pathError = await Assert.ThrowsAsync<RpcException>(async () => await withPath.ResponseAsync);
    Assert.Equal(StatusCode.PermissionDenied, pathError.StatusCode);

    using var denied = client.GetArchiveFrameJpegAsync(
      new ArchiveFrameJpegRequest { ClipUid = DeniedClipUid },
      new CallOptions(headers: Target(
        LinkTestData.MemberServerId, LinkTestData.MemberServerId)));
    var clipError = await Assert.ThrowsAsync<RpcException>(async () => await denied.ResponseAsync);
    Assert.Equal(StatusCode.PermissionDenied, clipError.StatusCode);

    Assert.Equal(0, invoker.Calls.Count(c => c.Method == ArchiveFrameMethod));
  }
}
