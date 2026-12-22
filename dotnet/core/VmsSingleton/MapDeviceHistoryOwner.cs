using Vms.Map;

namespace VmsSingleton;

// VmsMap's part of a device's history: journal rows and props, closed alarms, device_info and the
// history subject. The batch transaction and the barrier live in VmsMap; this is only the call.
public sealed class MapDeviceHistoryOwner(MapService.MapServiceClient map) : IDeviceHistoryOwner
{
  private static readonly TimeSpan CallTimeout = TimeSpan.FromSeconds(10);

  public string Name => "map";

  public async Task<bool> PurgeBatchAsync(
    string kind, string id, int batchSize, CancellationToken ct)
  {
    var response = await map.PurgeDeviceHistoryBatchAsync(
      new PurgeDeviceHistoryBatchRequest
      {
        SourceKind = kind,
        SourceId = id,
        BatchSize = batchSize,
      },
      deadline: DateTime.UtcNow.Add(CallTimeout),
      cancellationToken: ct);
    return response.Remaining;
  }
}
