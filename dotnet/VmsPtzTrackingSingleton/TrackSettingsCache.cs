using Vms.Cfg;

namespace VmsPtzTrackingSingleton;

/// <summary>
/// Whether a camera records tracks, read from VmsCfg rather than asked on every detection.
/// </summary>
/// <remarks>
/// The same cache shape as the others in this service: invalidated by <c>server-config-changed</c>,
/// with a TTL as the backstop for a lost event. An absent <c>store_tracks</c> means on — the field
/// is optional so a caller that does not know it cannot switch recording off, and a row written
/// before the column existed reads as on.
/// </remarks>
public sealed class TrackSettingsCache : ITrackSettingsSource
{
  private readonly TtlCache<CameraSetup> _cameras;

  public TrackSettingsCache(CfgService.CfgServiceClient cfg, ILogger<TrackSettingsCache> logger)
    : this((cameraId, ct) => LoadAsync(cfg, cameraId, ct), logger)
  {
  }

  /// <summary>For tests: the loader stands in for VmsCfg.</summary>
  internal TrackSettingsCache(
    Func<string, CancellationToken, Task<CameraSetup?>> load, ILogger<TrackSettingsCache> logger)
  {
    _cameras = new TtlCache<CameraSetup>(
      load, TimeSpan.FromMinutes(1), logger, "track settings");
  }

  /// <param name="cameraIds">The cameras to re-read; empty re-reads every one.</param>
  public void Invalidate(IReadOnlyCollection<string> cameraIds) => _cameras.Invalidate(cameraIds);

  /// <returns>
  /// False when the camera is unknown, and false when VmsCfg could not be read — even if an
  /// older answer is still held. A failed read is not an answer: an invalidation followed by an
  /// unreadable VmsCfg may be exactly the moment an administrator switched recording off, so
  /// recording waits for a real configuration instead of writing under a stale yes.
  /// </returns>
  public async Task<bool> StoreTracksAsync(string cameraId, CancellationToken ct)
  {
    var lookup = await _cameras.LookupAsync(cameraId, fresh: false, ct);
    if (lookup.Failed)
      return false;

    return lookup.Value is { } camera
      && (!camera.HasStoreTracks || camera.StoreTracks);
  }

  private static async Task<CameraSetup?> LoadAsync(
    CfgService.CfgServiceClient cfg, string cameraId, CancellationToken ct)
  {
    var response = await cfg.GetDeviceAsync(
      new GetDeviceRequest { Id = cameraId }, cancellationToken: ct);
    return response.Found ? response.Device?.Camera : null;
  }
}
