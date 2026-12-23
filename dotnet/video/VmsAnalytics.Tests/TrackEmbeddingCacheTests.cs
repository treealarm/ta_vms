using Analytics;

namespace VmsAnalytics.Tests;

public sealed class TrackEmbeddingCacheTests
{
  private const string modelA = "reid-a";
  private const string modelB = "reid-b";
  private const long parentTrackId = 42;
  private const long firstSlot = 11;
  private const long secondSlot = 22;
  private const int maxEntries = 1024;
  private const int offersPerSweep = 256;

  private static void AssertVector(float[] expected, IReadOnlyList<float> actual)
  {
    Assert.Equal(expected.Length, actual.Count);
    for (var i = 0; i < expected.Length; i++)
      Assert.True(Math.Abs(expected[i] - actual[i]) < 1e-5f,
        $"component {i}: expected {expected[i]}, got {actual[i]}");
  }

  [Fact]
  public void FreshVectorIsStoredAndReplayedWithoutTheFreshFlag()
  {
    var cache = new TrackEmbeddingCache();
    var fresh = TestDetection.Event(
      embedding: [3f, 4f], embeddingIsFresh: true, model: modelA);

    var first = cache.Observe(fresh, TestDetection.CameraA);

    Assert.True(first.IsFresh);
    Assert.Equal(modelA, first.Model);
    AssertVector([0.6f, 0.8f], first.Vector);

    // Mutating the event after Observe must not change what was cached.
    fresh.Embedding[0] = 100f;
    var later = TestDetection.Event(
      detectedAt: TestDetection.Start.AddSeconds(5), embedding: [], embeddingIsFresh: false);

    var replayed = cache.Observe(later, TestDetection.CameraA);

    Assert.False(replayed.IsFresh);
    Assert.Equal(modelA, replayed.Model);
    AssertVector([0.6f, 0.8f], replayed.Vector);
  }

  [Fact]
  public void FaceSlotsOfOneParentTrackKeepSeparateVectors()
  {
    var cache = new TrackEmbeddingCache();
    var firstFace = TestDetection.Event(
      trackId: parentTrackId, kind: DetectionKind.Face, embeddingSlot: firstSlot,
      embedding: [1f, 0f], embeddingIsFresh: true);
    var secondFace = TestDetection.Event(
      trackId: parentTrackId, kind: DetectionKind.Face, embeddingSlot: secondSlot,
      embedding: [0f, 1f], embeddingIsFresh: true,
      detectedAt: TestDetection.Start.AddSeconds(1));

    cache.Observe(firstFace, TestDetection.CameraA);
    cache.Observe(secondFace, TestDetection.CameraA);

    var replayFirst = cache.Observe(TestDetection.Event(
      trackId: parentTrackId, kind: DetectionKind.Face, embeddingSlot: firstSlot,
      embedding: [], detectedAt: TestDetection.Start.AddSeconds(2)), TestDetection.CameraA);
    var replaySecond = cache.Observe(TestDetection.Event(
      trackId: parentTrackId, kind: DetectionKind.Face, embeddingSlot: secondSlot,
      embedding: [], detectedAt: TestDetection.Start.AddSeconds(2)), TestDetection.CameraA);

    AssertVector([1f, 0f], replayFirst.Vector);
    Assert.False(replayFirst.IsFresh);
    AssertVector([0f, 1f], replaySecond.Vector);
    Assert.False(replaySecond.IsFresh);
  }

  [Fact]
  public void NewWatchGenerationDoesNotSeeTheOldVector()
  {
    var cache = new TrackEmbeddingCache();
    const ulong oldGeneration = 7;
    const ulong newGeneration = 8;

    cache.Observe(TestDetection.Event(
      watchGeneration: oldGeneration, embedding: [1f, 0f], embeddingIsFresh: true),
      TestDetection.CameraA);

    var newGenerationEvent = cache.Observe(TestDetection.Event(
      watchGeneration: newGeneration, embedding: []), TestDetection.CameraA);
    var oldGenerationEvent = cache.Observe(TestDetection.Event(
      watchGeneration: oldGeneration, embedding: []), TestDetection.CameraA);

    Assert.Empty(newGenerationEvent.Vector);
    AssertVector([1f, 0f], oldGenerationEvent.Vector);
  }

  [Fact]
  public void DifferentCameraTrackAndKindDoNotShareVectors()
  {
    var cache = new TrackEmbeddingCache();
    cache.Observe(TestDetection.Event(
      cameraId: TestDetection.CameraA, trackId: 7, kind: DetectionKind.Person,
      embedding: [1f, 0f], embeddingIsFresh: true), TestDetection.CameraA);

    var otherCamera = cache.Observe(TestDetection.Event(
      cameraId: TestDetection.CameraB, trackId: 7, kind: DetectionKind.Person,
      embedding: []), TestDetection.CameraB);
    var otherTrack = cache.Observe(TestDetection.Event(
      cameraId: TestDetection.CameraA, trackId: 8, kind: DetectionKind.Person,
      embedding: []), TestDetection.CameraA);
    var otherKind = cache.Observe(TestDetection.Event(
      cameraId: TestDetection.CameraA, trackId: 7, kind: DetectionKind.Face,
      embedding: []), TestDetection.CameraA);

    Assert.Empty(otherCamera.Vector);
    Assert.Empty(otherTrack.Vector);
    Assert.Empty(otherKind.Vector);
  }

  [Fact]
  public void NonFreshVectorIsUsedForTheEventButDoesNotUpdateTheCache()
  {
    var cache = new TrackEmbeddingCache();
    cache.Observe(TestDetection.Event(
      embedding: [1f, 0f], embeddingIsFresh: true, model: modelA), TestDetection.CameraA);

    var nonFresh = cache.Observe(TestDetection.Event(
      embedding: [0f, 2f], embeddingIsFresh: false, model: modelB,
      detectedAt: TestDetection.Start.AddSeconds(1)), TestDetection.CameraA);

    Assert.False(nonFresh.IsFresh);
    Assert.Equal(modelB, nonFresh.Model);
    AssertVector([0f, 1f], nonFresh.Vector);

    var replay = cache.Observe(TestDetection.Event(
      embedding: [], detectedAt: TestDetection.Start.AddSeconds(2)), TestDetection.CameraA);
    Assert.Equal(modelA, replay.Model);
    AssertVector([1f, 0f], replay.Vector);
  }

  [Fact]
  public void InvalidOrEmptyVectorIsTreatedAsAbsentEverywhere()
  {
    var cache = new TrackEmbeddingCache();
    var invalidOnly = cache.Observe(TestDetection.Event(
      embedding: [float.NaN, 1f], embeddingIsFresh: true), TestDetection.CameraA);
    Assert.Empty(invalidOnly.Vector);

    cache.Observe(TestDetection.Event(
      embedding: [1f, 0f], embeddingIsFresh: true, model: modelA), TestDetection.CameraA);
    var invalidWithCached = cache.Observe(TestDetection.Event(
      embedding: [0f, 0f], embeddingIsFresh: true, model: modelB),
      TestDetection.CameraA);

    Assert.False(invalidWithCached.IsFresh);
    Assert.Equal(modelA, invalidWithCached.Model);
    AssertVector([1f, 0f], invalidWithCached.Vector);

    var replay = cache.Observe(TestDetection.Event(
      embedding: []), TestDetection.CameraA);
    AssertVector([1f, 0f], replay.Vector);
  }

  [Fact]
  public void HugeFiniteComponentsNormalizeWithoutOverflow()
  {
    var cache = new TrackEmbeddingCache();

    var observed = cache.Observe(TestDetection.Event(
      embedding: [1e20f, 1e20f], embeddingIsFresh: true), TestDetection.CameraA);

    var invSqrt2 = 1f / MathF.Sqrt(2f);
    Assert.True(observed.IsFresh);
    AssertVector([invSqrt2, invSqrt2], observed.Vector);
  }

  [Fact]
  public void TinyFiniteComponentsDoNotUnderflowTheNorm()
  {
    var cache = new TrackEmbeddingCache();

    var observed = cache.Observe(TestDetection.Event(
      embedding: [1e-30f, 1e-30f], embeddingIsFresh: true), TestDetection.CameraA);

    var invSqrt2 = 1f / MathF.Sqrt(2f);
    Assert.True(observed.IsFresh);
    AssertVector([invSqrt2, invSqrt2], observed.Vector);
  }

  [Fact]
  public void ZeroVectorIsTreatedAsAbsent()
  {
    var cache = new TrackEmbeddingCache();

    var observed = cache.Observe(TestDetection.Event(
      embedding: [0f, 0f], embeddingIsFresh: true), TestDetection.CameraA);

    Assert.Empty(observed.Vector);
    Assert.False(observed.IsFresh);
  }

  [Fact]
  public void IdleEntriesExpireWhileLiveOnesRemain()
  {
    var cache = new TrackEmbeddingCache();
    var later = TestDetection.Start.AddMinutes(11);
    cache.Observe(TestDetection.Event(
      trackId: 1, detectedAt: TestDetection.Start, embedding: [1f, 0f], embeddingIsFresh: true),
      TestDetection.CameraA);
    cache.Observe(TestDetection.Event(
      trackId: 2, detectedAt: later, embedding: [0f, 1f], embeddingIsFresh: true),
      TestDetection.CameraA);
    for (var i = 0; i < offersPerSweep; i++)
      cache.Observe(TestDetection.Event(
        trackId: 3, detectedAt: later, embedding: []), TestDetection.CameraA);

    var expired = cache.Observe(TestDetection.Event(
      trackId: 1, detectedAt: later, embedding: []), TestDetection.CameraA);
    var live = cache.Observe(TestDetection.Event(
      trackId: 2, detectedAt: later, embedding: []), TestDetection.CameraA);

    Assert.Empty(expired.Vector);
    AssertVector([0f, 1f], live.Vector);
  }

  [Fact]
  public void SizeLimitEvictsOldestEntriesWhileLiveOnesRemain()
  {
    var cache = new TrackEmbeddingCache();
    const long firstTrack = 0;
    const long lastTrack = maxEntries;
    for (long track = firstTrack; track <= lastTrack; track++)
    {
      cache.Observe(TestDetection.Event(
        trackId: track, detectedAt: TestDetection.Start.AddMilliseconds(track),
        embedding: [1f, 0f], embeddingIsFresh: true), TestDetection.CameraA);
    }
    var atEnd = TestDetection.Start.AddMilliseconds(lastTrack);

    var oldest = cache.Observe(TestDetection.Event(
      trackId: firstTrack, detectedAt: atEnd, embedding: []), TestDetection.CameraA);
    var newest = cache.Observe(TestDetection.Event(
      trackId: lastTrack, detectedAt: atEnd, embedding: []), TestDetection.CameraA);

    Assert.Empty(oldest.Vector);
    AssertVector([1f, 0f], newest.Vector);
  }
}
