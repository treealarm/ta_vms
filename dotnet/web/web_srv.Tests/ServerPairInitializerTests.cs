using Grpc.Core;
using Microsoft.Extensions.Logging.Abstractions;
using Vms.Cfg;
using VmsLog;

namespace web_srv.Tests;

public sealed class ServerPairInitializerTests
{
  private const string ServerId = "vms";
  private const string FsId = "vmsfs";
  private const string OnvifId = "vmsonvif";
  private const string LoggerId = "vmslogger";

  private sealed class ScriptedCfg : CfgService.CfgServiceClient
  {
    private readonly object _lock = new();
    private Func<CallOptions, Task<ListMediaServersResponse>> _list =
      options => Task.FromException<ListMediaServersResponse>(
        new RpcException(new Status(StatusCode.Unavailable, "vmscfg down")));

    public int Calls { get; private set; }

    public void Script(Func<CallOptions, Task<ListMediaServersResponse>> list)
    {
      lock (_lock)
      {
        Calls = 0;
        _list = list;
      }
    }

    public override AsyncUnaryCall<ListMediaServersResponse> ListMediaServersAsync(
      ListMediaServersRequest request, CallOptions options)
    {
      Func<CallOptions, Task<ListMediaServersResponse>> list;
      lock (_lock)
      {
        Calls++;
        list = _list;
      }
      return new AsyncUnaryCall<ListMediaServersResponse>(
        list(options),
        Task.FromResult(new Metadata()),
        () => Status.DefaultSuccess,
        () => [],
        () => { });
    }
  }

  private static ListMediaServersResponse OneServer() => new()
  {
    Servers =
    {
      new MediaServerNode
      {
        ServerId = ServerId, FsId = FsId, OnvifId = OnvifId, LoggerId = LoggerId, Status = "unknown",
      },
    },
  };

  private sealed class InvokerFactory : IServiceInvokerFactory
  {
    public CallInvoker Get(string appId) => throw new NotSupportedException(appId);
  }

  private static (ServerPairRegistry Registry, ServerPairInitializer Initializer, ScriptedCfg Cfg) Create()
  {
    var cfg = new ScriptedCfg();
    var registry = new ServerPairRegistry(
      cfg, NullLogger<ServerPairRegistry>.Instance, new InvokerFactory())
    {
      RefreshBudget = TimeSpan.FromMilliseconds(80),
    };
    var initializer = new ServerPairInitializer(registry, NullLogger<ServerPairInitializer>.Instance)
    {
      RetryDelay = TimeSpan.FromMilliseconds(20),
      RefreshInterval = TimeSpan.FromMilliseconds(20),
    };
    return (registry, initializer, cfg);
  }

  private static async Task WaitUntilAsync(Func<bool> condition, string what)
  {
    var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(3);
    while (DateTime.UtcNow < deadline)
    {
      if (condition()) return;
      await Task.Delay(10);
    }
    Assert.Fail($"Timed out waiting for: {what}");
  }

  [Fact]
  public async Task A_hung_or_failed_refresh_does_not_stop_the_loop()
  {
    var (registry, initializer, cfg) = Create();
    var call = 0;
    cfg.Script(options =>
    {
      switch (Interlocked.Increment(ref call))
      {
        case 1:
          // Never answers until the refresh budget cancels it: this used to end the loop.
          return WaitForCancellationAsync(options);
        case 2:
          return Task.FromException<ListMediaServersResponse>(
            new OperationCanceledException("dependency cancelled the call"));
        default:
          return Task.FromResult(OneServer());
      }
    });

    await initializer.StartAsync(default);
    try
    {
      await WaitUntilAsync(() => registry.IsReady, "the registry to recover after a hang and a failure");
      Assert.Equal([FsId], registry.AllFsIds);
      Assert.Null(registry.LastInitError);
    }
    finally
    {
      await initializer.StopAsync(default);
      initializer.Dispose();
    }
  }

  [Fact]
  public async Task A_failed_refresh_after_success_turns_ready_off_and_recovers()
  {
    var (registry, initializer, cfg) = Create();
    cfg.Script(_ => Task.FromResult(OneServer()));

    await initializer.StartAsync(default);
    try
    {
      await WaitUntilAsync(() => registry.IsReady, "the first successful load");
      Assert.Equal([FsId], registry.AllFsIds);

      cfg.Script(WaitForCancellationAsync);
      await WaitUntilAsync(() => !registry.IsReady, "a timed-out refresh to mark the registry not ready");
      Assert.Contains("did not answer", registry.LastInitError);
      // The last good map stays readable; dependent requests are refused by IsReady.
      Assert.Equal([FsId], registry.AllFsIds);

      cfg.Script(_ => Task.FromResult(OneServer()));
      await WaitUntilAsync(() => registry.IsReady, "the registry to recover after the failed refresh");
      Assert.Null(registry.LastInitError);
    }
    finally
    {
      await initializer.StopAsync(default);
      initializer.Dispose();
    }
  }

  [Fact]
  public async Task Stopping_the_host_is_what_ends_the_loop()
  {
    var (registry, initializer, cfg) = Create();
    cfg.Script(_ => Task.FromResult(OneServer()));

    await initializer.StartAsync(default);
    await WaitUntilAsync(() => registry.IsReady, "the first successful load");
    await initializer.StopAsync(default);
    initializer.Dispose();

    cfg.Script(_ => Task.FromResult(OneServer()));
    var callsAtStop = cfg.Calls;
    await Task.Delay(150);
    Assert.Equal(callsAtStop, cfg.Calls);
  }

  private static async Task<ListMediaServersResponse> WaitForCancellationAsync(CallOptions options)
  {
    await Task.Delay(Timeout.Infinite, options.CancellationToken);
    return OneServer();
  }
}
