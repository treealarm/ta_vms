using System.Collections.Concurrent;
using Vms.Cfg;

namespace VmsFs;

public sealed record CameraStreamSetup(
  string StreamName,
  string ProfileToken,
  string Path,
  bool WebRtc);

public sealed record CameraSetup(
  string ServerId,
  ulong AssignmentRevision,
  IReadOnlyList<CameraStreamSetup> Streams,
  Credentials? Cred,
  bool RoiTranscode,
  double RoiDelayHours,
  double RoiMinCoverage,
  double RoiMaxCoverage);

public sealed class CameraSetupCache(CfgService.CfgServiceClient cfgClient)
{
  private readonly ConcurrentDictionary<string, CameraSetup?> _cache = new();

  public async Task<CameraSetup?> GetAsync(string cameraId, CancellationToken ct)
  {
    if (_cache.TryGetValue(cameraId, out var cached))
      return cached;

    CameraDevice? device;
    try
    {
      device = await CameraDevices.GetAsync(cfgClient, cameraId, ct);
    }
    catch
    {
      return null;
    }

    if (device is null || string.IsNullOrWhiteSpace(device.Setup.ServerId))
    {
      _cache.TryAdd(cameraId, null);
      return null;
    }

    var setup = new CameraSetup(
      device.Setup.ServerId,
      device.Setup.AssignmentRevision,
      device.Setup.Streams
        .Select(s => new CameraStreamSetup(s.StreamName, s.ProfileToken, s.Path, s.WebRtc))
        .ToList(),
      device.Setup.Cred,
      device.Setup.RoiTranscode,
      device.Setup.RoiDelayHours,
      device.Setup.RoiMinCoverage,
      device.Setup.RoiMaxCoverage);

    _cache.TryAdd(cameraId, setup);
    return setup;
  }

  public void Invalidate(string cameraId) => _cache.TryRemove(cameraId, out _);

  /// For "everything on this node changed", where the event names no cameras.
  public void InvalidateAll() => _cache.Clear();
}
