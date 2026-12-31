using Microsoft.Extensions.Logging;

namespace VmsLog;

public sealed record NodeDevicePurgeExecutorStop(
  string ExecutorId, string Error, DateTime UpdatedAt);

public sealed record NodeDevicePurgeBarrier(
  string DeviceId,
  string Kind,
  string ServerId,
  string DeviceGeneration,
  ulong AssignmentRevision,
  IReadOnlyList<string> RequiredExecutors,
  IReadOnlyList<NodeDevicePurgeExecutorStop> Executors);

/// <summary>
/// Confirms that this process stopped its part of a device whose history is being purged. The
/// process is responsible for having removed the device from its working set and queued work
/// before calling ConfirmPendingAsync; the optional guard lets a service finish a local background
/// job (for example cancel an edge-import queue) before confirming.
/// </summary>
public sealed class NodeDevicePurgeStopReporter(
  string executorId,
  Func<CancellationToken, Task<IReadOnlyList<NodeDevicePurgeBarrier>>> listAsync,
  Func<NodeDevicePurgeBarrier, CancellationToken, Task> reportAsync,
  ILogger logger,
  Func<string, CancellationToken, Task<bool>>? canConfirmAsync = null)
{
  public async Task ConfirmPendingAsync(
    CancellationToken ct, IReadOnlyCollection<string>? reconciledDevices = null)
  {
    IReadOnlyList<NodeDevicePurgeBarrier> barriers;
    try
    {
      barriers = await listAsync(ct);
    }
    catch (OperationCanceledException) when (ct.IsCancellationRequested)
    {
      throw;
    }
    catch (Exception ex)
    {
      logger.LogDebug(ex, "Device purge barrier list could not be read for executor '{ExecutorId}'", executorId);
      return;
    }

    foreach (var barrier in barriers)
    {
      if (!barrier.RequiredExecutors.Contains(executorId, StringComparer.Ordinal))
        continue;
      if (reconciledDevices is not null
          && !reconciledDevices.Contains(barrier.DeviceId, StringComparer.OrdinalIgnoreCase))
        continue;
      if (barrier.Executors.Any(e =>
            string.Equals(e.ExecutorId, executorId, StringComparison.Ordinal) &&
            e.Error.Length == 0))
        continue;
      try
      {
        if (canConfirmAsync is not null && !await canConfirmAsync(barrier.DeviceId, ct))
          continue;
        await reportAsync(barrier, ct);
      }
      catch (OperationCanceledException) when (ct.IsCancellationRequested)
      {
        throw;
      }
      catch (Exception ex)
      {
        logger.LogWarning(
          ex, "Could not confirm device purge stop for '{DeviceId}' by '{ExecutorId}'",
          barrier.DeviceId, executorId);
      }
    }
  }
}
