using Npgsql;

namespace VmsFs.Tests;

public sealed class LocalDiskFailureSignalTests
{
  private const string Operation = "retain_event";

  [Fact]
  public async Task DiskFullIsClassifiedAndSignalledOutsideTheFailedVolumeUntilReconciled()
  {
    var directory = Path.Combine(Path.GetTempPath(), "ta-fs-signal-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(directory);
    try
    {
      var signalPath = Path.Combine(directory, "failure.json");
      var signal = new LocalDiskFailureSignal(signalPath);
      Assert.False(signal.IsActive);

      // A normal database error is not a local disk failure.
      var unrelated = new InvalidOperationException("cancelled by peer");
      Assert.False(LocalDiskFailureSignal.IsDiskFull(unrelated));
      Assert.False(signal.Report(unrelated, Operation));
      Assert.False(signal.IsActive);
      Assert.False(File.Exists(signalPath));

      // ENOSPC from video storage or PostgreSQL is the same local fault boundary.
      var noSpace = new IOException("No space left on device (simulated)");
      Assert.True(LocalDiskFailureSignal.IsDiskFull(noSpace));
      Assert.True(signal.Report(noSpace, Operation));
      Assert.True(signal.IsActive);
      Assert.True(File.Exists(signalPath));
      Assert.Contains("local_disk_failure", File.ReadAllText(signalPath));
      Assert.Contains(Operation, signal.Detail);

      signal.MarkReconciled();
      Assert.False(signal.IsActive);
      Assert.False(File.Exists(signalPath));

      // The local write gate stays blocked while the fault is active and reopens after reconcile.
      var gate = new LocalNodeWriteGate(
        new Vms.Cfg.CfgService.CfgServiceClient(
          Dapr.Client.DaprClient.CreateInvocationInvoker("no-such-cfg")),
        Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance,
        enabled: false,
        signal);
      Assert.True(signal.Report(noSpace, Operation));
      Assert.Contains("local disk failure", await gate.CheckAsync(default));
      signal.MarkReconciled();
      Assert.Null(await gate.CheckAsync(default));

      // SQLSTATE 53100 is also recognised as disk_full.
      var diskFull = new PostgresException(
        "53100: could not extend file", "ERROR", "ERROR", PostgresErrorCodes.DiskFull);
      Assert.True(LocalDiskFailureSignal.IsDiskFull(diskFull));
    }
    finally
    {
      Directory.Delete(directory, recursive: true);
    }
  }
}
