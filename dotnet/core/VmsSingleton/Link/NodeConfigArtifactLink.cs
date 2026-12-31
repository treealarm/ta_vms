using Vms.Link;

namespace VmsSingleton.Link;

public sealed class NodeConfigArtifactStagingLimitException(string message) : InvalidOperationException(message);

public sealed class NodeConfigArtifactInvalidException(string message) : InvalidOperationException(message);

/// <summary>
/// Bounds and validation shared by both ends of the node configuration artifact transfer:
/// at most 1 MiB per part, a staging limit checked before any buffer is allocated, contiguous
/// offsets, and a final length equal to the descriptor's ciphertext_length.
/// </summary>
public static class NodeConfigArtifactRules
{
  public const int MaxChunkBytes = 1024 * 1024;
  public const long DefaultStagingLimitBytes = 64L * 1024 * 1024;

  public static LinkNodeConfigArtifactDescriptor ToLink(Vms.Cfg.NodeConfigArtifactDescriptor descriptor) => new()
  {
    AuthorityId = descriptor.AuthorityId,
    MembershipId = descriptor.MembershipId,
    ServerId = descriptor.ServerId,
    Generation = descriptor.Generation,
    SchemaVersion = descriptor.SchemaVersion,
    Length = descriptor.Length,
    Sha256 = descriptor.Sha256,
    WrappedKey = descriptor.WrappedKey,
    Nonce = descriptor.Nonce,
    CiphertextLength = descriptor.CiphertextLength,
  };

  public static Vms.Cfg.NodeConfigArtifactDescriptor ToCfg(LinkNodeConfigArtifactDescriptor descriptor) => new()
  {
    AuthorityId = descriptor.AuthorityId,
    MembershipId = descriptor.MembershipId,
    ServerId = descriptor.ServerId,
    Generation = descriptor.Generation,
    SchemaVersion = descriptor.SchemaVersion,
    Length = descriptor.Length,
    Sha256 = descriptor.Sha256,
    WrappedKey = descriptor.WrappedKey,
    Nonce = descriptor.Nonce,
    CiphertextLength = descriptor.CiphertextLength,
  };

  public static bool SameDescriptor(
    LinkNodeConfigArtifactDescriptor left, LinkNodeConfigArtifactDescriptor right) =>
    string.Equals(left.AuthorityId, right.AuthorityId, StringComparison.Ordinal) &&
    string.Equals(left.MembershipId, right.MembershipId, StringComparison.Ordinal) &&
    string.Equals(left.ServerId, right.ServerId, StringComparison.Ordinal) &&
    left.Generation == right.Generation &&
    left.SchemaVersion == right.SchemaVersion &&
    left.Length == right.Length &&
    string.Equals(left.Sha256, right.Sha256, StringComparison.Ordinal) &&
    left.WrappedKey.Equals(right.WrappedKey) &&
    left.Nonce.Equals(right.Nonce) &&
    left.CiphertextLength == right.CiphertextLength;

  public static void ValidateScope(
    LinkNodeConfigArtifactDescriptor descriptor, string authorityId, LinkMember member)
  {
    if (!string.Equals(descriptor.AuthorityId, authorityId, StringComparison.Ordinal) ||
        !string.Equals(descriptor.MembershipId, member.MembershipId, StringComparison.Ordinal) ||
        !string.Equals(descriptor.ServerId, member.ServerId, StringComparison.Ordinal))
      throw new NodeConfigArtifactInvalidException(
        "node config artifact descriptor is outside this membership scope");
  }

  /// <summary>Everything the Node checks before it reserves staging bytes or allocates a buffer.</summary>
  public static void ValidateDescriptor(
    LinkNodeConfigArtifactDescriptor descriptor,
    string authorityId,
    LinkMember member,
    long stagingLimitBytes)
  {
    ValidateScope(descriptor, authorityId, member);
    if (descriptor.Generation == 0)
      throw new NodeConfigArtifactInvalidException("node config artifact generation is missing");
    if (descriptor.SchemaVersion == 0)
      throw new NodeConfigArtifactInvalidException("node config artifact schema version is missing");
    if (descriptor.Length == 0)
      throw new NodeConfigArtifactInvalidException("node config artifact length is missing");
    if (string.IsNullOrWhiteSpace(descriptor.Sha256) || descriptor.Sha256.Length != 64)
      throw new NodeConfigArtifactInvalidException("node config artifact sha256 is not a SHA-256 digest");
    if (descriptor.WrappedKey.IsEmpty || descriptor.Nonce.IsEmpty)
      throw new NodeConfigArtifactInvalidException("node config artifact key material is missing");
    if (descriptor.CiphertextLength == 0)
      throw new NodeConfigArtifactInvalidException("node config artifact ciphertext length is missing");
    if (descriptor.CiphertextLength > (ulong)stagingLimitBytes || descriptor.CiphertextLength > int.MaxValue)
      throw new NodeConfigArtifactStagingLimitException(
        $"node config artifact needs {descriptor.CiphertextLength} staging bytes but the limit is {stagingLimitBytes}");
  }

  public static void ValidateChunk(
    LinkNodeConfigArtifactChunk chunk, ulong received, ulong expectedTotalLength)
  {
    if (chunk.Data.IsEmpty || chunk.Data.Length > MaxChunkBytes)
      throw new NodeConfigArtifactInvalidException(
        $"node config artifact chunk length {chunk.Data.Length} is outside 1..{MaxChunkBytes}");
    if (chunk.Offset != received)
      throw new NodeConfigArtifactInvalidException(
        $"node config artifact chunk offset {chunk.Offset} does not follow {received}");
    if (chunk.TotalLength != expectedTotalLength)
      throw new NodeConfigArtifactInvalidException(
        $"node config artifact chunk total length {chunk.TotalLength} does not match descriptor {expectedTotalLength}");
    if (received + (ulong)chunk.Data.Length > expectedTotalLength)
      throw new NodeConfigArtifactInvalidException(
        $"node config artifact exceeds its declared ciphertext length {expectedTotalLength}");
  }

  public static void CopyChunk(LinkNodeConfigArtifactChunk chunk, byte[] buffer, ulong offset)
  {
    chunk.Data.Span.CopyTo(buffer.AsSpan((int)offset, chunk.Data.Length));
  }
}
