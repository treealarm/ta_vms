using Analytics;

namespace VmsAnalytics.Tests;

public sealed class DetectionEventAdmissionTests
{
  private const long trackId = 7;
  private const long firstSlot = 10;
  private const long secondSlot = 20;
  private const string modelA = "reid-a";
  private const string modelB = "reid-b";
  private static readonly TimeSpan Window = TimeSpan.FromSeconds(10);

  private static void AssertVector(float[] expected, IReadOnlyList<float> actual)
  {
    Assert.Equal(expected.Length, actual.Count);
    for (var i = 0; i < expected.Length; i++)
      Assert.True(Math.Abs(expected[i] - actual[i]) < 1e-5f,
        $"component {i}: expected {expected[i]}, got {actual[i]}");
  }

  private sealed class Harness
  {
    public RecentLiveEmbeddingCache Recent { get; } = new();
    public DetectionEventAdmission Admission { get; }

    public Harness()
    {
      Admission = new DetectionEventAdmission(
        new DetectionDebouncer(Window), new TrackEmbeddingCache(), Recent);
    }

    public DetectionAdmissionResult Admit(DetectionEvent evt) =>
      Admission.Admit(
        evt,
        TestDetection.CameraA,
        DetectionKinds.ToDbString(evt.Kind),
        evt.DetectedAt.ToDateTime());
  }

  [Fact]
  public void NonCandidateFrameDoesNotPersistOrMoveTheWindowButFeedsTheLiveProbe()
  {
    var h = new Harness();
    var nonCandidate = TestDetection.Event(
      trackId: trackId, detectedAt: TestDetection.Start, embedding: [1f, 0f],
      embeddingIsFresh: true, eventCandidate: false);

    var result = h.Admit(nonCandidate);

    Assert.False(result.Persisted);
    Assert.True(result.Embedding.IsFresh);
    AssertVector([1f, 0f], result.Embedding.Vector);
    Assert.True(h.Recent.TryGet(
      TestDetection.CameraA, trackId, TestDetection.PersonKind, TestDetection.Start,
      out var liveVector, out _, out var liveAt));
    AssertVector([1f, 0f], liveVector);
    Assert.Equal(TestDetection.Start, liveAt);

    var candidate = TestDetection.Event(
      trackId: trackId, detectedAt: TestDetection.Start.AddSeconds(5), embedding: [],
      eventCandidate: true);
    var second = h.Admit(candidate);

    Assert.True(second.Persisted);
  }

  [Fact]
  public void CandidateInsideTheWindowIsRejectedAndTheBoundaryPersists()
  {
    var h = new Harness();

    var first = h.Admit(TestDetection.Event(
      trackId: trackId, detectedAt: TestDetection.Start, embedding: [], eventCandidate: true));
    var insideWindow = h.Admit(TestDetection.Event(
      trackId: trackId, detectedAt: TestDetection.Start.AddSeconds(9), embedding: [],
      eventCandidate: true));
    var atBoundary = h.Admit(TestDetection.Event(
      trackId: trackId, detectedAt: TestDetection.Start.AddSeconds(10), embedding: [],
      eventCandidate: true));

    Assert.True(first.Persisted);
    Assert.False(insideWindow.Persisted);
    Assert.True(atBoundary.Persisted);
  }

  [Fact]
  public void SlotsKeepSeparateCachedVectorsAndDoNotChangeTheDebounceKey()
  {
    var h = new Harness();
    var firstSlotStart = TestDetection.Start;

    var first = h.Admit(TestDetection.Event(
      trackId: trackId, kind: DetectionKind.Face, embeddingSlot: firstSlot,
      detectedAt: firstSlotStart, embedding: [1f, 0f], embeddingIsFresh: true,
      model: modelA, eventCandidate: true));
    var secondSlotInsideWindow = h.Admit(TestDetection.Event(
      trackId: trackId, kind: DetectionKind.Face, embeddingSlot: secondSlot,
      detectedAt: firstSlotStart.AddSeconds(5), embedding: [0f, 1f], embeddingIsFresh: true,
      model: modelB, eventCandidate: true));
    var replayFirstSlot = h.Admit(TestDetection.Event(
      trackId: trackId, kind: DetectionKind.Face, embeddingSlot: firstSlot,
      detectedAt: firstSlotStart.AddSeconds(11), embedding: [], eventCandidate: true));
    var replaySecondSlot = h.Admit(TestDetection.Event(
      trackId: trackId, kind: DetectionKind.Face, embeddingSlot: secondSlot,
      detectedAt: firstSlotStart.AddSeconds(22), embedding: [], eventCandidate: true));

    Assert.True(first.Persisted);
    Assert.True(first.Embedding.IsFresh);
    AssertVector([1f, 0f], first.Embedding.Vector);

    // Same (track, kind): the second slot does not open a new debounce window, yet its fresh
    // vector is still cached because Observe runs for every event.
    Assert.False(secondSlotInsideWindow.Persisted);
    Assert.True(secondSlotInsideWindow.Embedding.IsFresh);
    AssertVector([0f, 1f], secondSlotInsideWindow.Embedding.Vector);

    Assert.True(replayFirstSlot.Persisted);
    Assert.False(replayFirstSlot.Embedding.IsFresh);
    Assert.Equal(modelA, replayFirstSlot.Embedding.Model);
    AssertVector([1f, 0f], replayFirstSlot.Embedding.Vector);

    Assert.True(replaySecondSlot.Persisted);
    Assert.False(replaySecondSlot.Embedding.IsFresh);
    Assert.Equal(modelB, replaySecondSlot.Embedding.Model);
    AssertVector([0f, 1f], replaySecondSlot.Embedding.Vector);
  }

  [Fact]
  public void UnassociatedPlatesInDifferentSlotsBothPersistInTheSameFrame()
  {
    var h = new Harness();
    const long unassociatedTrack = 0;
    const long firstPlateSlot = 11;
    const long secondPlateSlot = 22;

    var first = h.Admit(TestDetection.Event(
      trackId: unassociatedTrack, kind: DetectionKind.LicensePlate, embeddingSlot: firstPlateSlot,
      detectedAt: TestDetection.Start, embedding: [], eventCandidate: true));
    var second = h.Admit(TestDetection.Event(
      trackId: unassociatedTrack, kind: DetectionKind.LicensePlate, embeddingSlot: secondPlateSlot,
      detectedAt: TestDetection.Start, embedding: [], eventCandidate: true));

    Assert.True(first.Persisted);
    Assert.True(second.Persisted);
  }

  [Fact]
  public void CandidateWithoutAnyVectorPersistsWithAnEmptyEmbedding()
  {
    var h = new Harness();

    var result = h.Admit(TestDetection.Event(
      trackId: trackId, detectedAt: TestDetection.Start, embedding: [], eventCandidate: true));

    Assert.True(result.Persisted);
    Assert.False(result.Embedding.IsFresh);
    Assert.Empty(result.Embedding.Vector);
  }

  [Fact]
  public void NonCandidateFrameStillOffersTheCachedVectorToTheLiveProbe()
  {
    var h = new Harness();
    h.Admit(TestDetection.Event(
      trackId: trackId, detectedAt: TestDetection.Start, embedding: [1f, 0f],
      embeddingIsFresh: true, eventCandidate: true));
    var later = TestDetection.Start.AddSeconds(5);
    var result = h.Admit(TestDetection.Event(
      trackId: trackId, detectedAt: later, embedding: [], eventCandidate: false));

    Assert.False(result.Persisted);
    Assert.True(h.Recent.TryGet(
      TestDetection.CameraA, trackId, TestDetection.PersonKind, later,
      out var liveVector, out _, out var liveAt));
    AssertVector([1f, 0f], liveVector);
    Assert.Equal(later, liveAt);
  }
}
