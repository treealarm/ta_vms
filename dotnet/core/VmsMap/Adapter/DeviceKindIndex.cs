using Vms.Cfg;

namespace VmsMap.Adapter
{
  /// <summary>
  /// Looks a kind's descriptor up by <c>(kind, integration)</c>. A kind is a domain concept, not a
  /// protocol, so two integrations may serve the same kind; a message from one must never be
  /// handled with the other's descriptor. A caller that knows the integration always needs an
  /// exact pair; only a caller without one may fall back to a kind declared by a single
  /// descriptor.
  /// </summary>
  internal sealed class DeviceKindIndex
  {
    private readonly Dictionary<(string Kind, string Integration), DeviceKindDescriptor> _pairs;
    private readonly Dictionary<string, DeviceKindDescriptor> _unique;
    private readonly Dictionary<string, IReadOnlyList<DeviceKindDescriptor>> _byKind;

    private DeviceKindIndex(
      Dictionary<(string Kind, string Integration), DeviceKindDescriptor> pairs,
      Dictionary<string, DeviceKindDescriptor> unique,
      Dictionary<string, IReadOnlyList<DeviceKindDescriptor>> byKind)
    {
      _pairs = pairs;
      _unique = unique;
      _byKind = byKind;
    }

    public static DeviceKindIndex Build(IEnumerable<DeviceKindDescriptor> descriptors)
    {
      var list = descriptors.ToList();

      var pairs = new Dictionary<(string Kind, string Integration), DeviceKindDescriptor>();
      foreach (var descriptor in list)
        pairs[(descriptor.Kind, descriptor.Integration)] = descriptor;

      var byKind = list
        .GroupBy(descriptor => descriptor.Kind, StringComparer.Ordinal)
        .ToDictionary(
          group => group.Key,
          group => (IReadOnlyList<DeviceKindDescriptor>)group.ToList(),
          StringComparer.Ordinal);

      var unique = byKind
        .Where(pair => pair.Value.Count == 1)
        .ToDictionary(pair => pair.Key, pair => pair.Value[0], StringComparer.Ordinal);

      return new DeviceKindIndex(pairs, unique, byKind);
    }

    /// <summary>Every kind the catalog declares, whatever integration serves it.</summary>
    public IEnumerable<string> Kinds => _byKind.Keys;

    public bool TryGet(
      string kind, string? integration, out DeviceKindDescriptor descriptor)
    {
      if (!string.IsNullOrEmpty(integration))
        return _pairs.TryGetValue((kind, integration), out descriptor!);

      if (_unique.TryGetValue(kind, out descriptor!))
        return true;

      descriptor = null!;
      return false;
    }

    public DeviceKindDescriptor? Find(string kind, string? integration) =>
      TryGet(kind, integration, out var descriptor) ? descriptor : null;

    /// <summary>Whether exactly one integration serves this kind.</summary>
    public bool TryGetUnique(string kind, out DeviceKindDescriptor descriptor) =>
      _unique.TryGetValue(kind, out descriptor!);

    public bool IsAmbiguous(string kind) =>
      _byKind.TryGetValue(kind, out var descriptors) && descriptors.Count > 1;
  }
}
