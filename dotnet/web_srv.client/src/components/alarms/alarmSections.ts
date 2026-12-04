import type { TFunction } from 'i18next'
import type { MapAlarm, MapMarker } from '../../dto/mapDtos'
import { ALARM_COLOR, FAULT_COLOR } from '../../map/nodeStyle'
import type { MapObjectItem, MapObjectSection } from '../maps/MapObjectList'
import { ackBlockedKey, isFault, resetBlockedKey } from './alarmActions'

/**
 * The one place the alarm queue is cut into the sections an operator reads: faults apart, then one
 * section per zone — the node whose armed property settles each device's arming — and a section
 * for alarms found by no zone. The map's list and the workplace's Alarms tab both build their
 * sections here, so a zone and its "accept all" cannot mean two different things in two screens.
 */

export type AlarmSectionsContext = {
  t: TFunction
  markers: Record<string, MapMarker>
  cameraName: (cameraId: string) => string | undefined
  spaceName: (id: string) => string | undefined
  selectedId: string | null
  onSelect: (alarm: MapAlarm) => void
  onHandle: (alarm: MapAlarm) => void
  onAcknowledgeZone: (zoneId: string, title: string, alarms: MapAlarm[]) => void
}

const clock = (iso: string) =>
  new Date(iso).toLocaleTimeString([], { hour: '2-digit', minute: '2-digit' })

function secondary(alarm: MapAlarm, t: TFunction): string {
  return [
    t(`alarms.source.${alarm.source || 'sensor'}`),
    t(`alarms.status.${alarm.status || 'active'}`),
    t(`alarms.severity.${alarm.severity || 'warning'}`),
    alarm.status === 'closed' && alarm.closeReason === 'reset' ? t('alarms.closeReason.reset') : '',
    alarm.raisedAt ? clock(alarm.raisedAt) : '',
  ].filter(Boolean).join(' · ')
}

function item(alarm: MapAlarm, ctx: AlarmSectionsContext): MapObjectItem {
  const t = ctx.t
  const nodeId = alarm.objectId ?? ''
  const marker = ctx.markers[nodeId]
  const cameraId = alarm.cameraId || marker?.cameraId
  const active = alarm.status !== 'closed'
  // A returned fault is settled by a reset; an active one is acknowledged like any alarm.
  const fault = isFault(alarm)
  const reset = fault && alarm.status === 'returned'
  const blocked = reset ? resetBlockedKey(alarm) : ackBlockedKey(alarm)
  const colour = fault ? FAULT_COLOR : ALARM_COLOR

  return {
    key: alarm.id ?? `${nodeId}:${alarm.raisedAt}`,
    primary: alarm.objectName || marker?.name || (cameraId ? ctx.cameraName(cameraId) : '') || nodeId,
    secondary: secondary(alarm, t),
    dot: active ? colour : `${colour}66`,
    selected: nodeId === ctx.selectedId,
    onClick: () => ctx.onSelect(alarm),
    action: {
      title: blocked ? t(blocked) : t(reset ? 'alarms.resetHint' : 'alarms.acknowledgeHint'),
      label: t(reset ? 'alarms.reset' : 'alarms.acknowledge'),
      icon: undefined,
      disabled: !!blocked,
      onClick: () => ctx.onHandle(alarm),
    },
  }
}

/**
 * The queue as sections. Faults come first and apart: they are not a guarded device's condition,
 * are not accepted with a zone, and "accept all" never touches one. A zone with any alarm on guard
 * needs one comment for the whole pass, which the caller's dialog asks for.
 */
export function alarmSections(
  alarms: readonly MapAlarm[],
  ctx: AlarmSectionsContext,
): MapObjectSection[] {
  const t = ctx.t
  const faults = alarms.filter(isFault)
  const sections: MapObjectSection[] = faults.length > 0
    ? [{ title: t('maps.faults'), items: faults.map((alarm) => item(alarm, ctx)) }]
    : []

  const groups = new Map<string, MapAlarm[]>()
  for (const alarm of alarms.filter((row) => !isFault(row))) {
    const zone = alarm.armingSourceObjectId ?? ''
    const bucket = groups.get(zone)
    if (bucket) bucket.push(alarm)
    else groups.set(zone, [alarm])
  }

  const ordered = [...groups.entries()].sort(
    (a, b) => (a[0] === '' ? 1 : 0) - (b[0] === '' ? 1 : 0))

  for (const [zoneId, rows] of ordered) {
    const title = zoneId
      ? ctx.markers[zoneId]?.name || ctx.spaceName(zoneId) || zoneId
      : t('maps.alarmsUnguarded')
    sections.push({
      title,
      hint: zoneId ? t('maps.alarmsZoneHint') : t('maps.alarmsUnguardedHint'),
      action: zoneId
        ? {
            title: t('control.acknowledgeAll'),
            label: t('control.acknowledgeAll'),
            onClick: () => ctx.onAcknowledgeZone(zoneId, title, rows),
          }
        : undefined,
      items: rows.map((alarm) => item(alarm, ctx)),
    })
  }

  return sections
}
