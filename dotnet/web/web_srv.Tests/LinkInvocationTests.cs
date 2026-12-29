using Grpc.Core;
using VmsLog;

namespace web_srv.Tests;

public sealed class LinkInvocationTests
{
  private const string Target = "vmsfs-east";
  private const string Forward = "vmssingleton";
  private const string Server = "vms-east";
  private const string Session = "session-1";
  private const string CallerRequestId = "x-vms-request-id";
  private const string RequestId = "request-1";

  private sealed class RecordingInvoker : CallInvoker
  {
    public Metadata? LastHeaders { get; private set; }
    public CallOptions LastOptions { get; private set; }
    public int StreamingCalls { get; private set; }

    public override AsyncUnaryCall<TResponse> AsyncUnaryCall<TRequest, TResponse>(
      Method<TRequest, TResponse> method, string? host, CallOptions options, TRequest request)
    {
      LastOptions = options;
      LastHeaders = options.Headers;
      return new AsyncUnaryCall<TResponse>(
        Task.FromResult(default(TResponse)!),
        Task.FromResult(new Metadata()),
        () => Status.DefaultSuccess,
        () => new Metadata(),
        () => { });
    }

    public override TResponse BlockingUnaryCall<TRequest, TResponse>(
      Method<TRequest, TResponse> method, string? host, CallOptions options, TRequest request) =>
      throw new NotSupportedException();

    public override AsyncServerStreamingCall<TResponse> AsyncServerStreamingCall<TRequest, TResponse>(
      Method<TRequest, TResponse> method, string? host, CallOptions options, TRequest request)
    {
      StreamingCalls++;
      LastOptions = options;
      LastHeaders = options.Headers;
      return new AsyncServerStreamingCall<TResponse>(
        new EmptyStream<TResponse>(),
        Task.FromResult(new Metadata()),
        () => Status.DefaultSuccess,
        () => new Metadata(),
        () => { });
    }

    public override AsyncClientStreamingCall<TRequest, TResponse> AsyncClientStreamingCall<TRequest, TResponse>(
      Method<TRequest, TResponse> method, string? host, CallOptions options) =>
      throw new NotSupportedException();

    public override AsyncDuplexStreamingCall<TRequest, TResponse> AsyncDuplexStreamingCall<TRequest, TResponse>(
      Method<TRequest, TResponse> method, string? host, CallOptions options)
    {
      StreamingCalls++;
      LastOptions = options;
      LastHeaders = options.Headers;
      return new AsyncDuplexStreamingCall<TRequest, TResponse>(
        new EmptyWriter<TRequest>(),
        new EmptyStream<TResponse>(),
        Task.FromResult(new Metadata()),
        () => Status.DefaultSuccess,
        () => new Metadata(),
        () => { });
    }
  }

  private sealed class EmptyStream<T> : IAsyncStreamReader<T>
  {
    public T Current => default!;
    public Task<bool> MoveNext(CancellationToken cancellationToken) => Task.FromResult(false);
  }

  private sealed class EmptyWriter<T> : IClientStreamWriter<T>
  {
    public WriteOptions? WriteOptions { get; set; }
    public Task CompleteAsync() => Task.CompletedTask;
    public Task WriteAsync(T message) => Task.CompletedTask;
  }

  [Fact]
  public async Task Forwarded_invoker_adds_target_header_to_unary_and_streaming_calls()
  {
    var inner = new RecordingInvoker();
    var invoker = new LinkTargetCallInvoker(inner, Target);
    var options = new CallOptions(new Metadata { { CallerRequestId, RequestId }, { LinkInvocation.TargetAppIdHeader, "stale" } });

    await invoker.AsyncUnaryCall(
      UnaryMethod(), null, options, "request");

    var unaryHeader = Assert.Single(inner.LastHeaders!, e => e.Key == LinkInvocation.TargetAppIdHeader);
    Assert.Equal(Target, unaryHeader.Value);
    Assert.Contains(inner.LastHeaders!, e => e.Key == CallerRequestId && e.Value == RequestId);

    invoker.AsyncServerStreamingCall(StreamingMethod(), null, options, "request");
    var streamingHeader = Assert.Single(inner.LastHeaders!, e => e.Key == LinkInvocation.TargetAppIdHeader);
    Assert.Equal(Target, streamingHeader.Value);
    Assert.Equal(1, inner.StreamingCalls);
  }

  [Fact]
  public async Task Forwarded_invoker_keeps_exactly_one_streaming_header_and_adds_no_dapr_app_id()
  {
    var inner = new RecordingInvoker();
    var outer = new DaprStreamCallInvoker(new LinkTargetCallInvoker(inner, Target));
    var options = new CallOptions(new Metadata { { LinkInvocation.TargetAppIdHeader, Target } });

    outer.AsyncDuplexStreamingCall(DuplexMethod(), null, options);

    Assert.Equal(Target, inner.LastHeaders!.Single(e => e.Key == LinkInvocation.TargetAppIdHeader).Value);
    Assert.Equal("true", inner.LastHeaders!.Single(e => e.Key == DaprInvocation.StreamHeader).Value);
    Assert.DoesNotContain(inner.LastHeaders!, e => e.Key == DaprInvocation.AppIdHeader);
  }

  [Fact]
  public void Cross_contour_metadata_keeps_only_allowed_headers_and_rebuilds_bound_fields()
  {
    var source = new Metadata
    {
      { CallerRequestId, RequestId },
      { "Authorization", "Bearer secret" },
      { DaprInvocation.AppIdHeader, "vmsfs-east" },
      { DaprInvocation.StreamHeader, "true" },
      { DaprAppToken.HeaderName, "token" },
      { "x-vms-other", "value" },
    };

    var metadata = LinkInvocation.BuildCrossContourMetadata(source, Server, Session);

    Assert.Contains(metadata, e => e.Key == CallerRequestId && e.Value == RequestId);
    Assert.Equal(Server, LinkInvocation.GetSingle(metadata, LinkInvocation.TargetServerIdHeader));
    Assert.Equal(Session, LinkInvocation.GetSingle(metadata, LinkInvocation.SessionHeader));
    Assert.DoesNotContain(metadata, e => e.Key.Equals("Authorization", StringComparison.OrdinalIgnoreCase));
    Assert.DoesNotContain(metadata, e => e.Key.Equals(DaprInvocation.AppIdHeader, StringComparison.OrdinalIgnoreCase));
    Assert.DoesNotContain(metadata, e => e.Key.Equals(DaprInvocation.StreamHeader, StringComparison.OrdinalIgnoreCase));
    Assert.DoesNotContain(metadata, e => e.Key.Equals(DaprAppToken.HeaderName, StringComparison.OrdinalIgnoreCase));
    Assert.DoesNotContain(metadata, e => e.Key.Equals("x-vms-other", StringComparison.OrdinalIgnoreCase));
  }

  [Fact]
  public void Duplicate_or_empty_link_metadata_is_rejected()
  {
    var duplicate = new Metadata
    {
      { LinkInvocation.SessionHeader, Session },
      { LinkInvocation.SessionHeader, "session-2" },
    };
    var empty = new Metadata { { LinkInvocation.SessionHeader, "" } };

    Assert.Throws<RpcException>(() => LinkInvocation.GetSingle(duplicate, LinkInvocation.SessionHeader));
    Assert.Throws<RpcException>(() => LinkInvocation.GetSingle(empty, LinkInvocation.SessionHeader));
  }

  [Fact]
  public void Invoker_factory_forwards_only_linked_app_ids_and_caches_each_invoker()
  {
    var factory = new DaprServiceInvokerFactory(Forward, [Target, "vmsonvif-east"]);

    var first = factory.Get(Target);
    var second = factory.Get(Target);
    var direct = factory.Get("vmscfg");

    Assert.Same(first, second);
    Assert.IsType<LinkTargetCallInvoker>(first);
    Assert.IsNotType<LinkTargetCallInvoker>(direct);
  }

  [Fact]
  public void Invoker_factory_fails_when_the_forwarding_configuration_is_half_set()
  {
    Assert.Throws<InvalidOperationException>(() => new DaprServiceInvokerFactory(null, [Target]));
  }

  private static Method<string, string> UnaryMethod() =>
    new(MethodType.Unary, "vms.fs.FsService", "GetFsActivity", Marshallers.StringMarshaller, Marshallers.StringMarshaller);

  private static Method<string, string> StreamingMethod() =>
    new(MethodType.ServerStreaming, "vms.fs.FsService", "ReadArchiveTs", Marshallers.StringMarshaller, Marshallers.StringMarshaller);

  private static Method<string, string> DuplexMethod() =>
    new(MethodType.DuplexStreaming, "vms.link.LinkControl", "OpenSession", Marshallers.StringMarshaller, Marshallers.StringMarshaller);
}
