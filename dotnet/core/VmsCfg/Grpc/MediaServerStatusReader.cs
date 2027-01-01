using System.Text.Json;
using Dapr.Client;
using VmsJournal;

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
  DaprClient daprClient,
  VmsCfgBusSettings busSettings,
  ILogger logger,
  NodeStateStorage? nodeState = null)
{
  public const string Unknown = "unknown";

  public async Task<string> ReadAsync(string serverId, CancellationToken ct)
  {
    if (nodeState is not null)
    {
      try
      {
        var row = await nodeState.ReadLatestProjectionAsync(
          StateKinds.MediaServerHeartbeat,
          StateKeys.MediaServerHeartbeat(serverId), ct);
        if (row is not null)
        {
          return NodeStateCollector.IsHeartbeatFreshAt(DateTime.UtcNow, row.ReceivedAt)
            ? ParseStatus(row.Payload)
            : Unknown;
        }
      }
      catch (OperationCanceledException) when (ct.IsCancellationRequested)
      {
        throw;
      }
      catch (Exception ex)
      {
        logger.LogWarning(
          ex, "Reading the projected heartbeat of media server '{ServerId}' failed; reporting it unknown",
          serverId);
        return Unknown;
      }
    }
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

  private static string ParseStatus(byte[] payload)
  {
    try
    {
      using var doc = JsonDocument.Parse(payload);
      return doc.RootElement.ValueKind switch
      {
        JsonValueKind.String => doc.RootElement.GetString() ?? Unknown,
        JsonValueKind.Object when doc.RootElement.TryGetProperty("status", out var status) &&
          status.ValueKind == JsonValueKind.String => status.GetString() ?? Unknown,
        _ => Unknown,
      };
    }
    catch (JsonException)
    {
      return Unknown;
    }
  }
}
