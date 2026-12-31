using System.Text.Json;

namespace VmsCfg;

/// <summary>One VmsCfg-side dependency version handed to VmsMap when building a node slice.</summary>
public sealed record MapInputVersion(string Name, string Version);

/// <summary>Descriptor of an immutable executable map slice published by VmsMap.</summary>
public sealed record MapExecutableSliceInfo(
  string ServerId,
  ulong Revision,
  IReadOnlyList<MapInputVersion> InputVersions,
  long Length,
  string Sha256);

/// <summary>One part of the encrypted/opaque executable map slice bytes; parts are at most 1 MiB.</summary>
public sealed record MapExecutableSlicePart(long Offset, long TotalLength, byte[] Data);

/// <summary>
/// The VmsMap API used by the Site assembly: ask for the executable slice for a node and the
/// VmsCfg input versions it must be built for, then fetch that exact immutable revision in parts.
/// Implementations are the VmsMap gRPC client in production and a revision fixture in tests.
/// </summary>
public interface IMapExecutableSliceSource
{
  Task<MapExecutableSliceInfo> GetSliceAsync(
    string serverId, IReadOnlyList<MapInputVersion> inputVersions, CancellationToken ct);

  IAsyncEnumerable<MapExecutableSlicePart> FetchAsync(
    string serverId, ulong revision, CancellationToken ct);
}

/// <summary>
/// The requested slice revision disappeared (a newer revision was published and old bytes were
/// pruned) while parts were being fetched; the assembly starts over and asks for the newer one.
/// </summary>
public sealed class MapSliceVersionMissingException(string message) : Exception(message);

/// <summary>Downloading a slice would exceed the free staging budget.</summary>
public sealed class MapSliceStagingBudgetExceededException(string message) : InvalidOperationException(message);

/// <summary>
/// The free staging budget shared by map-slice downloads. A download reserves its declared length
/// before the first part and releases the reservation when it ends, so concurrent assemblies
/// cannot exceed the budget together. The default is generous for a node's rules slice and is
/// replaced by the real free budget when the node staging budget is wired.
/// </summary>
public sealed class MapSliceStagingBudget
{
  public const long DefaultCapacityBytes = 64L * 1024 * 1024;

  private long _reserved;

  public MapSliceStagingBudget(long capacityBytes = DefaultCapacityBytes)
  {
    if (capacityBytes <= 0)
      throw new ArgumentOutOfRangeException(nameof(capacityBytes), "staging budget must be positive");
    CapacityBytes = capacityBytes;
  }

  public long CapacityBytes { get; }

  public long AvailableBytes => CapacityBytes - Interlocked.Read(ref _reserved);

  public IDisposable Reserve(long bytes)
  {
    if (bytes < 0)
      throw new ArgumentOutOfRangeException(nameof(bytes));
    if (bytes > CapacityBytes)
      throw new MapSliceStagingBudgetExceededException(
        $"Map slice needs {bytes} staging bytes but the budget is {CapacityBytes}");
    var current = Interlocked.Add(ref _reserved, bytes);
    if (current > CapacityBytes)
    {
      Interlocked.Add(ref _reserved, -bytes);
      throw new MapSliceStagingBudgetExceededException(
        $"Map slice needs {bytes} staging bytes but only {CapacityBytes - (current - bytes)} are free");
    }
    return new Reservation(this, bytes);
  }

  public static string CanonicalJson(IEnumerable<MapInputVersion> versions)
  {
    var normalized = versions
      .OrderBy(v => v.Name, StringComparer.Ordinal)
      .ThenBy(v => v.Version, StringComparer.Ordinal)
      .Select(v => new MapInputVersion(v.Name, v.Version))
      .ToList();
    return JsonSerializer.Serialize(normalized, CanonicalJsonOptions);
  }

  public static bool SameVersions(
    IReadOnlyList<MapInputVersion> left, IReadOnlyList<MapInputVersion> right)
  {
    var a = left.OrderBy(v => v.Name, StringComparer.Ordinal)
      .ThenBy(v => v.Version, StringComparer.Ordinal).ToList();
    var b = right.OrderBy(v => v.Name, StringComparer.Ordinal)
      .ThenBy(v => v.Version, StringComparer.Ordinal).ToList();
    if (a.Count != b.Count)
      return false;
    for (var i = 0; i < a.Count; i++)
    {
      if (!string.Equals(a[i].Name, b[i].Name, StringComparison.Ordinal) ||
          !string.Equals(a[i].Version, b[i].Version, StringComparison.Ordinal))
        return false;
    }
    return true;
  }

  /// <summary>Every confirmed input is present in current VmsCfg inputs with the same version.</summary>
  public static bool ConfirmedMatchesCurrent(
    IReadOnlyList<MapInputVersion> confirmed, IReadOnlyList<MapInputVersion> current)
  {
    var byName = current.ToDictionary(v => v.Name, v => v.Version, StringComparer.Ordinal);
    foreach (var input in confirmed)
    {
      if (!byName.TryGetValue(input.Name, out var version) ||
          !string.Equals(version, input.Version, StringComparison.Ordinal))
        return false;
    }
    return true;
  }

  private static readonly JsonSerializerOptions CanonicalJsonOptions = new()
  {
    PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
    WriteIndented = false,
  };

  private sealed class Reservation(MapSliceStagingBudget owner, long bytes) : IDisposable
  {
    private int _disposed;

    public void Dispose()
    {
      if (Interlocked.Exchange(ref _disposed, 1) == 0)
        Interlocked.Add(ref owner._reserved, -bytes);
    }
  }
}
