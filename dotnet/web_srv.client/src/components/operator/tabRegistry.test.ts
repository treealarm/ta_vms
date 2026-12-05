import { describe, expect, it } from 'vitest'
import { operatorTabs } from './tabRegistry'
import type { MapNodeKind } from '../../dto/mapDtos'

const everyKind: readonly (MapNodeKind | undefined)[] = [
  undefined, 'space', 'diagram', 'figure', 'camera', 'part', 'landmark', 'object',
]

const keys = (kind: MapNodeKind | undefined) => operatorTabs(kind).map((tab) => tab.key)

describe('operator tabs', () => {
  it('offers every way of working, whatever the object is', () => {
    for (const kind of everyKind) {
      expect(keys(kind)).toEqual(['overview', 'map', 'states', 'alarms', 'control'])
    }
  })

  it('names the canvas a schema only for a diagram', () => {
    const mapLabel = (kind: MapNodeKind) =>
      operatorTabs(kind).find((tab) => tab.key === 'map')?.labelKey

    expect(mapLabel('diagram')).toBe('operator.tab.diagram')
    expect(mapLabel('space')).toBe('operator.tab.map')
    expect(mapLabel('camera')).toBe('operator.tab.map')
  })
})
