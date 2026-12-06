using Vms.Cfg;

namespace VmsPtzTrackingSingleton;

/// <summary>
/// Whether a camera records tracks, read from VmsCfg rather than asked on every detection.
/// </summary>
/// <remarks>
/// The same cache shape as the others in this service: invalidated by <c>server-config-changed</c>,
/// with a TTL as the backstop for a lost event, and a failed read is not an answer. An absent
/// <c>store_tracks</c> means on — the field is optional so a caller that does not know it cannot
/// switch recording off, and a row written before the column existed reads as on.
/// </remarks>
public sealed class TrackSettingsCache : ITrackSettingsSource
{
  private readonly CfgService.CfgServiceClient _cfg;
  private readonly TtlCache<CameraSetup> _cameras;

  public TrackSettingsCache(CfgService.CfgServiceClient cfg, ILogger<TrackSettingsCache> logger)
  {
    _cfg = cfg;
    _cameras = new TtlCache<CameraSetup>(
      LoadAsync, TimeSpan.FromMinutes(1), logger, "track settings");
  }

  /// <param name="cameraIds">The cameras to re-read; empty re-reads every one.</param>
  public void Invalidate(IReadOnlyCollection<string> cameraIds) => _cameras.Invalidate(cameraIds);

  /// <returns>
  /// False when the camera is unknown, or when VmsCfg could not be read and there is no answer to
  /// fall back on. Recording waits for a real configuration rather than guessing.
  /// </returns>
  public async Task<bool> StoreTracksAsync(string cameraId, CancellationToken ct)
  {
    var lookup = await _cameras.LookupAsync(cameraId, fresh: false, ct);
    return lookup.Value is { } camera
      && (!camera.HasStoreTracks || camera.StoreTracks);
  }

  private async Task<CameraSetup?> LoadAsync(string cameraId, CancellationToken ct)
  {
    var response = await _cfg.GetCameraAsync(
      new SourceRequest { SourceId = cameraId }, cancellationToken: ct);
    return response.Found ? response.Setup : null;
  }
}
