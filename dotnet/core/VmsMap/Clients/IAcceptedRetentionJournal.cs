using System;
using System.Threading;
using System.Threading.Tasks;

namespace VmsMap.Clients
{
  /// <summary>
  /// The accepted outbound journal's retention revision by episode UUID (plan 47g). The sweep and
  /// the alarm entry read this instead of asking the camera's current VmsFs, which may have moved
  /// or lost the episode since.
  /// </summary>
  public sealed record AcceptedRetentionRevision(
    string EventUuid,
    string CameraId,
    string? StreamName,
    DateTime AlarmStartTs,
    DateTime ExpectedEndTs,
    string? Trigger,
    bool RaiseAlarm,
    long Revision,
    bool Tombstoned = false);

  public interface IAcceptedRetentionJournal
  {
    /// <summary>The accepted revision of the episode; null when no revision was received yet.</summary>
    Task<AcceptedRetentionRevision?> FindAsync(string eventUuid, CancellationToken ct);

    /// <summary>Marks an alarm whose accepted revision is missing separately from a confirmed end.</summary>
    Task MarkUnknownTailAsync(Guid eventUuid, Guid objectId, CancellationToken ct);

    /// <summary>Clears the unknown-tail note once a revision is accepted.</summary>
    Task ClearUnknownTailAsync(Guid eventUuid, CancellationToken ct);
  }
}
