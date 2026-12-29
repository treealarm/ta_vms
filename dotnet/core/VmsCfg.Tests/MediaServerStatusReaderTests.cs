using Dapr.Client;
using Microsoft.Extensions.Logging.Abstractions;

namespace VmsCfg.Tests;

public sealed class MediaServerStatusReaderTests
{
  private const string ServerId = "vms";
  private const string Unknown = "unknown";

  [Fact]
  public async Task StateStoreFailureIsUnknownNotOffline()
  {
    // Nothing listens on this endpoint: GetStateAsync throws, which must not become "offline".
    var dapr = new DaprClientBuilder().UseHttpEndpoint("http://127.0.0.1:1").Build();
    var reader = new MediaServerStatusReader(
      dapr, new VmsCfgBusSettings("orderpubsub", "statestore"),
      NullLogger.Instance);

    var status = await reader.ReadAsync(ServerId, CancellationToken.None);

    Assert.Equal(Unknown, status);
  }

  [Fact]
  public async Task CancellationOfTheCallerIsNotSwallowedAsUnknown()
  {
    var dapr = new DaprClientBuilder().UseHttpEndpoint("http://127.0.0.1:1").Build();
    var reader = new MediaServerStatusReader(
      dapr, new VmsCfgBusSettings("orderpubsub", "statestore"),
      NullLogger.Instance);
    using var cts = new CancellationTokenSource();
    cts.Cancel();

    await Assert.ThrowsAnyAsync<OperationCanceledException>(
      () => reader.ReadAsync(ServerId, cts.Token));
  }
}
