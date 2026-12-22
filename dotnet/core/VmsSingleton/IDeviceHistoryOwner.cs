namespace VmsSingleton;

/// <summary>
/// One service that stores part of a device's history and can erase it in bounded, idempotent
/// batches. The permanent-delete orchestrator calls every owner in a fixed order and removes the
/// registry row only after each of them reports that nothing is left.
/// </summary>
public interface IDeviceHistoryOwner
{
  /// <summary>A label for logs, not an address.</summary>
  string Name { get; }

  /// <summary>
  /// Removes at most one batch of this device's data and answers whether any work remains for it.
  /// False means the owner has nothing left for the device. Temporary failures are thrown as
  /// exceptions; the orchestrator treats them as not finished and retries on the next pass.
  /// </summary>
  Task<bool> PurgeBatchAsync(
    string kind, string id, int batchSize, CancellationToken ct);
}
