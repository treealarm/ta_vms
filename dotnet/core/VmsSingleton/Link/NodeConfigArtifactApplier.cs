using Google.Protobuf;
using Vms.Cfg;

namespace VmsSingleton.Link;

/// <summary>Result of the local apply RPC: the outcome reported by the Node's own VmsCfg.</summary>
public sealed record NodeConfigApplyResult(
  string Outcome, string ServerId, ulong Generation, string Sha256);

/// <summary>Node side: hands one complete staged artifact to the Node's local VmsCfg.</summary>
public interface ILinkNodeConfigApplier
{
  Task<NodeConfigApplyResult> ApplyAsync(
    NodeConfigArtifactAssembly assembly, ulong sessionNumber, CancellationToken ct);
}

/// <summary>
/// Streams a complete staged artifact to the local VmsCfg's narrow ApplyNodeConfigArtifact RPC:
/// the frozen descriptor and link session number first, then the ciphertext in chunks of at most
/// 1 MiB. The private key and the database stay inside VmsCfg; this process never reports a
/// download as applied, it re-reads the local generation after the call.
/// </summary>
public sealed class CfgLinkNodeConfigApplier(CfgService.CfgServiceClient cfgClient)
  : ILinkNodeConfigApplier
{
  public async Task<NodeConfigApplyResult> ApplyAsync(
    NodeConfigArtifactAssembly assembly, ulong sessionNumber, CancellationToken ct)
  {
    using var call = cfgClient.ApplyNodeConfigArtifact(cancellationToken: ct);
    await call.RequestStream.WriteAsync(new ApplyNodeConfigArtifactRequest
    {
      Header = new ApplyNodeConfigArtifactHeader
      {
        Artifact = NodeConfigArtifactRules.ToCfg(assembly.Descriptor),
        SessionNumber = sessionNumber,
      },
    }, ct);
    var ciphertext = assembly.Ciphertext;
    for (var offset = 0; offset < ciphertext.Length;)
    {
      var count = Math.Min(NodeConfigArtifactRules.MaxChunkBytes, ciphertext.Length - offset);
      await call.RequestStream.WriteAsync(new ApplyNodeConfigArtifactRequest
      {
        Chunk = new NodeConfigArtifactChunk
        {
          Data = ByteString.CopyFrom(ciphertext, offset, count),
          Offset = (ulong)offset,
          TotalLength = (ulong)ciphertext.Length,
        },
      }, ct);
      offset += count;
    }
    await call.RequestStream.CompleteAsync();
    var response = await call.ResponseAsync;
    return new NodeConfigApplyResult(
      response.Outcome, response.ServerId, response.Generation, response.Sha256);
  }
}
