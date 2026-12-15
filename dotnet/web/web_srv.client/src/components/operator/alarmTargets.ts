import type { MapAlarm } from '../../dto/mapDtos'

/** Critical before warning: an operator stops for the first and queues behind it. */
const severityRank = (alarm: MapAlarm): number => (alarm.severity === 'critical' ? 0 : 1)

/** Unknown times go last: an alarm that says when it was raised is easier to trust than one that does not. */
const raisedAt = (alarm: MapAlarm): number => {
  const time = alarm.raisedAt ? Date.parse(alarm.raisedAt) : Number.NaN
  return Number.isNaN(time) ? Number.POSITIVE_INFINITY : time
}

/**
 * The object the Alarms tab should take the operator to: that of the first active alarm in the
 * current area, critical ones first and the oldest first within a severity, one object at a time.
 * The object already selected is skipped, so pressing the button again moves on rather than
 * staying where it is; an alarm with no object names nothing to select.
 */
export function nextAlarmObject(
  alarms: readonly MapAlarm[], currentObjectId: string | null,
): string | null {
  const candidates = alarms
    .map((alarm, index) => ({ alarm, index }))
    .filter(({ alarm }) => alarm.status === 'active'
      && !!alarm.objectId
      && alarm.objectId !== currentObjectId)
    .sort((a, b) => {
      const severity = severityRank(a.alarm) - severityRank(b.alarm)
      if (severity !== 0) return severity
      const timeA = raisedAt(a.alarm)
      const timeB = raisedAt(b.alarm)
      if (timeA !== timeB) return timeA < timeB ? -1 : 1
      return a.index - b.index
    })

  return candidates[0]?.alarm.objectId ?? null
}
