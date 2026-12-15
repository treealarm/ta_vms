using Grpc.Net.Client;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Vms.Cfg;

namespace VmsIntegration.Testing;

// A real gRPC endpoint over TestServer: the SDK talks to it through the ordinary client, so the
// contract tests exercise serialisation and metadata rather than a hand-written stub.
public sealed class FakeCfgHost : IDisposable
{
  private readonly TestServer _server;
  private readonly GrpcChannel _channel;

  public FakeCfgService Service { get; }
  public CfgService.CfgServiceClient Client { get; }

  private FakeCfgHost(TestServer server, GrpcChannel channel, FakeCfgService service)
  {
    _server = server;
    _channel = channel;
    Service = service;
    Client = new CfgService.CfgServiceClient(channel);
  }

  public static FakeCfgHost Start()
  {
    var service = new FakeCfgService();
    var server = new TestServer(new WebHostBuilder()
      .ConfigureServices(services =>
      {
        services.AddGrpc();
        services.AddSingleton(service);
      })
      .Configure(app =>
      {
        app.UseRouting();
        app.UseEndpoints(endpoints => endpoints.MapGrpcService<FakeCfgService>());
      }));

    var channel = GrpcChannel.ForAddress(
      server.BaseAddress,
      new GrpcChannelOptions { HttpHandler = server.CreateHandler() });

    return new FakeCfgHost(server, channel, service);
  }

  public void Dispose()
  {
    _channel.Dispose();
    _server.Dispose();
  }
}
