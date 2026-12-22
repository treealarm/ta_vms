using Vms.Analytics;

namespace VmsSingleton;

// VmsAnalyticsSingleton's part of a device's history: detection rows, their embeddings and crop
// files. The watch check, processing-gate wait and file-before-row ordering live there; this is
// only the call.
public sealed class AnalyticsDeviceHistoryOwner(
  VmsAnalyticsService.VmsAnalyticsServiceClient analytics) : IDeviceHistoryOwner
{
  private static readonly TimeSpan CallTimeout = TimeSpan.FromSeconds(15);

  public string Name => "analytics";

  public async Task<bool> PurgeBatchAsync(
    string kind, string id, int batchSize, CancellationToken ct)
  {
    var response = await analytics.PurgeDeviceHistoryBatchAsync(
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
