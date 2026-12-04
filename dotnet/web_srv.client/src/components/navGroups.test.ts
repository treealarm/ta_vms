import { describe, expect, it } from 'vitest'

import {
  ADMIN_NAV_GROUPS,
  OPERATOR_STATIC_NAV_GROUPS,
  ancestorsOf,
  monitorKey,
  operatorNavGroups,
  operatorSelectedKey,
  resolveMonitorId,
  slugKey,
} from './navGroups'
import type { NavBranch, NavGroup, NavLeaf, NavNode } from './navGroups'

const leavesOf = (nodes: readonly NavNode[]): NavLeaf[] =>
  nodes.flatMap((node) =>
    node.type === 'leaf' ? [node] : node.type === 'branch' ? leavesOf(node.children) : [],
  )

const slugsOf = (groups: readonly NavGroup[]) =>
  groups.flatMap((group) => [
    ...(group.slug ? [group.slug] : []),
    ...leavesOf(group.items).flatMap((leaf) => (leaf.slug ? [leaf.slug] : [])),
  ])

const branchOf = (nodes: readonly NavNode[], key: string): NavBranch => {
  const branch = nodes.find((node): node is NavBranch => node.type === 'branch' && node.key === key)
  if (!branch) throw new Error(`missing branch ${key}`)
  return branch
}

const branchLeaves = (branch: NavBranch) => leavesOf(branch.children)

const wall = (monitorId: string) => ({ monitorId, name: `wall ${monitorId}` })
const board = (monitorId: string) => ({ monitorId, name: `board ${monitorId}` })
const wallMonitor = (monitorId: string) => ({ monitorId, kind: 'wall' as const })
const boardMonitor = (monitorId: string) => ({ monitorId, kind: 'investigation' as const })

describe('navigation groups', () => {
  it('gives every admin tab a group and lists it once', () => {
    const slugs = slugsOf(ADMIN_NAV_GROUPS)
    expect(slugs).toEqual([
      'cameras', 'onvif-settings', 'mediamtx',
      'maps', 'nodes',
      'monitors',
      'storages', 'recording', 'schedules', 'edge-archive',
      'onvif', 'event-routing', 'analytics',
      'deployment',
    ])
    expect(new Set(slugs).size).toBe(slugs.length)
    expect(ADMIN_NAV_GROUPS).toHaveLength(6)
  })

  it('gives every static operator page a group and lists it once', () => {
    const slugs = slugsOf(OPERATOR_STATIC_NAV_GROUPS)
    expect(slugs).toEqual(['map', 'events', 'object-findings', 'gaps'])
    expect(new Set(slugs).size).toBe(slugs.length)
    expect(OPERATOR_STATIC_NAV_GROUPS).toHaveLength(2)
  })

  it('names every group in the locale file', () => {
    const groups = [...ADMIN_NAV_GROUPS, ...OPERATOR_STATIC_NAV_GROUPS]
    for (const group of groups) {
      // A collapsible group is titled by its section; a single-page group borrows the page's label.
      const prefix = group.target ? 'nav.' : 'nav.groups.'
      expect(group.titleKey.startsWith(prefix)).toBe(true)
    }
  })

  it('stands a group with a single page as that page', () => {
    for (const group of [...ADMIN_NAV_GROUPS, ...OPERATOR_STATIC_NAV_GROUPS]) {
      if (group.target) expect(group.items).toHaveLength(0)
      else expect(group.items.length).toBeGreaterThan(1)
    }
  })
})

describe('operator tree', () => {
  const wallOne = wall('w1')
  const wallTwo = wall('w2')
  const boardOne = board('b1')

  it('hangs the walls and the investigation boards under Live', () => {
    const groups = operatorNavGroups([wallOne, wallTwo], [boardOne])
    expect(groups.map((group) => group.key)).toEqual(['live', 'objects', 'events-archive'])

    const live = groups[0]
    const leaves = leavesOf(live.items)
    expect(leaves.map((leaf) => leaf.key)).toEqual([
      monitorKey(wallOne.monitorId),
      monitorKey(wallTwo.monitorId),
      monitorKey(boardOne.monitorId),
    ])
    expect(leaves[0].label).toBe(wallOne.name)
    expect(leaves[0].target).toBe(`/operator/monitors?monitorId=${wallOne.monitorId}`)

    const investigations = branchOf(live.items, 'investigations')
    expect(investigations.labelKey).toBe('nav.investigations')
    expect(investigations.target).toBe('/operator/investigations')
    expect(branchLeaves(investigations)).toEqual([
      expect.objectContaining({ target: `/operator/investigations?monitorId=${boardOne.monitorId}` }),
    ])
  })

  it('explains an empty wall or board list with a placeholder', () => {
    const live = operatorNavGroups([], [])[0]
    expect(live.items[0]).toMatchObject({
      type: 'placeholder',
      key: 'placeholder:walls',
      labelKey: 'monitors.noMonitors',
    })
    const investigations = branchOf(live.items, 'investigations')
    expect(investigations.children[0]).toMatchObject({
      type: 'placeholder',
      key: 'placeholder:boards',
      labelKey: 'monitors.noBoards',
    })
  })

  it('keeps every node key unique', () => {
    const groups = operatorNavGroups([wallOne, wallTwo], [boardOne])
    const keys = groups.flatMap((group) => [
      group.key,
      ...group.items.flatMap((node) =>
        node.type === 'branch' ? [node.key, ...branchLeaves(node).map((leaf) => leaf.key)] : [node.key],
      ),
    ])
    expect(new Set(keys).size).toBe(keys.length)
  })
})

describe('selection helpers', () => {
  it('falls back to the first monitor only when the requested one is gone', () => {
    const monitors = [wallMonitor('w1'), wallMonitor('w2')]
    expect(resolveMonitorId(monitors, 'w2')).toBe('w2')
    expect(resolveMonitorId(monitors, 'gone')).toBe('w1')
    expect(resolveMonitorId(monitors, null)).toBe('w1')
    expect(resolveMonitorId([], null)).toBeNull()
  })

  it('names the leaf the route shows', () => {
    const monitors = [wallMonitor('w1'), wallMonitor('w2'), boardMonitor('b1')]
    expect(operatorSelectedKey('monitors', monitors, 'w2')).toBe(monitorKey('w2'))
    expect(operatorSelectedKey('monitors', monitors, 'gone')).toBe(monitorKey('w1'))
    expect(operatorSelectedKey('monitors', [boardMonitor('b1')], null)).toBe(slugKey('monitors'))
    expect(operatorSelectedKey('investigations', monitors, 'b1')).toBe(monitorKey('b1'))
    expect(operatorSelectedKey('investigations', monitors, null)).toBe(monitorKey('b1'))
    expect(operatorSelectedKey('investigations', [wallMonitor('w1')], null)).toBe('investigations')
    expect(operatorSelectedKey('events', monitors, null)).toBe(slugKey('events'))
    // The Control page has no navigation item; it selects the Objects group.
    expect(operatorSelectedKey('control', monitors, null)).toBe(slugKey('map'))
  })

  it('opens only the branches on the way to the selection', () => {
    const live = operatorNavGroups([wall('w1')], [board('b1')])

    expect(ancestorsOf(ADMIN_NAV_GROUPS, slugKey('cameras'))).toEqual(new Set(['devices']))
    expect(ancestorsOf(live, monitorKey('w1'))).toEqual(new Set(['live']))
    expect(ancestorsOf(live, monitorKey('b1'))).toEqual(new Set(['live', 'investigations']))
    expect(ancestorsOf(live, 'investigations')).toEqual(new Set(['live', 'investigations']))
    expect(ancestorsOf(live, null)).toEqual(new Set())
    expect(ancestorsOf(live, 'unknown')).toEqual(new Set())
  })
})
