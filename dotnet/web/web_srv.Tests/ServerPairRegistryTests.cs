using Grpc.Core;
using Microsoft.Extensions.Logging.Abstractions;
using Vms.Cfg;
using Vms.Fs;
using VmsLog;

namespace web_srv.Tests;

public sealed class ServerPairRegistryTests
{
  private const string FsGood = "vmsfs-good";
  private const string FsDead = "vmsfs-dead";

  private sealed class TestInvokerFactory(Func<string, CallInvoker>? create) : IServiceInvokerFactory
  {
    private readonly Dictionary<string, CallInvoker> _invokers = new(StringComparer.Ordinal);

    public CallInvoker Get(string appId)
    {
      if (!_invokers.TryGetValue(appId, out var invoker))
      {
        invoker = create is null ? DaprInvocation.CreateInvoker(appId) : create(appId);
        _invokers[appId] = invoker;
      }
      return invoker;
    }
  }

  private sealed class DelegateInvoker(
    Func<string, object?> unary) : CallInvoker
  {
    public int Calls { get; private set; }

    public override AsyncUnaryCall<TResponse> AsyncUnaryCall<TRequest, TResponse>(
      Method<TRequest, TResponse> method, string? host, CallOptions options, TRequest request)
    {
      Calls++;
      try
      {
        var value = (TResponse)unary(method.Name)!;
        return new AsyncUnaryCall<TResponse>(
          Task.FromResult(value),
          Task.FromResult(new Metadata()),
          () => Status.DefaultSuccess,
          () => new Metadata(),
          () => { });
      }
      catch (Exception ex)
      {
        return new AsyncUnaryCall<TResponse>(
          Task.FromException<TResponse>(ex),
          Task.FromResult(new Metadata()),
          () => new Status(StatusCode.Unknown, ex.Message),
          () => new Metadata(),
          () => { });
      }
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

  private sealed class AsyncDelegateInvoker(Func<string, CallOptions, Task<object?>> unary) : CallInvoker
  {
    public override AsyncUnaryCall<TResponse> AsyncUnaryCall<TRequest, TResponse>(
      Method<TRequest, TResponse> method, string? host, CallOptions options, TRequest request)
    {
      async Task<TResponse> Run() => (TResponse)(await unary(method.Name, options))!;
      return new AsyncUnaryCall<TResponse>(
        Run(),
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

  private static ServerPairRegistry Registry(
    Func<ListMediaServersResponse> list,
    Func<string, CallInvoker>? fsInvokers = null) =>
    new(
      new CfgService.CfgServiceClient(new DelegateInvoker(name =>
        name == "ListMediaServers" ? list()
          : throw new RpcException(new Status(StatusCode.Unimplemented, name)))),
      NullLogger<ServerPairRegistry>.Instance,
      new TestInvokerFactory(fsInvokers));

  private static ServerPairRegistry Registry(
    Func<CallOptions, Task<object?>> list,
    TimeSpan budget)
  {
    var registry = new ServerPairRegistry(
      new CfgService.CfgServiceClient(new AsyncDelegateInvoker((name, options) =>
        name == "ListMediaServers"
          ? list(options)
          : throw new RpcException(new Status(StatusCode.Unimplemented, name)))),
      NullLogger<ServerPairRegistry>.Instance,
      new TestInvokerFactory(null))
    {
      RefreshBudget = budget,
    };
    return registry;
  }

  private static ListMediaServersResponse OneServer() => new()
  {
    Servers =
    {
      new MediaServerNode
      {
        ServerId = "vms", FsId = FsGood, OnvifId = "vmsonvif", LoggerId = "vmslogger", Status = "unknown",
      },
    },
  };

  [Fact]
  public async Task Zero_servers_is_an_initialized_empty_store_not_an_outage()
  {
    var registry = Registry(() => new ListMediaServersResponse());

    await registry.InitAsync();

    Assert.True(registry.IsInitialized);
    Assert.True(registry.IsReady);
    Assert.True(registry.IsEmptyStore);
    Assert.Equal(0, registry.ServerCount);
    Assert.Empty(registry.AllFsIds);
    Assert.Empty(registry.AllOnvifIds);
    Assert.Empty(registry.AllAnalyticsIds);
    Assert.Null(registry.LastInitError);
  }

  [Fact]
  public async Task Site_profile_disables_analytics_without_breaking_ordinary_routing()
  {
    var registry = new ServerPairRegistry(
      new CfgService.CfgServiceClient(new DelegateInvoker(name =>
        name == "ListMediaServers"
          ? new ListMediaServersResponse
          {
            Servers =
            {
              new MediaServerNode
              {
                ServerId = "vms", FsId = FsGood, OnvifId = "vmsonvif", LoggerId = "vmslogger",
                AnalyticsId = "vmsanalytics", Status = "unknown",
              },
            },
          }
          : throw new RpcException(new Status(StatusCode.Unimplemented, name)))),
      NullLogger<ServerPairRegistry>.Instance,
      new TestInvokerFactory(null),
      VmsLog.AnalyticsAvailability.UnavailableSite);

    await registry.InitAsync();

    Assert.Equal(VmsLog.AnalyticsAvailability.SiteUnavailableReason, registry.UnavailableReason);
    Assert.Empty(registry.AllAnalyticsIds);
    Assert.Null(registry.AnalyticsIdForServer("vms"));
    var refused = Assert.Throws<ServiceNotReadyException>(() => registry.ClientFor("vmsanalytics"));
    Assert.Equal(VmsLog.AnalyticsAvailability.SiteUnavailableReason, refused.Message);
    // Ordinary node routing is untouched.
    Assert.Equal([FsGood], registry.AllFsIds);
    Assert.Equal(FsGood, registry.TryGetFsId("vms"));
  }

  [Fact]
  public async Task An_unreachable_registry_is_not_ready_and_keeps_no_empty_fake_configuration()
  {
    var registry = Registry(() =>
      throw new RpcException(new Status(StatusCode.Unavailable, "vmscfg down")));

    await Assert.ThrowsAsync<RpcException>(() => registry.InitAsync());

    Assert.False(registry.IsInitialized);
    Assert.False(registry.IsReady);
    Assert.False(registry.IsEmptyStore);
    Assert.Contains("vmscfg down", registry.LastInitError);
    Assert.Throws<ServiceNotReadyException>(() => registry.AllFsIds);
  }

  [Fact]
  public async Task A_failed_refresh_after_success_reports_not_ready_while_keeping_the_last_map()
  {
    var fail = false;
    var registry = Registry(() => fail
      ? throw new RpcException(new Status(StatusCode.Unavailable, "vmscfg down"))
      : OneServer());

    await registry.InitAsync();
    Assert.True(registry.IsReady);
    Assert.Equal([FsGood], registry.AllFsIds);

    fail = true;
    await Assert.ThrowsAsync<RpcException>(() => registry.InitAsync());
    Assert.False(registry.IsReady);
    Assert.True(registry.IsInitialized);
    Assert.Contains("vmscfg down", registry.LastInitError);
    Assert.Equal([FsGood], registry.AllFsIds);
  }

  [Fact]
  public async Task A_hung_refresh_times_out_within_its_budget_and_keeps_the_last_map()
  {
    var mode = "ok";
    var registry = Registry(async options =>
    {
      if (mode == "hang")
      {
        await Task.Delay(Timeout.Infinite, options.CancellationToken);
        return OneServer();
      }
      return OneServer();
    }, TimeSpan.FromMilliseconds(100));

    await registry.InitAsync();
    Assert.True(registry.IsReady);
    Assert.Equal([FsGood], registry.AllFsIds);

    mode = "hang";
    var started = DateTime.UtcNow;
    var error = await Assert.ThrowsAsync<RpcException>(() => registry.InitAsync());

    Assert.Equal(StatusCode.DeadlineExceeded, error.StatusCode);
    Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(2));
    Assert.Contains("did not answer", registry.LastInitError);
    Assert.False(registry.IsReady);
    Assert.True(registry.IsInitialized);
    // The last good map stays for reading; dependent requests are refused by IsReady.
    Assert.Equal([FsGood], registry.AllFsIds);

    mode = "ok";
    await registry.InitAsync();
    Assert.True(registry.IsReady);
    Assert.Null(registry.LastInitError);
  }

  [Fact]
  public async Task A_hung_first_refresh_leaves_the_registry_unready_until_it_recovers()
  {
    var hang = true;
    var registry = Registry(async options =>
    {
      if (hang)
      {
        await Task.Delay(Timeout.Infinite, options.CancellationToken);
        return OneServer();
      }
      return OneServer();
    }, TimeSpan.FromMilliseconds(100));

    await Assert.ThrowsAsync<RpcException>(() => registry.InitAsync());
    Assert.False(registry.IsInitialized);
    Assert.False(registry.IsReady);
    Assert.Contains("did not answer", registry.LastInitError);

    hang = false;
    await registry.InitAsync();
    Assert.True(registry.IsReady);
    Assert.Equal([FsGood], registry.AllFsIds);
  }

  [Fact]
  public async Task An_empty_store_fan_out_succeeds_with_no_results_and_no_failures()
  {
    var registry = Registry(() => new ListMediaServersResponse());
    await registry.InitAsync();

    var batch = await registry.FanOutFsAsync(
      (client, options) => client.ListRetentionEventsAsync(
        new ListRetentionEventsRequest(), options).ResponseAsync,
      CancellationToken.None);

    Assert.True(batch.Complete);
    Assert.Empty(batch.Results);
    Assert.Empty(batch.Failures);
  }

  [Fact]
  public async Task Fan_out_reports_failed_and_cooled_down_sources_and_probes_after_cooldown()
  {
    var deadCalls = 0;
    var registry = Registry(
      () => new ListMediaServersResponse
      {
        Servers =
        {
          new MediaServerNode { ServerId = "vms", FsId = FsGood, OnvifId = "vmsonvif", LoggerId = "vmslogger" },
          new MediaServerNode { ServerId = "vms-2", FsId = FsDead, OnvifId = "vmsonvif-2", LoggerId = "vmslogger-2" },
        },
      },
      id => id == FsDead
        ? new DelegateInvoker(name =>
        {
          deadCalls++;
          throw new RpcException(new Status(StatusCode.Unavailable, "node offline"));
        })
        : new DelegateInvoker(_ => new ListRetentionEventsResponse()));
    await registry.InitAsync();

    Task<ListRetentionEventsResponse> Call(FsService.FsServiceClient c, CallOptions o) =>
      c.ListRetentionEventsAsync(new ListRetentionEventsRequest(), o).ResponseAsync;

    var first = await registry.FanOutFsAsync(Call, CancellationToken.None);
    var good = Assert.Single(first.Results);
    Assert.Equal(FsGood, good.FsId);
    var failure = Assert.Single(first.Failures);
    Assert.Equal(FsDead, failure.FsId);
    Assert.False(failure.SkippedByCooldown);
    Assert.Contains("Unavailable", failure.Reason);
    Assert.Equal(1, deadCalls);

    // Second call within the cooldown: the dead instance is not contacted and is still reported,
    // so a merge cannot pass off its missing rows as an empty archive.
    var second = await registry.FanOutFsAsync(Call, CancellationToken.None);
    Assert.Single(second.Results);
    var skipped = Assert.Single(second.Failures);
    Assert.Equal(FsDead, skipped.FsId);
    Assert.True(skipped.SkippedByCooldown);
    Assert.Equal(1, deadCalls);
  }

  [Fact]
  public async Task Fan_out_classifies_not_found_and_invalid_argument_as_non_outage_outcomes()
  {
    var registry = Registry(
      () => new ListMediaServersResponse
      {
        Servers =
        {
          new MediaServerNode { ServerId = "vms", FsId = FsGood },
          new MediaServerNode { ServerId = "vms-2", FsId = FsDead },
        },
      },
      id => new DelegateInvoker(_ =>
        id == FsGood
          ? throw new RpcException(new Status(StatusCode.NotFound, "event not found"))
          : throw new RpcException(new Status(StatusCode.InvalidArgument, "bad request"))));
    await registry.InitAsync();

    Task<ListRetentionEventsResponse> Call(FsService.FsServiceClient c, CallOptions o) =>
      c.ListRetentionEventsAsync(new ListRetentionEventsRequest(), o).ResponseAsync;

    var batch = await registry.FanOutFsAsync(Call, CancellationToken.None);

    var absent = Assert.Single(batch.Failures, f => f.FsId == FsGood);
    Assert.Equal(FsFanOutFailureKind.Absent, absent.Kind);
    Assert.False(absent.AffectsCompleteness);
    var badRequest = Assert.Single(batch.Failures, f => f.FsId == FsDead);
    Assert.Equal(FsFanOutFailureKind.RequestError, badRequest.Kind);
    Assert.True(badRequest.AffectsCompleteness);
    Assert.False(batch.Complete);
    // Neither a NotFound nor a bad request puts the source in cooldown: the next call reaches it.
    var repeated = await registry.FanOutFsAsync(Call, CancellationToken.None);
    Assert.DoesNotContain(repeated.Failures, f => f.SkippedByCooldown);
    Assert.Equal(FsFanOutFailureKind.Absent, Assert.Single(repeated.Failures, f => f.FsId == FsGood).Kind);
    Assert.Equal(FsFanOutFailureKind.RequestError, Assert.Single(repeated.Failures, f => f.FsId == FsDead).Kind);
  }

  [Fact]
  public async Task Fan_out_only_not_found_answers_are_complete_and_carry_the_absent_outcome()
  {
    var registry = Registry(
      () => new ListMediaServersResponse
      {
        Servers = { new MediaServerNode { ServerId = "vms", FsId = FsGood } },
      },
      _ => new DelegateInvoker(_ => throw new RpcException(new Status(StatusCode.NotFound, "event not found"))));
    await registry.InitAsync();

    var batch = await registry.FanOutFsAsync(
      (c, o) => c.GetClipsForEventAsync(new GetClipsForEventRequest(), o).ResponseAsync,
      CancellationToken.None);

    Assert.Empty(batch.Results);
    var failure = Assert.Single(batch.Failures);
    Assert.Equal(FsFanOutFailureKind.Absent, failure.Kind);
    Assert.True(batch.Complete);
  }

  [Fact]
  public async Task Fan_out_client_cancellation_propagates_without_tripping_cooldown()
  {
    var calls = 0;
    var registry = Registry(
      () => new ListMediaServersResponse
      {
        Servers = { new MediaServerNode { ServerId = "vms", FsId = FsGood } },
      },
      _ => new DelegateInvoker(_ =>
      {
        calls++;
        throw new RpcException(new Status(StatusCode.Cancelled, "cancelled"));
      }));
    await registry.InitAsync();
    using var cts = new CancellationTokenSource();
    cts.Cancel();

    Task<ListRetentionEventsResponse> Call(FsService.FsServiceClient c, CallOptions o) =>
      c.ListRetentionEventsAsync(new ListRetentionEventsRequest(), o).ResponseAsync;

    await Assert.ThrowsAnyAsync<OperationCanceledException>(
      () => registry.FanOutFsAsync(Call, cts.Token));

    // The cancelled call must not leave the instance in cooldown: the next request reaches it.
    var next = await registry.FanOutFsAsync(Call, CancellationToken.None);
    Assert.Equal(2, calls);
    Assert.Equal(FsFanOutFailureKind.Cancelled, Assert.Single(next.Failures).Kind);
    Assert.False(Assert.Single(next.Failures).SkippedByCooldown);
  }

  [Fact]
  public async Task Server_ids_for_a_fs_follow_the_active_pairing()
  {
    var registry = Registry(OneServer);
    await registry.InitAsync();

    Assert.Equal(["vms"], registry.ServerIdsForFs(FsGood));
    Assert.Empty(registry.ServerIdsForFs("vmsfs-unknown"));
    Assert.Empty(registry.ServerIdsForFs(null));
  }

  [Fact]
  public async Task All_sources_in_cooldown_are_probed_again_instead_of_returning_nothing()
  {
    var attempts = 0;
    var registry = Registry(
      () => new ListMediaServersResponse
      {
        Servers =
        {
          new MediaServerNode { ServerId = "vms", FsId = FsGood, OnvifId = "vmsonvif", LoggerId = "vmslogger" },
        },
      },
      _ => new DelegateInvoker(_ =>
      {
        attempts++;
        return attempts == 1
          ? throw new RpcException(new Status(StatusCode.Unavailable, "down"))
          : new ListRetentionEventsResponse();
      }));
    await registry.InitAsync();
    Task<ListRetentionEventsResponse> Call(FsService.FsServiceClient c, CallOptions o) =>
      c.ListRetentionEventsAsync(new ListRetentionEventsRequest(), o).ResponseAsync;

    var first = await registry.FanOutFsAsync(Call, CancellationToken.None);
    Assert.Empty(first.Results);
    Assert.Single(first.Failures);

    var second = await registry.FanOutFsAsync(Call, CancellationToken.None);
    Assert.Single(second.Results);
    Assert.Empty(second.Failures);
    Assert.Equal(2, attempts);
  }
}
