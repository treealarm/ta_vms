using Microsoft.Extensions.Logging.Abstractions;
using VmsSingleton.Scheduling;

namespace VmsSingleton.Tests;

// The clock monitor only marks whether external time synchronization is active; it never blocks
// or retries waiting for NTP, and an unknown or unsynchronized state is recorded as such.
public class ClockSyncMonitorTests
{
  [Fact]
  public async Task UnknownAndUnsynchronizedStatesAreRecordedWithoutWaitingForNtp()
  {
    var statuses = new Queue<ClockSyncStatus>([
      ClockSyncStatus.Unknown,
      new ClockSyncStatus(false, "timedatectl", "NTPSynchronized=no"),
    ]);
    var monitor = new ClockSyncMonitor(
      NullLogger<ClockSyncMonitor>.Instance,
      prober: _ => Task.FromResult(statuses.Dequeue()));

    await monitor.ProbeOnceAsync(default);
    Assert.Null(monitor.Status.Synchronized);
    Assert.Equal("none", monitor.Status.Source);

    await monitor.ProbeOnceAsync(default);
    Assert.False(monitor.Status.Synchronized);
    Assert.Equal("timedatectl", monitor.Status.Source);
  }
}
