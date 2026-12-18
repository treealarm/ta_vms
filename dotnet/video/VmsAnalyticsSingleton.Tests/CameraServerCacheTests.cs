using Grpc.Core;
using Microsoft.Extensions.Logging.Abstractions;
using Vms.Cfg;

namespace VmsAnalyticsSingleton.Tests;

// device-config-changed is the only invalidation signal for this cache, so an empty device_ids
// event (a MediaMTX row edited, a node enrolled or removed) has to drop every cached camera, and a
// named event only the cameras it names.
public class CameraServerCacheTests
{
  private const string CameraA = "camera-a";
  private const string CameraB = "camera-b";
  private const string ServerA = "server-a";
  private const string ServerB = "server-b";

  private sealed class FakeCfg : CfgService.CfgServiceClient
  {
    private int _calls;
    public int Calls => Volatile.Read(ref _calls);
    public Dictionary<string, string> Servers { get; } = new(StringComparer.Ordinal)
    {
      [CameraA] = ServerA,
      [CameraB] = ServerB,
    };

    public override AsyncUnaryCall<GetDeviceResponse> GetDeviceAsync(
      GetDeviceRequest request, CallOptions options)
    {
      Interlocked.Increment(ref _calls);
      var response = Servers.TryGetValue(request.Id, out var server)
        ? new GetDeviceResponse
        {
          Found = true,
          Device = new Device
          {
            Summary = new DeviceSummary { Id = request.Id, ContainerId = server },
            Camera = new CameraSetup { CameraId = request.Id, ServerId = server },
          },
        }
        : new GetDeviceResponse { Found = false };
      return new AsyncUnaryCall<GetDeviceResponse>(
        Task.FromResult(response),
        Task.FromResult(new Metadata()),
        () => Status.DefaultSuccess,
        () => [],
        () => { });
    }
  }

  [Fact]
  public async Task AnEmptyInvalidationClearsEveryCameraAndANamedOneOnlyItsOwn()
  {
    var cfg = new FakeCfg();
    var cache = new CameraServerCache(cfg, NullLogger<CameraServerCache>.Instance);

    Assert.Equal(ServerA, await cache.GetServerIdAsync(CameraA, default));
    Assert.Equal(ServerB, await cache.GetServerIdAsync(CameraB, default));
    Assert.Equal(2, cfg.Calls);

    cache.Invalidate([CameraA]);
    Assert.Equal(ServerA, await cache.GetServerIdAsync(CameraA, default));
    Assert.Equal(ServerB, await cache.GetServerIdAsync(CameraB, default));
    Assert.Equal(3, cfg.Calls);

    cache.Invalidate([]);
    Assert.Equal(ServerA, await cache.GetServerIdAsync(CameraA, default));
    Assert.Equal(ServerB, await cache.GetServerIdAsync(CameraB, default));
    Assert.Equal(5, cfg.Calls);
  }
}
