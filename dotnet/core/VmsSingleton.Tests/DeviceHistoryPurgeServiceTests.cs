using Grpc.Core;
using Microsoft.Extensions.Logging.Abstractions;
using Vms.Cfg;

namespace VmsSingleton.Tests;

// Permanent deletion is driven from VmsCfg's deleting list. Every owner has to report nothing left
// before the registry row goes; a failure, timeout or unfinished batch leaves the device for the
// next pass, and a device is never processed by two passes at once.
public class DeviceHistoryPurgeServiceTests
{
  private const string Kind = "camera";
  private const string DeviceId = "11111111-1111-1111-1111-111111111111";

  [Fact]
  public async Task OwnersAreDrainedInBatchesBeforeTheDeviceIsCompleted()
  {
    var cfg = new FakeCfg();
    cfg.Pending.Add(new PendingPurgeDevice { Kind = Kind, Id = DeviceId, BarrierReady = true });
    var map = new FakeOwner("map", true, true, false);
    var analytics = new FakeOwner("analytics", false);
    var service = Service(cfg, map, analytics);

    var left = await service.RunPassAsync(default, TimeSpan.FromSeconds(5), TimeSpan.Zero);

    Assert.False(left);
    Assert.Equal(3, map.Calls.Count);
    Assert.Single(analytics.Calls);
    Assert.Equal((Kind, DeviceId), Assert.Single(cfg.Completed));
    Assert.Empty(cfg.Pending);
  }

  [Fact]
  public async Task AFailedOwnerLeavesTheDeviceDeletingUntilARestartedPassFinishesIt()
  {
    var cfg = new FakeCfg();
    cfg.Pending.Add(new PendingPurgeDevice { Kind = Kind, Id = DeviceId, BarrierReady = true });
    var map = new FakeOwner("map", false);
    var analytics = new FakeOwner("analytics") { Failure = Unavailable() };
    var first = Service(cfg, map, analytics);

    var left = await first.RunPassAsync(default, TimeSpan.FromSeconds(5), TimeSpan.Zero);

    Assert.True(left);
    Assert.Empty(cfg.Completed);
    Assert.Single(cfg.Pending);
    Assert.Single(map.Calls);
    Assert.Single(analytics.Calls);

    // VmsMap is called again after the restart and does nothing; analytics has recovered and
    // finishes its part, so only now is the registry row removed.
    analytics.Failure = null;
    var second = Service(cfg, map, analytics);
    left = await second.RunPassAsync(default, TimeSpan.FromSeconds(5), TimeSpan.Zero);

    Assert.False(left);
    Assert.Equal(2, map.Calls.Count);
    Assert.Equal(2, analytics.Calls.Count);
    Assert.Equal((Kind, DeviceId), Assert.Single(cfg.Completed));
    Assert.Empty(cfg.Pending);
  }

  [Fact]
  public async Task ATimeoutIsNotTreatedAsFinished()
  {
    var cfg = new FakeCfg();
    cfg.Pending.Add(new PendingPurgeDevice { Kind = Kind, Id = DeviceId, BarrierReady = true });
    var owner = new FakeOwner("map")
    {
      Failure = new RpcException(new Status(StatusCode.DeadlineExceeded, "deadline")),
    };
    var service = Service(cfg, owner);

    var left = await service.RunPassAsync(default, TimeSpan.FromSeconds(5), TimeSpan.Zero);

    Assert.True(left);
    Assert.Empty(cfg.Completed);
    Assert.Single(cfg.Pending);
  }

  [Fact]
  public async Task APassThatRunsOutOfTimeLeavesTheDeviceForTheNextPass()
  {
    var cfg = new FakeCfg();
    cfg.Pending.Add(new PendingPurgeDevice { Kind = Kind, Id = DeviceId, BarrierReady = true });
    var owner = new FakeOwner("map") { AlwaysRemaining = true };
    var service = Service(cfg, owner);

    var left = await service.RunPassAsync(
      default, TimeSpan.FromMilliseconds(80), TimeSpan.FromMilliseconds(5));

    Assert.True(left);
    Assert.Empty(cfg.Completed);
    Assert.NotEmpty(owner.Calls);
    Assert.Single(cfg.Pending);

    owner.AlwaysRemaining = false;
    left = await service.RunPassAsync(default, TimeSpan.FromSeconds(5), TimeSpan.Zero);
    Assert.False(left);
    Assert.Single(cfg.Completed);
  }

  [Fact]
  public async Task AnEventAndAPollDoNotRunTheSameDeviceAtOnce()
  {
    var cfg = new FakeCfg();
    cfg.Pending.Add(new PendingPurgeDevice { Kind = Kind, Id = DeviceId, BarrierReady = true });
    var owner = new BlockingOwner();
    var service = Service(cfg, owner);

    var first = service.RunPassAsync(default, TimeSpan.FromSeconds(5), TimeSpan.Zero);
    await owner.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

    var secondLeft = await service.RunPassAsync(
      default, TimeSpan.FromSeconds(5), TimeSpan.Zero);
    Assert.True(secondLeft);
    Assert.Equal(1, owner.Calls);

    owner.Release.TrySetResult();
    var firstLeft = await first;
    Assert.False(firstLeft);
    Assert.Equal(1, owner.Calls);
    Assert.Equal((Kind, DeviceId), Assert.Single(cfg.Completed));
  }

  [Fact]
  public async Task ADeviceWhoseBarrierIsNotReadyIsNotPurgedAndStaysDeleting()
  {
    var cfg = new FakeCfg();
    cfg.Pending.Add(new PendingPurgeDevice
    {
      Kind = Kind, Id = DeviceId, BarrierReady = false,
    });
    var map = new FakeOwner("map", false);
    var analytics = new FakeOwner("analytics", false);
    var service = Service(cfg, map, analytics);

    var left = await service.RunPassAsync(default, TimeSpan.FromSeconds(5), TimeSpan.Zero);

    Assert.True(left);
    Assert.Empty(map.Calls);
    Assert.Empty(analytics.Calls);
    Assert.Empty(cfg.Completed);
    Assert.Single(cfg.Pending);

    // Once every owner confirmation (or a retired carrier disposition) is stored, the next pass
    // purges the history owners and completes the device.
    cfg.Pending[0].BarrierReady = true;
    left = await service.RunPassAsync(default, TimeSpan.FromSeconds(5), TimeSpan.Zero);

    Assert.False(left);
    Assert.Single(map.Calls);
    Assert.Single(analytics.Calls);
    Assert.Equal((Kind, DeviceId), Assert.Single(cfg.Completed));
  }

  private static DeviceHistoryPurgeService Service(
    FakeCfg cfg, params IDeviceHistoryOwner[] owners) =>
    new(cfg, owners, NullLogger<DeviceHistoryPurgeService>.Instance);

  private static RpcException Unavailable() =>
    new(new Status(StatusCode.Unavailable, "owner unavailable"));

  private sealed class FakeOwner(string name, params bool[] answers) : IDeviceHistoryOwner
  {
    private readonly Queue<bool> _answers = new(answers);
    private readonly object _lock = new();

    public string Name => name;
    public List<(string Kind, string Id)> Calls { get; } = [];
    public Exception? Failure { get; set; }
    public bool AlwaysRemaining { get; set; }

    public Task<bool> PurgeBatchAsync(
      string kind, string id, int batchSize, CancellationToken ct)
    {
      lock (_lock)
        Calls.Add((kind, id));

      if (Failure is not null)
        throw Failure;
      if (AlwaysRemaining)
        return Task.FromResult(true);

      lock (_lock)
        return Task.FromResult(_answers.Count > 0 && _answers.Dequeue());
    }
  }

  private sealed class BlockingOwner : IDeviceHistoryOwner
  {
    private int _calls;

    public string Name => "map";
    public int Calls => Volatile.Read(ref _calls);
    public TaskCompletionSource Entered { get; } =
      new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource Release { get; } =
      new(TaskCreationOptions.RunContinuationsAsynchronously);

    public async Task<bool> PurgeBatchAsync(
      string kind, string id, int batchSize, CancellationToken ct)
    {
      Interlocked.Increment(ref _calls);
      Entered.TrySetResult();
      await Release.Task.WaitAsync(ct);
      return false;
    }
  }

  private sealed class FakeCfg : CfgService.CfgServiceClient
  {
    private readonly object _lock = new();

    public List<PendingPurgeDevice> Pending { get; } = [];
    public List<(string Kind, string Id)> Completed { get; } = [];

    public override AsyncUnaryCall<ListDevicesPendingPurgeResponse> ListDevicesPendingPurgeAsync(
      ListDevicesPendingPurgeRequest request, CallOptions options)
    {
      lock (_lock)
      {
        var response = new ListDevicesPendingPurgeResponse();
        response.Devices.AddRange(Pending);
        return Unary(response);
      }
    }

    public override AsyncUnaryCall<OperationStatus> CompleteDevicePurgeAsync(
      CompleteDevicePurgeRequest request, CallOptions options)
    {
      lock (_lock)
      {
        Completed.Add((request.Kind, request.Id));
        Pending.RemoveAll(device => device.Id == request.Id);
        return Unary(new OperationStatus { Success = true });
      }
    }

    private static AsyncUnaryCall<T> Unary<T>(T response) => new(
      Task.FromResult(response),
      Task.FromResult(new Metadata()),
      () => Status.DefaultSuccess,
      () => [],
      () => { });
  }
}
