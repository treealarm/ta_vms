import { describe, expect, it } from 'vitest'
import { nextAlarmObject } from './alarmTargets'
import type { MapAlarm } from '../../dto/mapDtos'

const critical = 'critical'
const warning = 'warning'
const active = 'active'
const acknowledged = 'acknowledged'
const warehouse = 'warehouse'
const yard = 'yard'
const gate = 'gate'
const old = '2026-12-05T08:00:00Z'
const middle = '2026-12-05T09:00:00Z'
const recent = '2026-12-05T10:00:00Z'

const alarm = (fields: Partial<MapAlarm>): MapAlarm => ({
  status: active,
  severity: warning,
  ...fields,
})

describe('the next alarming object', () => {
  it('takes the critical alarm before an older warning', () => {
    const alarms = [
      alarm({ objectId: warehouse, severity: warning, raisedAt: old }),
      alarm({ objectId: yard, severity: critical, raisedAt: recent }),
    ]

    expect(nextAlarmObject(alarms, null)).toBe(yard)
  })

  it('takes the oldest critical alarm first', () => {
    const alarms = [
      alarm({ objectId: warehouse, severity: critical, raisedAt: recent }),
      alarm({ objectId: yard, severity: critical, raisedAt: old }),
      alarm({ objectId: gate, severity: critical, raisedAt: middle }),
    ]

    expect(nextAlarmObject(alarms, null)).toBe(yard)
  })

  it('moves to the next object when the selected one is already alarming', () => {
    const alarms = [
      alarm({ objectId: warehouse, severity: critical, raisedAt: old }),
      alarm({ objectId: yard, severity: warning, raisedAt: recent }),
    ]

    expect(nextAlarmObject(alarms, warehouse)).toBe(yard)
  })

  it('names an object once, by its highest-priority alarm', () => {
    const alarms = [
      alarm({ objectId: warehouse, severity: warning, raisedAt: old }),
      alarm({ objectId: warehouse, severity: critical, raisedAt: recent }),
      alarm({ objectId: yard, severity: warning, raisedAt: middle }),
    ]

    expect(nextAlarmObject(alarms, null)).toBe(warehouse)
  })

  it('ignores rows that are not active', () => {
    const alarms = [
      alarm({ objectId: warehouse, status: acknowledged }),
      alarm({ objectId: yard, status: 'closed' }),
      alarm({ objectId: gate, status: 'returned' }),
    ]

    expect(nextAlarmObject(alarms, null)).toBeNull()
  })

  it('ignores an alarm that names no object', () => {
    expect(nextAlarmObject([alarm({ raisedAt: old })], null)).toBeNull()
  })

  it('answers nothing when the selected object is the only one alarming', () => {
    const alarms = [alarm({ objectId: warehouse })]
    expect(nextAlarmObject(alarms, warehouse)).toBeNull()
  })
})
