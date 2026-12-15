namespace VmsPtzTrackingSingleton.Tests;

/// <summary>
/// The sampler is what turns detections into a line: too eager and a standing object is a cloud,
/// too sparse and a slow walker's line is cut by the client's own gap. These are the three rules
/// from the plan, at the boundaries.
/// </summary>
public class TrackSamplingPolicyTests
{
  private static readonly DateTime T0 = new(2026, 12, 6, 12, 0, 0, DateTimeKind.Utc);

  // Degrees of latitude in a metre; longitude is scaled by cos(lat) elsewhere, and these tests
  // move north only.
  private const double DegreesPerMetre = 1 / (6371000 * Math.PI / 180);

  private static TrackSamplingPolicy Policy() => new(
    interval: TimeSpan.FromSeconds(2),
    distanceM: 1,
    heartbeat: TimeSpan.FromSeconds(30),
    keepFor: TimeSpan.FromMinutes(5));

  private static bool At(
    TrackSamplingPolicy policy, DateTime at, double metresNorth, string camera = "camera-1") =>
    policy.ShouldWrite(
      camera, "cv", 7, 41.3 + metresNorth * DegreesPerMetre, 69.24, at);

  [Fact]
  public void TheFirstPointIsWrittenImmediately()
  {
    Assert.True(At(Policy(), T0, 0));
  }

  [Fact]
  public void MovementIsNotWrittenBeforeTheInterval()
  {
    var policy = Policy();
    Assert.True(At(policy, T0, 0));

    Assert.False(At(policy, T0.AddSeconds(1), 3));
  }

  [Fact]
  public void MovementIsWrittenAfterTheInterval()
  {
    var policy = Policy();
    Assert.True(At(policy, T0, 0));

    Assert.True(At(policy, T0.AddSeconds(2), 3));
  }

  [Fact]
  public void AMovementSmallerThanADistanceThresholdWaits()
  {
    var policy = Policy();
    Assert.True(At(policy, T0, 0));

    Assert.False(At(policy, T0.AddSeconds(10), 0.4));
  }

  [Fact]
  public void AStandingObjectWritesAHeartbeat()
  {
    var policy = Policy();
    Assert.True(At(policy, T0, 0));

    Assert.False(At(policy, T0.AddSeconds(29), 0));
    Assert.True(At(policy, T0.AddSeconds(30), 0));
  }

  [Fact]
  public void ATrackResumesAfterTheDetectionsStopped()
  {
    var policy = Policy();
    Assert.True(At(policy, T0, 0));

    // Nothing arrived for five minutes — the object was out of frame or the stream was down.
    // When it appears again, the same track id continues; the heartbeat rule writes the point.
    Assert.True(At(policy, T0.AddMinutes(5), 0));
  }

  [Fact]
  public void ALateDetectionDoesNotExtendTheTrack()
  {
    var policy = Policy();
    Assert.True(At(policy, T0, 0));

    Assert.False(At(policy, T0.AddSeconds(-1), 5));
  }

  [Fact]
  public void EachCameraAndSourceKeepsItsOwnLastPoint()
  {
    var policy = Policy();

    Assert.True(At(policy, T0, 0, "camera-1"));
    Assert.True(At(policy, T0, 0, "camera-2"));
    Assert.True(policy.ShouldWrite("camera-1", "onvif", 7, 41.3, 69.24, T0));
  }
}
