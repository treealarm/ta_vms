using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using VmsMap.Db;

namespace VmsMap.Adapter
{
  /// <summary>
  /// Keeps a zone's fire alarm rows in step with the state the snapshot just wrote. One zone has
  /// at most one condition of each kind: alarm, pre-alarm and the panel's own fault. A transition
  /// returns the rows it no longer represents and raises the one it does; it never closes a fire
  /// alarm — the panel resets its condition, the operator closes the VMS record.
  /// </summary>
  /// <remarks>
  /// Called after the snapshot transaction for the zones a successful manifest listed. An
  /// unreachable panel changes nothing here: losing the connection is not the condition clearing.
  /// A zone that vanished from the manifest keeps its fire rows; the separate <c>source='fault'</c>
  /// alarm says the device no longer reports it.
  /// </remarks>
  internal sealed class FireAlarmService
  {
    public const string AlarmTrigger = "fire_alarm";
    public const string PrealarmTrigger = "fire_prealarm";
    public const string FaultTrigger = "fire_fault";

    public static string DedupKey(string kind, Guid objectId) => $"fire:{kind}:{objectId}";

    private readonly VmsMapDbContext _db;
    private readonly AlarmStore _alarms;

    public FireAlarmService(VmsMapDbContext db, AlarmStore alarms)
    {
      _db = db ?? throw new ArgumentNullException(nameof(db));
      _alarms = alarms ?? throw new ArgumentNullException(nameof(alarms));
    }

    public async Task ApplyAsync(
      IReadOnlyCollection<(Guid ObjectId, string? State)> zones, CancellationToken ct)
    {
      if (zones.Count == 0)
        return;

      var ids = zones.Select(zone => zone.ObjectId).Distinct().ToList();
      var open = await _db.Alarms.AsNoTracking()
        .Where(a => ids.Contains(a.object_id)
                    && a.source == AlarmSource.Fire
                    && a.status != AlarmStatus.Closed)
        .ToListAsync(ct);
      var byObject = open
        .GroupBy(a => a.object_id)
        .ToDictionary(group => group.Key, group => group.ToList());

      foreach (var (objectId, state) in zones)
      {
        // An unknown profile value is not NORM: leave the rows alone rather than invent a change.
        if (state is not (FireStateTranslator.Norm
            or FireStateTranslator.FireAlarm
            or FireStateTranslator.FirePrealarm
            or FireStateTranslator.FireFault))
          continue;

        var desired = Desired(state);
        byObject.TryGetValue(objectId, out var existing);
        existing ??= [];

        foreach (var alarm in existing)
        {
          if (desired is { } wanted
              && string.Equals(alarm.dedup_key, DedupKey(wanted.Kind, objectId), StringComparison.Ordinal))
            continue;

          if (alarm.condition_active)
            await _alarms.NormalFireAsync(objectId, alarm.dedup_key, ct);
        }

        if (desired is { } next)
        {
          await _alarms.RaiseAsync(new RaiseAlarmSpec(
            ObjectId: objectId,
            Source: AlarmSource.Fire,
            DedupKey: DedupKey(next.Kind, objectId),
            Severity: next.Severity,
            Trigger: next.Trigger), ct);
        }
      }
    }

    private static (string Kind, string Severity, string Trigger)? Desired(string state) => state switch
    {
      FireStateTranslator.FireAlarm => ("alarm", AlarmSeverity.Critical, AlarmTrigger),
      FireStateTranslator.FirePrealarm => ("prealarm", AlarmSeverity.Warning, PrealarmTrigger),
      FireStateTranslator.FireFault => ("fault", AlarmSeverity.Warning, FaultTrigger),
      _ => null,
    };
  }
}
