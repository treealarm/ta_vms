using Vms.Link;

namespace VmsSingleton.Link;

/// <summary>One complete, verified artifact received over the link: the frozen descriptor and the
/// exact ciphertext bytes it describes.</summary>
public sealed record NodeConfigArtifactAssembly(
  LinkNodeConfigArtifactDescriptor Descriptor, byte[] Ciphertext);

/// <summary>
/// Node-side staging of node configuration artifacts received over the link. A download reserves
/// its declared ciphertext length before the buffer is allocated, so concurrent assemblies cannot
/// exceed the limit together. Only a fully received assembly is published; an aborted or
/// superseded one is discarded and its reservation released.
/// </summary>
public sealed class NodeConfigArtifactStaging(long capacityBytes = NodeConfigArtifactRules.DefaultStagingLimitBytes)
{
  private sealed class Reservation(NodeConfigArtifactStaging owner, long bytes) : IDisposable
  {
    private int _released;

    public void Dispose()
    {
      if (Interlocked.Exchange(ref _released, 1) != 0)
        return;
      Interlocked.Add(ref owner._reserved, -bytes);
    }
  }

  private readonly object _gate = new();
  private long _reserved;
  private NodeConfigArtifactAssembly? _latest;

  public long CapacityBytes { get; } =
    capacityBytes > 0
      ? capacityBytes
      : throw new ArgumentOutOfRangeException(nameof(capacityBytes), "staging limit must be positive");

  public long AvailableBytes => CapacityBytes - Interlocked.Read(ref _reserved);

  public NodeConfigArtifactAssembly? Latest
  {
    get { lock (_gate) return _latest; }
  }

  public IDisposable Reserve(long bytes)
  {
    if (bytes < 0)
      throw new ArgumentOutOfRangeException(nameof(bytes));
    if (bytes > CapacityBytes)
      throw new NodeConfigArtifactStagingLimitException(
        $"node config artifact needs {bytes} staging bytes but the limit is {CapacityBytes}");
    var current = Interlocked.Add(ref _reserved, bytes);
    if (current > CapacityBytes)
    {
      Interlocked.Add(ref _reserved, -bytes);
      throw new NodeConfigArtifactStagingLimitException(
        $"node config artifact needs {bytes} staging bytes but only {CapacityBytes - (current - bytes)} are free");
    }
    return new Reservation(this, bytes);
  }

  internal void Complete(LinkNodeConfigArtifactDescriptor descriptor, byte[] ciphertext)
  {
    if ((ulong)ciphertext.Length != descriptor.CiphertextLength)
      throw new NodeConfigArtifactInvalidException(
        $"staged artifact length {ciphertext.Length} does not match descriptor {descriptor.CiphertextLength}");
    lock (_gate) _latest = new NodeConfigArtifactAssembly(descriptor, ciphertext);
  }
}
