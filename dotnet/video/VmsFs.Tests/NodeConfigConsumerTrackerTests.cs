using Microsoft.Extensions.Logging.Abstractions;
using VmsLog;

namespace VmsFs.Tests;

public sealed class NodeConfigConsumerTrackerTests
{
  private const string ConsumerId = "vms";
  private const string CameraError = "camera 'camera-1' is unavailable";

  private static NodeConfigConsumerTracker Tracker(
    Func<CancellationToken, Task<ulong>> read,
    List<(ulong Generation, string Error)> reports,
    bool enabled = true) =>
    new(ConsumerId, read, (generation, error, _) =>
    {
      reports.Add((generation, error));
      return Task.CompletedTask;
    }, NullLogger.Instance, enabled);

  [Fact]
  public async Task Startup_reads_the_generation_from_db_and_confirms_only_after_a_stable_reconcile()
  {
    var calls = new List<string>();
    var reports = new List<(ulong Generation, string Error)>();
    var generation = 0UL;
    var tracker = new NodeConfigConsumerTracker(
      ConsumerId,
      _ =>
      {
        calls.Add("read");
        return Task.FromResult(generation);
      },
      (value, error, _) =>
      {
        calls.Add("report");
        reports.Add((value, error));
        return Task.CompletedTask;
      },
      NullLogger.Instance);

    generation = 2;
    Assert.Equal(2UL, await tracker.InitializeAsync(CancellationToken.None));
    Assert.Empty(reports);

    var reconciled = await tracker.ReconcileAsync(_ =>
    {
      calls.Add("reconcile");
      return Task.FromResult<string?>(null);
    }, CancellationToken.None);

    Assert.True(reconciled);
    Assert.Equal(["read", "read", "reconcile", "read", "report"], calls);
    Assert.Equal([(2UL, string.Empty)], reports);
    Assert.Equal(2UL, tracker.ConfirmedGeneration);
  }

  [Fact]
  public async Task Generation_change_during_reconcile_repeats_before_confirming()
  {
    var reads = new Queue<ulong>([1, 2, 2, 2]);
    var reports = new List<(ulong Generation, string Error)>();
    var attempts = 0;
    var tracker = Tracker(_ => Task.FromResult(reads.Dequeue()), reports);

    var reconciled = await tracker.ReconcileAsync(_ =>
    {
      attempts++;
      return Task.FromResult<string?>(null);
    }, CancellationToken.None);

    Assert.True(reconciled);
    Assert.Equal(2, attempts);
    Assert.Equal([(2UL, string.Empty)], reports);
  }

  [Fact]
  public async Task Failed_reconcile_keeps_the_old_generation_and_recovery_confirms_the_new_one()
  {
    var generation = 1UL;
    var reports = new List<(ulong Generation, string Error)>();
    var tracker = Tracker(_ => Task.FromResult(generation), reports);
    Assert.True(await tracker.ReconcileAsync(_ => Task.FromResult<string?>(null), CancellationToken.None));

    generation = 2;
    var failed = await tracker.ReconcileAsync(
      _ => Task.FromResult<string?>(CameraError), CancellationToken.None);
    Assert.False(failed);
    Assert.Equal(1UL, tracker.ConfirmedGeneration);
    Assert.Equal((1UL, CameraError), reports.Last());

    var recovered = await tracker.ReconcileAsync(
      _ => Task.FromResult<string?>(null), CancellationToken.None);
    Assert.True(recovered);
    Assert.Equal(2UL, tracker.ConfirmedGeneration);
    Assert.Equal((2UL, string.Empty), reports.Last());
  }

  [Fact]
  public async Task Execution_error_is_reported_at_the_confirmed_generation_and_can_be_cleared()
  {
    var reports = new List<(ulong Generation, string Error)>();
    var tracker = Tracker(_ => Task.FromResult(3UL), reports);
    Assert.True(await tracker.ReconcileAsync(_ => Task.FromResult<string?>(null), CancellationToken.None));

    await tracker.ReportExecutionErrorAsync(CameraError, CancellationToken.None);
    Assert.Equal((3UL, CameraError), reports.Last());
    Assert.Equal(3UL, tracker.ConfirmedGeneration);

    await tracker.ReportExecutionErrorAsync(string.Empty, CancellationToken.None);
    Assert.Equal((3UL, string.Empty), reports.Last());
  }

  [Fact]
  public async Task Disabled_tracker_still_reconciles_without_confirmations_on_a_site()
  {
    var reports = new List<(ulong Generation, string Error)>();
    var reads = 0;
    var tracker = Tracker(_ =>
    {
      reads++;
      return Task.FromResult(0UL);
    }, reports, enabled: false);
    var attempts = 0;

    Assert.True(await tracker.ReconcileAsync(_ =>
    {
      attempts++;
      return Task.FromResult<string?>(null);
    }, CancellationToken.None));

    Assert.Equal(1, attempts);
    Assert.Equal(0, reads);
    Assert.Empty(reports);
  }
}
