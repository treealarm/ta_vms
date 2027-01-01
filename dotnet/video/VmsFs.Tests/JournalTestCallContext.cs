using Grpc.Core;

namespace VmsFs.Tests;

internal sealed class JournalTestCallContext : ServerCallContext
{
  protected override string MethodCore => "test";
  protected override string HostCore => "localhost";
  protected override string PeerCore => "peer";
  protected override DateTime DeadlineCore => DateTime.UtcNow.AddMinutes(1);
  protected override Metadata RequestHeadersCore => [];
  protected override CancellationToken CancellationTokenCore => CancellationToken.None;
  protected override Metadata ResponseTrailersCore => [];
  protected override Status StatusCore { get; set; }
  protected override WriteOptions? WriteOptionsCore { get; set; }
  protected override AuthContext AuthContextCore => null!;

  protected override ContextPropagationToken CreatePropagationTokenCore(
    ContextPropagationOptions? options) => throw new NotSupportedException();

  protected override Task WriteResponseHeadersAsyncCore(Metadata responseHeaders) =>
    Task.CompletedTask;
}
