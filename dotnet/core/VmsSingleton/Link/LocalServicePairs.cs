using Vms.Cfg;

namespace VmsSingleton.Link;

/// <summary>
/// Resolves the local Dapr app id for a service kind on this Node. The app id comes only from
/// this node's own MEDIA_SERVER_PAIRS entry — never from a target id supplied by the parent.
/// </summary>
public interface ILocalServiceResolver
{
  string ResolveAppId(string serviceKind);
}

public sealed class MediaServerPairResolver : ILocalServiceResolver
{
  private readonly IReadOnlyDictionary<string, string> _services;

  private MediaServerPairResolver(IReadOnlyDictionary<string, string> services) => _services = services;

  public static MediaServerPairResolver FromEnvironment(string serverId)
  {
    var raw = Environment.GetEnvironmentVariable("MEDIA_SERVER_PAIRS")
      ?? throw new InvalidOperationException("Required environment variable 'MEDIA_SERVER_PAIRS' is not set");
    return Parse(raw, serverId);
  }

  public static MediaServerPairResolver Parse(string raw, string serverId)
  {
    foreach (var entry in raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
    {
      var parts = entry.Split(':', StringSplitOptions.TrimEntries);
      if (parts.Length is < 4 or > 6 || parts.Take(4).Any(string.IsNullOrEmpty))
        throw new InvalidOperationException(
          $"Invalid MEDIA_SERVER_PAIRS entry '{entry}': expected server_id:fs_id:onvif_id:logger_id with optional :roi_id and :analytics_id");
      if (!string.Equals(parts[0], serverId, StringComparison.OrdinalIgnoreCase))
        continue;
      var services = new Dictionary<string, string>(StringComparer.Ordinal)
      {
        // The media server is addressed by the node's own server id in the old Dapr pairing.
        ["media"] = serverId,
        ["fs"] = parts[1],
        ["onvif"] = parts[2],
        ["logger"] = parts[3],
      };
      if (parts.Length >= 5 && !string.IsNullOrWhiteSpace(parts[4])) services["roi"] = parts[4];
      if (parts.Length == 6 && !string.IsNullOrWhiteSpace(parts[5])) services["analytics"] = parts[5];
      return new MediaServerPairResolver(services);
    }
    throw new InvalidOperationException(
      $"MEDIA_SERVER_PAIRS has no entry for this node '{serverId}'");
  }

  public string ResolveAppId(string serviceKind)
  {
    if (_services.TryGetValue(serviceKind, out var appId) && !string.IsNullOrWhiteSpace(appId))
      return appId;
    throw new InvalidOperationException(
      $"This node's MEDIA_SERVER_PAIRS entry has no '{serviceKind}' service");
  }
}

/// <summary>
/// Resolves a dynamic integration instance app id on this Node. The Site may name the app id over
/// the link, but the Node accepts it only when the applied local VmsCfg declares that instance
/// placed on this node; the app id is never taken on trust from the Site's membership document
/// alone. Placement comes from the applied node configuration, not from the adapter's first
/// heartbeat observation, so commands and health probes work before the adapter reports one.
/// </summary>
public interface ILocalIntegrationResolver
{
  Task<string> ResolveAppIdAsync(string appId, string serverId, CancellationToken ct);
}

public sealed class CfgLocalIntegrationResolver(CfgService.CfgServiceClient cfgClient)
  : ILocalIntegrationResolver
{
  public async Task<string> ResolveAppIdAsync(string appId, string serverId, CancellationToken ct)
  {
    if (string.IsNullOrWhiteSpace(appId))
      throw new InvalidOperationException("integration app id must not be empty");
    var integrations = await cfgClient.ListIntegrationsAsync(
      new ListIntegrationsRequest(), cancellationToken: ct);
    foreach (var summary in integrations.Integrations)
    {
      if (summary.Instances == 0)
        continue;
      var instances = await cfgClient.ListIntegrationInstancesAsync(
        new ListIntegrationInstancesRequest { IntegrationId = summary.IntegrationId },
        cancellationToken: ct);
      var match = instances.Instances.FirstOrDefault(i =>
        string.Equals(i.AppId, appId, StringComparison.OrdinalIgnoreCase));
      if (match is null)
        continue;
      if (!string.Equals(match.PlacementNode, serverId, StringComparison.OrdinalIgnoreCase))
        throw new InvalidOperationException(
          $"integration instance '{appId}' is placed on '{match.PlacementNode}', not on this node");
      return match.AppId;
    }
    throw new InvalidOperationException(
      $"integration instance '{appId}' is not placed on this node");
  }
}
