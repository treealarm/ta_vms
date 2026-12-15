using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Google.Protobuf.WellKnownTypes;
using Vms.Cfg;

namespace VmsMap.Clients
{
  /// <summary>One device as the registry summarises it, without its configuration.</summary>
  public sealed record DeviceSummaryInfo(
    string Id,
    string Kind,
    string Integration,
    string Name,
    bool Enabled,
    Guid? Generation,
    ulong ConfigRevision,
    string ContainerId);

  /// <summary>
  /// A device and the configuration its kind stores: the camera's typed setup or a manifest-driven
  /// kind's values. The summary is authoritative for the name, the enabled flag and the
  /// generation; the configuration is what the device's own adapter reads.
  /// </summary>
  public sealed record DeviceInfo(
    DeviceSummaryInfo Summary,
    CameraSetup? Camera,
    Struct? Generic);

  /// <summary>
  /// The map's view of every device VmsCfg knows, camera or manifest-driven. The result is reading
  /// a foreign registration, never a second table: the map keeps only what it derives from it.
  /// </summary>
  public interface IDeviceCatalog
  {
    /// <summary>Null when VmsCfg does not know the device.</summary>
    Task<DeviceInfo?> GetAsync(string deviceId, CancellationToken ct);

    /// <summary>
    /// The summary alone, cheap enough for a gate that sees every snapshot. Backed by a short
    /// cache; the configuration resync is what refreshes it.
    /// </summary>
    Task<DeviceSummaryInfo?> GetSummaryAsync(string deviceId, CancellationToken ct);

    /// <summary>
    /// Every matching device, pages walked to the end. An empty filter matches all; the callers
    /// that need a stable full traversal rely on the id order.
    /// </summary>
    Task<List<DeviceSummaryInfo>> ListAsync(
      string? kind, string? integration, string? containerId, CancellationToken ct);

    /// <summary>The kinds every registered integration declares.</summary>
    Task<IReadOnlyList<DeviceKindDescriptor>> ListKindsAsync(CancellationToken ct);

    /// <summary>
    /// Where a device's commands go. Null when the device is not one the catalog knows how to
    /// route; an empty app id means the kind is built in and has no adapter.
    /// </summary>
    Task<IntegrationRoute?> ResolveRouteAsync(
      string integrationId, string deviceId, CancellationToken ct);

    /// <summary>
    /// The signal a resync compares: it changes on every declarative write. Null when it could
    /// not be read — an outage must not look like a change and trigger a full walk every tick.
    /// </summary>
    Task<string?> VersionAsync(CancellationToken ct);

    /// <summary>A device changed: its cached summary is stale.</summary>
    void Invalidate(string deviceId);

    /// <summary>
    /// The set of registered kinds may have changed. An adapter that registers after this replica
    /// started is not announced by an event of its own; the first device of its kind is one, and
    /// the gate must be able to recognise it then, not five minutes later.
    /// </summary>
    void InvalidateKinds();

    /// <summary>Everything changed; the next read fetches again.</summary>
    void InvalidateAll();
  }
}
