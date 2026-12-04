import { describe, expect, it } from 'vitest'
import { defaultTabFor, tabsForNode } from './tabRegistry'

const keys = (tabs: ReturnType<typeof tabsForNode>) => tabs.map((tab) => tab.key)

describe('operator tabs', () => {
  it('gives a space its canvas, its tables and its control surface', () => {
    expect(keys(tabsForNode('space', undefined)))
      .toEqual(['overview', 'map', 'states', 'alarms', 'control'])
  })

  it('gives control only to an armable container', () => {
    expect(keys(tabsForNode('figure', undefined))).toEqual(['overview', 'map', 'states', 'alarms'])
    expect(keys(tabsForNode('figure', { armable: true })))
      .toEqual(['overview', 'map', 'states', 'alarms', 'control'])
    expect(keys(tabsForNode('object', { armable: true })))
      .toEqual(['overview', 'states', 'alarms', 'control'])
  })

  it('gives a diagram its schema tab by kind', () => {
    const tabs = tabsForNode('diagram', undefined)
    expect(keys(tabs)).toEqual(['overview', 'map', 'states', 'alarms'])
    expect(tabs[1].labelKey).toBe('operator.tab.diagram')
  })

  it('waits for the placement before giving a camera a map', () => {
    expect(keys(tabsForNode('camera', undefined))).toEqual(['overview', 'states', 'alarms'])
    expect(keys(tabsForNode('camera', null))).toEqual(['overview', 'states', 'alarms'])
    expect(keys(tabsForNode('camera', { canLocate: true })))
      .toEqual(['overview', 'states', 'alarms', 'map'])
  })

  it('reads a part through the camera it belongs to', () => {
    expect(keys(tabsForNode('part', { canLocate: true })))
      .toEqual(['overview', 'states', 'alarms', 'map'])
  })

  it('keeps the map for a landmark and drops it for a server-like object', () => {
    expect(keys(tabsForNode('landmark', undefined))).toEqual(['overview', 'map'])
    expect(keys(tabsForNode('object', undefined))).toEqual(['overview', 'states', 'alarms'])
  })

  it('opens the overview unless the list says otherwise', () => {
    expect(defaultTabFor(tabsForNode('camera', { canLocate: true }))).toBe('overview')
  })
})
