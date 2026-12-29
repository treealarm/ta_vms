using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Grpc.Core;
using Microsoft.Extensions.Logging.Abstractions;
using Vms.Analytics;

namespace web_srv.Tests;

public sealed class AnalyticsLiveFanoutTests
{
  private const string AnalyticsA = "vmsanalytics-a";
  private const string AnalyticsB = "vmsanalytics-b";

  private static AnalyticsActivityEntry Entry(string cameraId) =>
    new() { CameraId = cameraId, TrackId = 1, Confidence = 0.9f };

  private static AnalyticsLiveFanout Fanout(IAnalyticsDirectory directory) =>
    new(directory, NullLogger<AnalyticsLiveFanout>.Instance)
    {
      RefreshInterval = TimeSpan.FromMilliseconds(20),
      RetryDelay = TimeSpan.FromMilliseconds(20),
    };

  private static async Task<AnalyticsActivityEntry> ReadAsync(AnalyticsLiveSession<AnalyticsActivityEntry> session)
  {
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
    return await session.Reader.ReadAsync(timeout.Token);
  }

  [Fact]
  public async Task MergesEveryRegisteredInstanceIntoOneStream()
  {
    var directory = new FanoutDirectory(AnalyticsA, AnalyticsB);
    directory.Clients[AnalyticsA] = new FakeStreamClient(
      _ => StreamCall(Yield("a-1", "a-2")));
    directory.Clients[AnalyticsB] = new FakeStreamClient(
      _ => StreamCall(Yield("b-1")));

    await using var session = Fanout(directory).Open(
      (client, options) => client.StreamCameraDetections(
        new StreamCameraDetectionsRequest { CameraId = "" }, options),
      CancellationToken.None);

    var received = new HashSet<string>();
    for (var i = 0; i < 3; i++)
      received.Add((await ReadAsync(session)).CameraId);

    Assert.Equal(["a-1", "a-2", "b-1"], received.Order(StringComparer.Ordinal));
  }

  [Fact]
  public async Task OneNodesFailureReconnectsOnlyThatNode()
  {
    var directory = new FanoutDirectory(AnalyticsA, AnalyticsB);
    var aOpens = 0;
    directory.Clients[AnalyticsA] = new FakeStreamClient(_ =>
      Interlocked.Increment(ref aOpens) == 1
        ? StreamCall(FailAfter("a-1"))
        : StreamCall(WaitThen("a-2")));
    directory.Clients[AnalyticsB] = new FakeStreamClient(
      _ => StreamCall(WaitThen("b-1")));

    await using var session = Fanout(directory).Open(
      (client, options) => client.StreamCameraDetections(
        new StreamCameraDetectionsRequest { CameraId = "" }, options),
      CancellationToken.None);

    var received = new HashSet<string>();
    for (var i = 0; i < 3; i++)
      received.Add((await ReadAsync(session)).CameraId);

    Assert.Equal(["a-1", "a-2", "b-1"], received.Order(StringComparer.Ordinal));
    Assert.True(aOpens >= 2);
  }

  [Fact]
  public async Task DirectoryOutageKeepsTheRunningPumpAlive()
  {
    var directory = new FanoutDirectory(AnalyticsA);
    var channel = Channel.CreateUnbounded<string>();
    directory.Clients[AnalyticsA] = new FakeStreamClient(_ => StreamCall(FromChannel(channel.Reader)));

    await using var session = Fanout(directory).Open(
      (client, options) => client.StreamCameraDetections(
        new StreamCameraDetectionsRequest { CameraId = "" }, options),
      CancellationToken.None);

    await channel.Writer.WriteAsync("before");
    Assert.Equal("before", (await ReadAsync(session)).CameraId);

    directory.Failure = new ServiceNotReadyException("VmsCfg down");
    await Task.Delay(60);
    await channel.Writer.WriteAsync("after");
    Assert.Equal("after", (await ReadAsync(session)).CameraId);
  }

  [Fact]
  public async Task NewInstanceIsAddedWithoutReopeningTheExistingStream()
  {
    var directory = new FanoutDirectory(AnalyticsA);
    var a = new FakeStreamClient(_ => StreamCall(WaitThen("a-1")));
    directory.Clients[AnalyticsA] = a;

    await using var session = Fanout(directory).Open(
      (client, options) => client.StreamCameraDetections(
        new StreamCameraDetectionsRequest { CameraId = "" }, options),
      CancellationToken.None);

    Assert.Equal("a-1", (await ReadAsync(session)).CameraId);
    Assert.Equal(1, a.Opens);

    directory.Ids.Add(AnalyticsB);
    directory.Clients[AnalyticsB] = new FakeStreamClient(_ => StreamCall(WaitThen("b-1")));
    Assert.Equal("b-1", (await ReadAsync(session)).CameraId);
    Assert.Equal(1, a.Opens);
  }

  private static async IAsyncEnumerable<AnalyticsActivityEntry> Yield(params string[] cameras)
  {
    foreach (var camera in cameras)
      yield return Entry(camera);
    await Task.CompletedTask;
  }

  private static async IAsyncEnumerable<AnalyticsActivityEntry> FailAfter(
    string first, [EnumeratorCancellation] CancellationToken ct = default)
  {
    yield return Entry(first);
    throw new RpcException(new Status(StatusCode.Unavailable, "node restarting"));
  }

  private static async IAsyncEnumerable<AnalyticsActivityEntry> WaitThen(
    string camera, [EnumeratorCancellation] CancellationToken ct = default)
  {
    yield return Entry(camera);
    await Task.Delay(Timeout.Infinite, ct);
  }

  private static async IAsyncEnumerable<AnalyticsActivityEntry> FromChannel(
    ChannelReader<string> reader, [EnumeratorCancellation] CancellationToken ct = default)
  {
    await foreach (var camera in reader.ReadAllAsync(ct))
      yield return Entry(camera);
  }

  private static AsyncServerStreamingCall<AnalyticsActivityEntry> StreamCall(
    IAsyncEnumerable<AnalyticsActivityEntry> items) =>
    new(new Reader(items),
      Task.FromResult(new Metadata()),
      () => Status.DefaultSuccess,
      () => [],
      () => { });

  private sealed class Reader(IAsyncEnumerable<AnalyticsActivityEntry> items)
    : IAsyncStreamReader<AnalyticsActivityEntry>
  {
    private IAsyncEnumerator<AnalyticsActivityEntry>? _enumerator;

    public AnalyticsActivityEntry Current => _enumerator!.Current;

    public async Task<bool> MoveNext(CancellationToken cancellationToken)
    {
      _enumerator ??= items.GetAsyncEnumerator(cancellationToken);
      return await _enumerator.MoveNextAsync();
    }
  }

  private sealed class FakeStreamClient(
    Func<CallOptions, AsyncServerStreamingCall<AnalyticsActivityEntry>> open)
    : VmsAnalyticsService.VmsAnalyticsServiceClient
  {
    private int _opens;
    public int Opens => Volatile.Read(ref _opens);

    public override AsyncServerStreamingCall<AnalyticsActivityEntry> StreamCameraDetections(
      StreamCameraDetectionsRequest request, CallOptions options)
    {
      Interlocked.Increment(ref _opens);
      return open(options);
    }
  }

  private sealed class FanoutDirectory(params string[] ids) : IAnalyticsDirectory
  {
    public string? UnavailableReason { get; set; }
    public List<string> Ids { get; } = [.. ids];
    public Dictionary<string, VmsAnalyticsService.VmsAnalyticsServiceClient> Clients { get; } =
      new(StringComparer.OrdinalIgnoreCase);
    public Exception? Failure { get; set; }

    public IReadOnlyList<string> AllAnalyticsIds =>
      Failure is not null ? throw Failure : Ids.ToList();

    public string? AnalyticsIdForServer(string? serverId) => null;

    public VmsAnalyticsService.VmsAnalyticsServiceClient ClientFor(string analyticsId) =>
      Clients[analyticsId];
  }
}
