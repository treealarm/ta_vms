using Grpc.Core;
using Microsoft.Extensions.Logging.Abstractions;
using Vms.Cfg;
using VmsLog;

namespace web_srv.Tests;

public sealed class LoggerTargetTests
{
  private const string CentralLogger = "vmslogger";
  private const string NodeLogger = "vmslogger";
  private const string ServerId = "vms-main";

  private sealed class CapturingInvokerFactory : IServiceInvokerFactory
  {
    public List<ServiceTarget> Targets { get; } = [];
    private readonly SilentInvoker _invoker = new();

    public CallInvoker Get(string appId)
    {
      Targets.Add(ServiceTarget.Local(appId));
      return _invoker;
    }

    public CallInvoker Get(ServiceTarget target)
    {
      Targets.Add(target);
      return _invoker;
    }
  }

  private sealed class SilentInvoker : CallInvoker
  {
    public override AsyncUnaryCall<TResponse> AsyncUnaryCall<TRequest, TResponse>(
      Method<TRequest, TResponse> method, string? host, CallOptions options, TRequest request) =>
      throw new NotSupportedException();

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
            FsId = "vmsfs",
            OnvifId = "vmsonvif",
            LoggerId = NodeLogger,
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

  [Fact]
  public async Task Site_and_node_loggers_with_the_same_ids_remain_distinct_targets()
  {
    var factory = new CapturingInvokerFactory();
    var registry = new ServerPairRegistry(
      new CfgService.CfgServiceClient(new CfgInvoker()),
      NullLogger<ServerPairRegistry>.Instance,
      factory,
      AnalyticsAvailability.UnavailableSite);
    await registry.InitAsync();

    var targets = registry.AllLoggerTargets(CentralLogger);

    Assert.Equal(2, targets.Count);
    var local = Assert.Single(targets, t => t.IsLocal);
    Assert.Equal(CentralLogger, local.LoggerId);
    Assert.Null(local.ServerId);
    var node = Assert.Single(targets, t => !t.IsLocal);
    Assert.Equal(NodeLogger, node.LoggerId);
    Assert.Equal(ServerId, node.ServerId);
    Assert.NotEqual(local.SourceKey, node.SourceKey);

    registry.LogClientFor(local);
    registry.LogClientFor(node);
    Assert.Contains(factory.Targets, t => t.Contour == ServiceContour.Local && t.AppId == CentralLogger);
    Assert.Contains(factory.Targets, t =>
      t.Contour == ServiceContour.Node &&
      t.ServiceKind == ServiceKinds.Logger &&
      t.AppId == NodeLogger &&
      t.ServerId == ServerId);
  }
}
