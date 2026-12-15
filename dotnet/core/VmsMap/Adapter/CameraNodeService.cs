using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using VmsMap.Clients;
using VmsMap.Domain;

namespace VmsMap.Adapter
{
  /// <summary>
  /// The camera adapter over <see cref="DeviceNodeService"/>. The generic path knows a camera as a
  /// device with a kind, a name and a container; the camera's parts also get their names from the
  /// operator's settings, and its removal takes the survey tables with it.
  /// </summary>
  internal sealed class CameraNodeService(
    DeviceNodeService devices,
    ICameraCatalog catalog,
    IDeviceSettingsSource settings,
    CameraDeviceRemovalHandler removal) : IDeviceNodeService
  {
    public DeviceNodeService Devices => devices;

    /// <summary>The camera adapter's own read, for a caller that needs the streams or the ONVIF endpoint.</summary>
    public Task<CameraInfo?> CameraAsync(string cameraId, CancellationToken ct) =>
      catalog.GetAsync(cameraId, ct);

    public Task EnsureCameraAsync(CameraInfo camera, CancellationToken ct) =>
      devices.EnsureDeviceAsync(Spec(camera), null, null, ct);

    public async Task<string?> EnsureAsync(
      string sourceKind, string sourceId, string partKind, string partToken, CancellationToken ct)
    {
      if (!string.Equals(sourceKind, DeviceObjectId.CameraSource, StringComparison.Ordinal))
        return null;

      var camera = await catalog.GetAsync(sourceId, ct);
      if (camera is null)
        return null;

      var ensured = await EnsureCameraPartsAsync(
        camera, [(partKind, partToken)], ct);
      return ensured.GetValueOrDefault((partKind, partToken));
    }

    /// <summary>
    /// Ensures the snapshot's parts plus the camera's configured ones, named as the operator named
    /// them. A configured part the manifest no longer lists keeps its node — its fault stands on
    /// it — and the snapshot's own list decides whether it is present.
    /// </summary>
    public async Task<Dictionary<(string Kind, string Token), string>> EnsureCameraPartsAsync(
      CameraInfo camera,
      IReadOnlyList<(string Kind, string Token)> parts,
      CancellationToken ct)
    {
      var configured = await settings.ListAsync(camera.CameraId, ct);
      var byKey = configured.ToDictionary(
        s => (s.Kind, s.Token), s => s, EqualityComparer<(string, string)>.Default);

      var all = parts
        .Concat(configured
          .Where(s => DevicePayload.IsDigitalInput(s.Kind) || DevicePayload.IsRelay(s.Kind))
          .Select(s => (s.Kind, s.Token)))
        .Where(p => !string.IsNullOrWhiteSpace(p.Kind) && !string.IsNullOrWhiteSpace(p.Token))
        .Distinct()
        .Select(p => new DevicePartSpec(
          p.Kind,
          p.Token,
          byKey.TryGetValue(p, out var configuredName) ? configuredName.Name : null))
        .ToList();

      return await devices.EnsurePartsAsync(Spec(camera), all, ct);
    }

    /// <summary>
    /// Re-reads the names of a camera's parts after device settings changed. The set is small (the
    /// parts of one camera), and the camera id is the leftmost part of the registry's unique key.
    /// </summary>
    public async Task RefreshPartNamesAsync(string cameraId, CancellationToken ct)
    {
      var camera = await catalog.GetAsync(cameraId, ct);
      if (camera is null)
        return;

      var parts = await devices.PartKeysAsync(
        DeviceObjectId.CameraSource, cameraId, ct);
      if (parts.Count == 0)
        return;

      await EnsureCameraPartsAsync(camera, parts, ct);
    }

    /// <summary>
    /// The generic write, forwarded for callers that hold the camera adapter already — the demo's
    /// tests and the non-camera devices it creates in the same tree.
    /// </summary>
    public Task<string?> EnsureDeviceAsync(
      string kind,
      string id,
      string? name,
      IReadOnlyList<(string Kind, string Token, string? Name)> parts,
      CancellationToken ct) =>
      devices.EnsureDeviceAsync(
        new DeviceNodeSpec(kind, id, name ?? id, string.Empty),
        parts.Select(part => new DevicePartSpec(part.Kind, part.Token, part.Name)).ToList(),
        generation: null,
        ct);

    public Task RemoveCameraAsync(string cameraId, CancellationToken ct) =>
      devices.RemoveDeviceAsync(DeviceObjectId.CameraSource, cameraId, removal, ct);

    /// <summary>The camera-only resync view: every camera the registry no longer lists is removed.</summary>
    public Task RemoveUnknownAsync(IReadOnlySet<string> known, CancellationToken ct) =>
      devices.RemoveUnknownAsync(
        known.Select(id => (DeviceObjectId.CameraSource, id)).ToHashSet(),
        new HashSet<string>(StringComparer.Ordinal) { DeviceObjectId.CameraSource },
        [removal],
        ct);

    internal static DeviceNodeSpec Spec(CameraInfo camera) =>
      new(DeviceObjectId.CameraSource, camera.CameraId, camera.Name, camera.ServerId);
  }
}
