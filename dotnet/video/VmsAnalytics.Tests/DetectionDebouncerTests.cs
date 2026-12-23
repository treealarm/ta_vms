using Analytics;

namespace VmsAnalytics.Tests;

public sealed class DetectionDebouncerTests
{
  private const long trackId = 7;
  private static readonly TimeSpan Window = TimeSpan.FromSeconds(10);

  [Fact]
  public void CandidateInsideTheWindowIsRejectedAndTheBoundaryPasses()
  {
    var debouncer = new DetectionDebouncer(Window);
    var start = TestDetection.Start;

    Assert.True(debouncer.ShouldProcess(
      TestDetection.CameraA, trackId, DetectionKind.Person, start));
    Assert.False(debouncer.ShouldProcess(
      TestDetection.CameraA, trackId, DetectionKind.Person, start.AddSeconds(9)));
    Assert.True(debouncer.ShouldProcess(
      TestDetection.CameraA, trackId, DetectionKind.Person, start.AddSeconds(10)));
  }

  [Fact]
  public void KeysAreIndependentByCameraTrackAndKind()
  {
    var debouncer = new DetectionDebouncer(Window);
    var start = TestDetection.Start;

    Assert.True(debouncer.ShouldProcess(
      TestDetection.CameraA, trackId, DetectionKind.Person, start));
    Assert.True(debouncer.ShouldProcess(
      TestDetection.CameraB, trackId, DetectionKind.Person, start));
    Assert.True(debouncer.ShouldProcess(
      TestDetection.CameraA, trackId + 1, DetectionKind.Person, start));
    Assert.True(debouncer.ShouldProcess(
      TestDetection.CameraA, trackId, DetectionKind.Face, start));
    Assert.False(debouncer.ShouldProcess(
      TestDetection.CameraA, trackId, DetectionKind.Person, start.AddSeconds(1)));
  }
}
