using System.Text;
using Grpc.Core;
using VmsLog;

namespace web_srv.Tests;

public sealed class DaprInvocationTests
{
  private static readonly Method<string, string> ServerStreaming =
    new(MethodType.ServerStreaming, "probe.Service", "Read", Marshallers.StringMarshaller, Marshallers.StringMarshaller);
  private static readonly Method<string, string> Unary =
    new(MethodType.Unary, "probe.Service", "Get", Marshallers.StringMarshaller, Marshallers.StringMarshaller);

  private sealed class RecordingInvoker : CallInvoker
  {
    public CallOptions? LastStreamOptions { get; private set; }
    public CallOptions? LastUnaryOptions { get; private set; }
    public int Calls { get; private set; }

    private static AsyncServerStreamingCall<string> EmptyStream() =>
      new(new EmptyStreamReader<string>(), Task.FromResult(new Metadata()),
        () => Status.DefaultSuccess, () => new Metadata(), () => { });

    private sealed class EmptyStreamReader<T> : IAsyncStreamReader<T>
    {
      public T Current => default!;
      public Task<bool> MoveNext(CancellationToken cancellationToken) => Task.FromResult(false);
    }

    public override AsyncUnaryCall<TResponse> AsyncUnaryCall<TRequest, TResponse>(
      Method<TRequest, TResponse> method, string? host, CallOptions options, TRequest request)
    {
      Calls++;
      LastUnaryOptions = options;
      return new AsyncUnaryCall<TResponse>(Task.FromResult(default(TResponse)!),
        Task.FromResult(new Metadata()), () => Status.DefaultSuccess, () => new Metadata(), () => { });
    }

    public override TResponse BlockingUnaryCall<TRequest, TResponse>(
      Method<TRequest, TResponse> method, string? host, CallOptions options, TRequest request) =>
      throw new NotSupportedException();

    public override AsyncServerStreamingCall<TResponse> AsyncServerStreamingCall<TRequest, TResponse>(
      Method<TRequest, TResponse> method, string? host, CallOptions options, TRequest request)
    {
      Calls++;
      LastStreamOptions = options;
      return (AsyncServerStreamingCall<TResponse>)(object)EmptyStream();
    }

    public override AsyncClientStreamingCall<TRequest, TResponse> AsyncClientStreamingCall<TRequest, TResponse>(
      Method<TRequest, TResponse> method, string? host, CallOptions options) =>
      throw new NotSupportedException();

    public override AsyncDuplexStreamingCall<TRequest, TResponse> AsyncDuplexStreamingCall<TRequest, TResponse>(
      Method<TRequest, TResponse> method, string? host, CallOptions options) =>
      throw new NotSupportedException();
  }

  [Fact]
  public void Create_invoker_builds_the_dapr_wrapper_once()
  {
    var invoker = DaprInvocation.CreateInvoker("vmssingleton");

    Assert.NotNull(invoker);
  }

  [Fact]
  public void Streaming_calls_carry_exactly_one_dapr_stream_header()
  {
    var inner = new RecordingInvoker();
    var invoker = new DaprStreamCallInvoker(inner);
    var callerMetadata = new Metadata { { "x-caller", "kept" }, { "dapr-stream", "false" } };

    using var call = invoker.AsyncServerStreamingCall(
      ServerStreaming, null, new CallOptions(headers: callerMetadata), "request");

    var headers = inner.LastStreamOptions!.Value.Headers!.ToList();
    Assert.Single(headers, e => e.Key == DaprInvocation.StreamHeader);
    Assert.Equal("true", headers.Single(e => e.Key == DaprInvocation.StreamHeader).Value);
    Assert.Equal("kept", headers.Single(e => e.Key == "x-caller").Value);
    // dapr-app-id is the SDK interceptor's job; the wrapper must not add a second one itself.
    Assert.DoesNotContain(headers, e => e.Key == DaprInvocation.AppIdHeader);
  }

  [Fact]
  public void Unary_calls_are_passed_through_without_stream_metadata()
  {
    var inner = new RecordingInvoker();
    var invoker = new DaprStreamCallInvoker(inner);

    using var call = invoker.AsyncUnaryCall(Unary, null, new CallOptions(), "request");

    Assert.True(inner.LastUnaryOptions.HasValue);
    var headers = inner.LastUnaryOptions!.Value.Headers;
    Assert.True(headers is null || !headers.Any(e => e.Key == DaprInvocation.StreamHeader));
  }
}
