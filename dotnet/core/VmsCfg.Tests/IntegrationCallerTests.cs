using Grpc.Core;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Vms.Cfg;

namespace VmsCfg.Tests;

// Registration and heartbeat name an adapter. The sidecar's header is the identity; app_id in
// the body is only an assertion compared with it.
public class IntegrationCallerTests
{
  private const string RequestedAppId = "vmstestsensor";
  private const string OtherAppId = "another-adapter";

  [Fact]
  public void ACallerHeaderIsRequired()
  {
    var error = Assert.Throws<RpcException>(() =>
      IntegrationCaller.FromContext(new FakeServerCallContext([])));

    Assert.Equal(StatusCode.PermissionDenied, error.StatusCode);
  }

  [Fact]
  public void DuplicateCallerHeadersAreDenied()
  {
    var headers = new Metadata
    {
      { IntegrationCaller.MetadataKey, "vmstestsensor" },
      { IntegrationCaller.MetadataKey, "vmstestsensor" },
    };

    var error = Assert.Throws<RpcException>(() =>
      IntegrationCaller.FromContext(new FakeServerCallContext(headers)));

    Assert.Equal(StatusCode.PermissionDenied, error.StatusCode);
  }

  [Fact]
  public void ASingleCallerHeaderIsReturned()
  {
    var headers = new Metadata { { IntegrationCaller.MetadataKey, "vmstestsensor" } };

    Assert.Equal(
      "vmstestsensor",
      IntegrationCaller.FromContext(new FakeServerCallContext(headers)));
  }

  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public async Task TheCallerMustMatchTheRequestedAppId(bool nodeProfile)
  {
    await using var source = new NpgsqlDataSourceBuilder(
      "Host=localhost;Database=none;Username=none;Password=none").Build();
    var registry = new IntegrationRegistry(
      source,
      new PooledDbContextFactory<VmsCfgDbContext>(
        new DbContextOptionsBuilder<VmsCfgDbContext>().UseNpgsql(source).Options),
      NullLogger<IntegrationRegistry>.Instance,
      nodeProfile ? DeploymentProfile.FromRole("node", null) : null);

    var request = new RegisterIntegrationRequest
    {
      IntegrationId = "test",
      AppId = RequestedAppId,
      ApiVersion = 1,
      Version = "0.1.0",
      ManifestJson = "{}",
    };

    var error = await Assert.ThrowsAsync<RpcException>(() =>
      registry.RegisterAsync(request, OtherAppId, CancellationToken.None));

    Assert.Equal(StatusCode.PermissionDenied, error.StatusCode);
  }

  private sealed class FakeServerCallContext(Metadata headers) : ServerCallContext
  {
    protected override string MethodCore => "test";
    protected override string HostCore => "localhost";
    protected override string PeerCore => "ipv4:127.0.0.1:1";
    protected override DateTime DeadlineCore => DateTime.MaxValue;
    protected override Metadata RequestHeadersCore => headers;
    protected override CancellationToken CancellationTokenCore => default;
    protected override Metadata ResponseTrailersCore { get; } = [];
    protected override Status StatusCore { get; set; }
    protected override WriteOptions? WriteOptionsCore { get; set; }
    protected override AuthContext AuthContextCore => null!;

    protected override ContextPropagationToken CreatePropagationTokenCore(
      ContextPropagationOptions? options) => null!;

    protected override Task WriteResponseHeadersAsyncCore(Metadata responseHeaders) =>
      Task.CompletedTask;
  }
}
