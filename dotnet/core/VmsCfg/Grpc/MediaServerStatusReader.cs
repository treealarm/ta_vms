using Dapr.Client;

namespace VmsCfg;

/// <summary>
/// Reads a media server node's heartbeat status from the shared state store.
/// </summary>
/// <remarks>
/// No heartbeat is "unknown", not "offline": until plan 47g adds heartbeats, claiming a node is
/// offline would invent a fact nothing measured. A state store failure is also "unknown" and
/// logged — it is a fault, but it is not evidence the node is down.
/// </remarks>
public sealed class MediaServerStatusReader(
  DaprClient daprClient, VmsCfgBusSettings busSettings, ILogger logger)
{
  public const string Unknown = "unknown";

  public async Task<string> ReadAsync(string serverId, CancellationToken ct)
  {
    try
    {
      return await daprClient.GetStateAsync<string>(
        busSettings.StateStoreName, $"ms-status-{serverId}", cancellationToken: ct) ?? Unknown;
    }
    catch (OperationCanceledException) when (ct.IsCancellationRequested)
    {
      throw;
    }
    catch (Exception ex)
    {
      logger.LogWarning(
        ex, "Reading the heartbeat of media server '{ServerId}' failed; reporting it unknown", serverId);
      return Unknown;
    }
  }
}
