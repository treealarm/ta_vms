using Vms.Cfg;

namespace VmsSingleton.Link;

/// <summary>
/// The declarative generation this side knows for an addressable node server_id: on the Site it
/// is the current desired generation stored in VmsCfg and bumped in the same transaction as every
/// affecting declaration write; on the Node it is the generation of the applied Site slice.
/// </summary>
public interface ILinkConfigGeneration
{
  Task<ulong> GetNodeGenerationAsync(string serverId, CancellationToken ct);
}

/// <summary>Site side: asks the Site's local VmsCfg for the node's current generation.</summary>
public sealed class CfgLinkConfigGeneration(CfgService.CfgServiceClient cfgClient) : ILinkConfigGeneration
{
  public async Task<ulong> GetNodeGenerationAsync(string serverId, CancellationToken ct)
  {
    var response = await cfgClient.GetNodeConfigGenerationAsync(
      new NodeConfigGenerationRequest { ServerId = serverId }, cancellationToken: ct);
    return response.Generation;
  }
}

/// <summary>Fixed generation for transport tests and the Node before slice application is wired.</summary>
public sealed class StaticLinkConfigGeneration(ulong generation = 0) : ILinkConfigGeneration
{
  public Task<ulong> GetNodeGenerationAsync(string serverId, CancellationToken ct) =>
    Task.FromResult(generation);
}
