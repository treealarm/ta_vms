using Google.Protobuf;
using Grpc.Core;
using Microsoft.Extensions.Logging.Abstractions;
using Vms.Cfg;
using Vms.Fs;
using VmsLog;

namespace web_srv.Tests;

public sealed class ArchiveTsStreamerTests
{
  private const string ServerId = "node-a";
  private const string FsId = "vmsfs-a";
  private const string ClipUid = "11111111-1111-1111-1111-111111111111";
  private const string CameraId = "camera-1";
  private const string ContentType = "video/mp4";
  private static readonly byte[] Payload = [1, 2, 3, 4, 5];

  private sealed class ScriptedFsInvoker : CallInvoker
  {
    public Func<GetRecordingByUidRequest, Task<GetRecordingByUidResponse>> Lookup { get; set; } =
      request =>
      {
        var response = new GetRecordingByUidResponse();
        response.Recordings.Add(new Recording { ClipUid = ClipUid, CameraId = CameraId });
        return Task.FromResult(response);
      };
    public Func<StatArchiveTsRequest, Task<StatArchiveTsResponse>> Stat { get; set; } =
      _ => Task.FromResult(new StatArchiveTsResponse
      {
        Exists = true,
        SizeBytes = (ulong)Payload.Length,
        ContentType = ContentType,
        FilePath = string.Empty,
      });
    public Func<ReadArchiveTsRequest, IAsyncEnumerator<ReadArchiveTsChunk>> Read { get; set; } =
      _ => new ChunkEnumerator([Payload]);

    public override AsyncUnaryCall<TResponse> AsyncUnaryCall<TRequest, TResponse>(
      Method<TRequest, TResponse> method, string? host, CallOptions options, TRequest request)
    {
      Task<object> task = method.Name switch
      {
        "GetRecordingByUid" => Lookup((GetRecordingByUidRequest)(object)request!)
          .ContinueWith(t => (object)t.GetAwaiter().GetResult()),
        "StatArchiveTs" => Stat((StatArchiveTsRequest)(object)request!)
          .ContinueWith(t => (object)t.GetAwaiter().GetResult()),
        _ => Task.FromException<object>(new RpcException(
          new Status(StatusCode.Unimplemented, method.Name))),
      };
      async Task<TResponse> Await() => (TResponse)(await task);
      return new AsyncUnaryCall<TResponse>(
        Await(),
        Task.FromResult(new Metadata()),
        () => task.IsFaulted ? new Status(StatusCode.Unavailable, task.Exception!.InnerException!.Message)
                         : Status.DefaultSuccess,
        () => new Metadata(),
        () => { });
    }

    public override TResponse BlockingUnaryCall<TRequest, TResponse>(
      Method<TRequest, TResponse> method, string? host, CallOptions options, TRequest request) =>
      throw new NotSupportedException();

    public override AsyncServerStreamingCall<TResponse> AsyncServerStreamingCall<TRequest, TResponse>(
      Method<TRequest, TResponse> method, string? host, CallOptions options, TRequest request)
    {
      if (method.Name != "ReadArchiveTs")
        throw new NotSupportedException(method.Name);
      var enumerator = Read((ReadArchiveTsRequest)(object)request!);
      return new AsyncServerStreamingCall<TResponse>(
        new CastReader<TResponse>(enumerator),
        Task.FromResult(new Metadata()),
        () => Status.DefaultSuccess,
        () => new Metadata(),
        () => { });
    }

    public override AsyncClientStreamingCall<TRequest, TResponse> AsyncClientStreamingCall<TRequest, TResponse>(
      Method<TRequest, TResponse> method, string? host, CallOptions options) =>
      throw new NotSupportedException();

    public override AsyncDuplexStreamingCall<TRequest, TResponse> AsyncDuplexStreamingCall<TRequest, TResponse>(
      Method<TRequest, TResponse> method, string? host, CallOptions options) =>
      throw new NotSupportedException();
  }

  private sealed class CastReader<T>(IAsyncEnumerator<ReadArchiveTsChunk> chunks) : IAsyncStreamReader<T>
  {
    public T Current => (T)(object)chunks.Current;

    public Task<bool> MoveNext(CancellationToken cancellationToken) =>
      chunks.MoveNextAsync().AsTask();
  }

  private sealed class ChunkEnumerator : IAsyncEnumerator<ReadArchiveTsChunk>
  {
    private readonly Queue<ReadArchiveTsChunk> _chunks;
    public ChunkEnumerator(IEnumerable<byte[]> chunks) =>
      _chunks = new Queue<ReadArchiveTsChunk>(chunks.Select(c => new ReadArchiveTsChunk
      {
        Data = ByteString.CopyFrom(c),
      }));
    public ReadArchiveTsChunk Current { get; private set; } = new();
    public ValueTask<bool> MoveNextAsync()
    {
      if (_chunks.Count == 0)
        return ValueTask.FromResult(false);
      Current = _chunks.Dequeue();
      return ValueTask.FromResult(true);
    }
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
  }

  private sealed class Factory(ScriptedFsInvoker invoker) : IServiceInvokerFactory
  {
    public CallInvoker Get(string appId) => invoker;
    public CallInvoker Get(ServiceTarget target) => invoker;
  }

  private sealed class CfgInvoker : CallInvoker
  {
    public override AsyncUnaryCall<TResponse> AsyncUnaryCall<TRequest, TResponse>(
      Method<TRequest, TResponse> method, string? host, CallOptions options, TRequest request)
    {
      var response = new ListMediaServersResponse
      {
        Servers =
        {
          new MediaServerNode
          {
            ServerId = ServerId,
            FsId = FsId,
            OnvifId = "vmsonvif-a",
            LoggerId = "vmslogger-a",
            Status = "online",
          },
        },
      };
      return new AsyncUnaryCall<TResponse>(
        Task.FromResult((TResponse)(object)response),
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

  private static async Task<ServerPairRegistry> RegistryAsync(ScriptedFsInvoker invoker)
  {
    var registry = new ServerPairRegistry(
      new CfgService.CfgServiceClient(new CfgInvoker()),
      NullLogger<ServerPairRegistry>.Instance,
      new Factory(invoker),
      AnalyticsAvailability.UnavailableSite);
    await registry.InitAsync();
    return registry;
  }

  [Fact]
  public async Task Owner_is_looked_up_by_uid_and_content_type_does_not_need_a_path()
  {
    var invoker = new ScriptedFsInvoker();
    var streamer = new ArchiveTsStreamer(await RegistryAsync(invoker));

    var result = await streamer.OpenAsync(ClipUid, 0, 0, null, default);

    var ok = Assert.IsType<ArchiveStreamResult.Ok>(result);
    Assert.Equal(ContentType, ok.ContentType);
    Assert.Equal(Payload.Length, ok.ContentLength);
    var bytes = new List<byte>();
    await foreach (var chunk in ok.Data)
      bytes.AddRange(chunk.ToArray());
    Assert.Equal(Payload, bytes.ToArray());
  }

  [Fact]
  public async Task Incomplete_owner_lookup_is_an_error_not_a_missing_clip()
  {
    var invoker = new ScriptedFsInvoker
    {
      Lookup = _ => Task.FromException<GetRecordingByUidResponse>(
        new RpcException(new Status(StatusCode.Unavailable, "fs down"))),
    };
    var streamer = new ArchiveTsStreamer(await RegistryAsync(invoker));

    var result = await streamer.OpenAsync(ClipUid, 0, 0, null, default);

    var error = Assert.IsType<ArchiveStreamResult.Error>(result);
    Assert.Contains("incomplete", error.Reason, StringComparison.OrdinalIgnoreCase);
  }
}
