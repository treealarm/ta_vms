using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using VmsMap.Clients;
using VmsMap.Db;

namespace VmsMap.Adapter
{
  internal sealed class DbAcceptedRetentionJournal(VmsMapDbContext db) : IAcceptedRetentionJournal
  {
    private const string RetentionEpisodeKind = "retention.episode";

    public async Task<AcceptedRetentionRevision?> FindAsync(string eventUuid, CancellationToken ct)
    {
      if (!Guid.TryParse(eventUuid, out var id))
        return null;

      var tombstone = await db.JournalTombstones.AsNoTracking()
        .FirstOrDefaultAsync(t => t.target_kind == RetentionEpisodeKind && t.target_uuid == id, ct);
      if (tombstone is not null)
      {
        await ClearUnknownTailAsync(id, ct);
        return new AcceptedRetentionRevision(
          id.ToString("D"), "", null, DateTime.MinValue, DateTime.MinValue, null, true,
          long.MaxValue, Tombstoned: true);
      }

      var row = await db.RetentionEpisodes.AsNoTracking()
        .FirstOrDefaultAsync(e => e.event_uuid == id, ct);
      if (row is null)
      {
        await MarkUnknownTailAsync(id, Guid.Empty, ct);
        return null;
      }

      await ClearUnknownTailAsync(id, ct);
      return new AcceptedRetentionRevision(
        row.event_uuid.ToString("D"),
        row.camera_id.ToString("D"),
        row.stream_name,
        DateTime.SpecifyKind(row.alarm_start_ts, DateTimeKind.Utc),
        DateTime.SpecifyKind(row.expected_end_ts, DateTimeKind.Utc),
        row.trigger,
        row.raise_alarm,
        row.revision);
    }

    public async Task MarkUnknownTailAsync(Guid eventUuid, Guid objectId, CancellationToken ct)
    {
      var row = await db.RetentionSweepUnknowns.FirstOrDefaultAsync(x => x.event_uuid == eventUuid, ct);
      if (row is null)
      {
        db.RetentionSweepUnknowns.Add(new DBRetentionSweepUnknown
        {
          event_uuid = eventUuid,
          object_id = objectId,
          last_checked_at = DateTime.UtcNow,
        });
      }
      else
      {
        row.last_checked_at = DateTime.UtcNow;
        if (objectId != Guid.Empty)
          row.object_id = objectId;
      }
      await db.SaveChangesAsync(ct);
    }

    public async Task ClearUnknownTailAsync(Guid eventUuid, CancellationToken ct)
    {
      var row = await db.RetentionSweepUnknowns.FirstOrDefaultAsync(x => x.event_uuid == eventUuid, ct);
      if (row is null)
        return;
      db.RetentionSweepUnknowns.Remove(row);
      await db.SaveChangesAsync(ct);
    }
  }
}
