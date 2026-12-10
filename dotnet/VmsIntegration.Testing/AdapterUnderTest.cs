using Grpc.Net.Client;
using Microsoft.Extensions.Hosting;
using Vms.Integration;

namespace VmsIntegration.Testing;

// The adapter's own host plus a client pointed at it. The host is built by the adapter's test
// through its own factory, so this library never drags an adapter's Program.cs into itself.
public sealed class AdapterUnderTest : IAsyncDisposable
{
  private readonly IHost _host;
  private readonly GrpcChannel _channel;

  public DeviceIntegration.DeviceIntegrationClient Client { get; }

  private AdapterUnderTest(IHost host, GrpcChannel channel)
  {
    _host = host;
    _channel = channel;
    Client = new DeviceIntegration.DeviceIntegrationClient(channel);
  }

  // address is the adapter's gRPC endpoint, e.g. http://127.0.0.1:5153.
  public static async Task<AdapterUnderTest> StartAsync(IHost host, string address)
  {
    ArgumentNullException.ThrowIfNull(host);
    ArgumentException.ThrowIfNullOrEmpty(address);

    await host.StartAsync();
    var channel = GrpcChannel.ForAddress(address);
    return new AdapterUnderTest(host, channel);
  }

  public async ValueTask DisposeAsync()
  {
    _channel.Dispose();
    await _host.StopAsync();
    _host.Dispose();
  }
}
