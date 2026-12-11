using Grpc.Core;

namespace VmsBacnet.Tests;

/// <summary>A minimal call context for the service tests: a cancellation token nothing cancels.</summary>
internal sealed class TestCallContext : ServerCallContext
{
  public static readonly TestCallContext Instance = new();

  protected override string MethodCore => "test";
  protected override string HostCore => "localhost";
  protected override string PeerCore => "ipv4:127.0.0.1:0";
  protected override DateTime DeadlineCore => DateTime.MaxValue;
  protected override Metadata RequestHeadersCore { get; } = new();
  protected override CancellationToken CancellationTokenCore => CancellationToken.None;
  protected override Metadata ResponseTrailersCore { get; } = new();
  protected override Status StatusCore { get; set; }
  protected override WriteOptions? WriteOptionsCore { get; set; }
  protected override AuthContext AuthContextCore => null!;

  protected override ContextPropagationToken CreatePropagationTokenCore(
    ContextPropagationOptions? options) => throw new NotSupportedException();

  protected override Task WriteResponseHeadersAsyncCore(Metadata responseHeaders) =>
    Task.CompletedTask;
}
