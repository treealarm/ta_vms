using Microsoft.Extensions.Logging;

namespace VmsLog;

public sealed record NodeAssignmentExecutorStop(
  string ExecutorId, string Error, DateTime UpdatedAt);

public sealed record NodeAssignmentStop(
  string MoveId,
  string CameraId,
  ulong AssignmentRevision,
  string ServerId,
  bool Complete,
  IReadOnlyList<string> RequiredExecutors,
  IReadOnlyList<NodeAssignmentExecutorStop> Executors);

/// <summary>
/// Confirms that this process has stopped its part of a camera whose Site move operation is
/// draining the old node. The process is responsible for having removed the camera and stopped
/// its own writers before calling ConfirmPendingAsync; the optional guard lets a service hold the
/// confirmation back while a local background job still runs.
/// </summary>
public sealed class NodeCameraAssignmentStopReporter(
  string executorId,
  Func<CancellationToken, Task<IReadOnlyList<NodeAssignmentStop>>> listAsync,
  Func<NodeAssignmentStop, CancellationToken, Task> reportAsync,
  ILogger logger,
  Func<string, CancellationToken, Task<bool>>? canConfirmAsync = null)
{
  public async Task ConfirmPendingAsync(
    CancellationToken ct, IReadOnlyCollection<string>? reconciledCameras = null)
  {
    IReadOnlyList<NodeAssignmentStop> stops;
    try
    {
      stops = await listAsync(ct);
    }
    catch (OperationCanceledException) when (ct.IsCancellationRequested)
    {
      throw;
    }
    catch (Exception ex)
    {
      logger.LogDebug(ex, "Assignment stop list could not be read for executor '{ExecutorId}'", executorId);
      return;
    }

    foreach (var stop in stops)
    {
      if (!stop.RequiredExecutors.Contains(executorId, StringComparer.Ordinal))
        continue;
      if (reconciledCameras is not null
          && !reconciledCameras.Contains(stop.CameraId, StringComparer.OrdinalIgnoreCase))
        continue;
      if (stop.Executors.Any(e =>
            string.Equals(e.ExecutorId, executorId, StringComparison.Ordinal) &&
            e.Error.Length == 0))
        continue;
      try
      {
        if (canConfirmAsync is not null && !await canConfirmAsync(stop.CameraId, ct))
          continue;
        await reportAsync(stop, ct);
      }
      catch (OperationCanceledException) when (ct.IsCancellationRequested)
      {
        throw;
      }
      catch (Exception ex)
      {
        logger.LogWarning(
          ex, "Could not confirm camera '{CameraId}' stop for move {MoveId} by '{ExecutorId}'",
          stop.CameraId, stop.MoveId, executorId);
      }
    }
  }
}
