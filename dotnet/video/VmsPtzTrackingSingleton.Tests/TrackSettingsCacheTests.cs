using Microsoft.Extensions.Logging.Abstractions;
using Vms.Cfg;

namespace VmsPtzTrackingSingleton.Tests;

/// <summary>
/// Recording follows the administrator's switch, and a configuration it could not read is not a
/// switch it may keep from memory: after an invalidation a failed read may be the one moment the
/// switch was turned off.
/// </summary>
public class TrackSettingsCacheTests
{
  private const string Camera = "camera-1";

  private sealed class Source
  {
    public CameraSetup? Answer { get; set; } = new CameraSetup { StoreTracks = true };
    public bool Down { get; set; }

    public Task<CameraSetup?> LoadAsync(string cameraId, CancellationToken ct) =>
      Down ? throw new InvalidOperationException("VmsCfg is down") : Task.FromResult(Answer);
  }

  private static TrackSettingsCache Cache(Source source) =>
    new(source.LoadAsync, NullLogger<TrackSettingsCache>.Instance);

  [Fact]
  public async Task AnAbsentFieldMeansRecordingIsOn()
  {
    var cache = Cache(new Source { Answer = new CameraSetup() });

    Assert.True(await cache.StoreTracksAsync(Camera, default));
  }

  [Fact]
  public async Task AnExplicitOffMeansOff()
  {
    var cache = Cache(new Source { Answer = new CameraSetup { StoreTracks = false } });

    Assert.False(await cache.StoreTracksAsync(Camera, default));
  }

  [Fact]
  public async Task AnUnknownCameraDoesNotRecord()
  {
    var cache = Cache(new Source { Answer = null });

    Assert.False(await cache.StoreTracksAsync(Camera, default));
  }

  [Fact]
  public async Task AFailedReadStopsRecordingEvenWhenTheOldAnswerWasOn()
  {
    var source = new Source();
    var cache = Cache(source);
    Assert.True(await cache.StoreTracksAsync(Camera, default));

    // The switch was changed and the cache invalidated; VmsCfg is now unreachable, so the cache
    // can only offer the old "on". Writing under it would override the administrator.
    cache.Invalidate([Camera]);
    source.Down = true;

    Assert.False(await cache.StoreTracksAsync(Camera, default));
  }

  [Fact]
  public async Task RecordingResumesWhenTheConfigurationIsReadableAgain()
  {
    var source = new Source();
    var cache = Cache(source);
    cache.Invalidate([Camera]);
    source.Down = true;
    Assert.False(await cache.StoreTracksAsync(Camera, default));

    source.Down = false;

    Assert.True(await cache.StoreTracksAsync(Camera, default));
  }
}
