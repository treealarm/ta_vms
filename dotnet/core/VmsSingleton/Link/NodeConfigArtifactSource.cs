using System.Runtime.CompilerServices;
using Vms.Cfg;

namespace VmsSingleton.Link;

/// <summary>
/// The Site's own VmsCfg API for node configuration artifacts. Only these two typed operations
/// are exposed to the link; the link never becomes a generic proxy to VmsCfg.
/// </summary>
public interface ILinkNodeConfigArtifactSource
{
  Task<Vms.Cfg.NodeConfigArtifactDescriptor> PrepareAsync(string serverId, CancellationToken ct);

  IAsyncEnumerable<Vms.Cfg.NodeConfigArtifactChunk> FetchAsync(
    string authorityId, string membershipId, string serverId, ulong generation, CancellationToken ct);
}

/// <summary>Site side: calls the local VmsCfg's PrepareNodeConfigArtifact / FetchNodeConfigArtifact.</summary>
public sealed class CfgLinkNodeConfigArtifactSource(CfgService.CfgServiceClient cfgClient)
  : ILinkNodeConfigArtifactSource
{
  public async Task<Vms.Cfg.NodeConfigArtifactDescriptor> PrepareAsync(string serverId, CancellationToken ct) =>
    await cfgClient.PrepareNodeConfigArtifactAsync(
      new PrepareNodeConfigArtifactRequest { ServerId = serverId }, cancellationToken: ct);

  public async IAsyncEnumerable<Vms.Cfg.NodeConfigArtifactChunk> FetchAsync(
    string authorityId, string membershipId, string serverId, ulong generation,
    [EnumeratorCancellation] CancellationToken ct)
  {
    using var call = cfgClient.FetchNodeConfigArtifact(
      new FetchNodeConfigArtifactRequest
      {
        AuthorityId = authorityId,
        MembershipId = membershipId,
        ServerId = serverId,
        Generation = generation,
      },
      cancellationToken: ct);
    while (await call.ResponseStream.MoveNext(ct))
      yield return call.ResponseStream.Current;
  }
}
