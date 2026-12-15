import { describe, expect, it } from 'vitest'
import type { TFunction } from 'i18next'
import type { MapAlarm, MapMarker } from '../../dto/mapDtos'
import { alarmSections, type AlarmSectionsContext } from './alarmSections'

// The builder only asks the translator for keys; returning the key keeps the assertions about
// structure, which is what it owns.
const t = ((key: string) => key) as unknown as TFunction

const zoneId = 'zone'
const marker = (id: string, name: string): MapMarker => ({ id, name, nodeKind: 'space' })

const alarm = (id: string, objectId: string, extra: Partial<MapAlarm> = {}): MapAlarm => ({
  id,
  objectId,
  status: 'active',
  source: 'sensor',
  objectName: `node ${objectId}`,
  ...extra,
})

const context = (overrides: Partial<AlarmSectionsContext> = {}): AlarmSectionsContext => ({
  t,
  markers: { [zoneId]: marker(zoneId, 'floor') },
  cameraName: () => undefined,
  spaceName: () => undefined,
  selectedId: null,
  onSelect: () => undefined,
  onHandle: () => undefined,
  onAcknowledgeZone: () => undefined,
  ...overrides,
})

describe('alarm sections', () => {
  it('puts faults first and apart, then the zones, then the unguarded', () => {
    const sections = alarmSections([
      alarm('unguarded', 'lone'),
      alarm('zone-alarm', 'sensor', { armingSourceObjectId: zoneId }),
      alarm('fault', 'part', { source: 'fault' }),
    ], context())

    expect(sections.map((section) => section.title)).toEqual([
      'maps.faults',
      'floor',
      'maps.alarmsUnguarded',
    ])
    expect(sections[0].items.map((item) => item.key)).toEqual(['fault'])
    expect(sections[1].items.map((item) => item.key)).toEqual(['zone-alarm'])
    expect(sections[2].items.map((item) => item.key)).toEqual(['unguarded'])
  })

  it('offers accept-all only on a zone section', () => {
    const seen: string[] = []
    const sections = alarmSections([
      alarm('zone-alarm', 'sensor', { armingSourceObjectId: zoneId }),
      alarm('unguarded', 'lone'),
    ], context({ onAcknowledgeZone: (id) => seen.push(id) }))

    const zone = sections.find((section) => section.title === 'floor')
    const unguarded = sections.find((section) => section.title === 'maps.alarmsUnguarded')
    zone?.action?.onClick()
    expect(seen).toEqual([zoneId])
    expect(unguarded?.action).toBeUndefined()
  })

  it('marks the row of the selected node', () => {
    const sections = alarmSections(
      [alarm('zone-alarm', 'sensor', { armingSourceObjectId: zoneId })],
      context({ selectedId: 'sensor' }))

    const zone = sections.find((section) => section.title === 'floor')
    expect(zone?.items[0].selected).toBe(true)
  })

  it('hands a row to the handler without selecting it', () => {
    const handled: string[] = []
    const sections = alarmSections(
      [alarm('zone-alarm', 'sensor', { armingSourceObjectId: zoneId })],
      context({ onHandle: (row) => handled.push(row.id ?? '') }))

    const zone = sections.find((section) => section.title === 'floor')
    zone?.items[0].action?.onClick()
    expect(handled).toEqual(['zone-alarm'])
  })

  it('answers no section for an empty queue', () => {
    expect(alarmSections([], context())).toEqual([])
  })
})
