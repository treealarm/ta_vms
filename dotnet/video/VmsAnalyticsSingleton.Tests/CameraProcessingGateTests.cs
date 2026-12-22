using VmsAnalyticsSingleton;

namespace VmsAnalyticsSingleton.Tests;

public class CameraProcessingGateTests
{
  private const string CameraId = "cam-1";
  private static readonly TimeSpan Wait = TimeSpan.FromSeconds(5);

  [Fact]
  public async Task ClosingTheGateRejectsNewEntriesAndWaitingSeesActiveWorkFinish()
  {
    var gate = new CameraProcessingGate();
    var lease = gate.TryEnter(CameraId);
    Assert.NotNull(lease);

    gate.Close(CameraId);
    Assert.Null(gate.TryEnter(CameraId));
    Assert.Equal(1, gate.ActiveCount(CameraId));

    var waiting = gate.WaitForIdleAsync(CameraId, Wait, CancellationToken.None);
    Assert.False(waiting.IsCompleted);

    lease!.Dispose();
    Assert.True(await waiting);
    Assert.Equal(0, gate.ActiveCount(CameraId));
  }

  [Fact]
  public async Task WaitingTimesOutWhileAnOperationIsStillRunning()
  {
    var gate = new CameraProcessingGate();
    using var lease = gate.TryEnter(CameraId);

    Assert.False(await gate.WaitForIdleAsync(CameraId, TimeSpan.FromMilliseconds(20), CancellationToken.None));
  }

  [Fact]
  public void SyncClosesCamerasThatLeftTheWatchSetAndReopensTheRestoredOnes()
  {
    var gate = new CameraProcessingGate();
    gate.Close("cam-1");
    gate.Close("cam-2");

    gate.Sync(["cam-2", "cam-3"]);

    Assert.True(gate.IsClosed("cam-1"));
    Assert.True(gate.IsOpen("cam-2"));
    Assert.True(gate.IsOpen("cam-3"));
  }

  private const ulong InitialGeneration = 100;

  [Fact]
  public void EachStartIncrementsTheGenerationAndTheOldOneIsNoLongerCurrent()
  {
    var tracker = new WatchGenerationTracker(() => InitialGeneration);
    var first = tracker.Next(CameraId);
    var second = tracker.Next(CameraId);

    Assert.Equal(InitialGeneration, first);
    Assert.Equal(InitialGeneration + 1, second);
    Assert.False(tracker.IsCurrent(CameraId, first));
    Assert.True(tracker.IsCurrent(CameraId, second));
  }

  [Fact]
  public void ARestartedProcessDoesNotReuseThePreviousInitialGeneration()
  {
    const ulong restartedSeed = 900;
    var firstProcess = new WatchGenerationTracker(() => InitialGeneration);
    var restarted = new WatchGenerationTracker(() => restartedSeed);

    Assert.NotEqual(firstProcess.Next(CameraId), restarted.Next(CameraId));
  }

  [Fact]
  public void TheDefaultGenerationIsNeverZeroBecauseOldWorkersDoNotEchoTheField()
  {
    var tracker = new WatchGenerationTracker();

    Assert.NotEqual(0UL, tracker.Next(CameraId));
  }
}
