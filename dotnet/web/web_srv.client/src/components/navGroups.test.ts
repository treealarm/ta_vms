import { describe, expect, it } from 'vitest'

import {
  ADMIN_NAV_GROUPS,
  ancestorsOf,
  monitorKey,
  operatorNavGroups,
  operatorSelectedKey,
  operatorTabKey,
  resolveMonitorId,
  slugKey,
} from './navGroups'
import type {
  NavBranch, NavGroup, NavLeaf, NavNode, OperatorSituationOptions,
} from './navGroups'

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

const floor = 'floor'

/** The five ways of working a space offers, in the registry's order. */
const allTabs = [
  { key: 'overview' as const, labelKey: 'operator.tab.overview' },
  { key: 'map' as const, labelKey: 'operator.tab.map' },
  { key: 'states' as const, labelKey: 'operator.tab.states' },
  { key: 'alarms' as const, labelKey: 'operator.tab.alarms' },
  { key: 'control' as const, labelKey: 'operator.tab.control' },
]

const situationOf = (
  overrides: Partial<OperatorSituationOptions> = {},
): OperatorSituationOptions => ({ nodeId: floor, scope: 'context', tabs: allTabs, ...overrides })

const operatorGroups = (options = situationOf()) =>
  operatorNavGroups([wall('w1')], [board('b1')], options)

describe('navigation groups', () => {
  it('gives every admin tab a group and lists it once', () => {
    const slugs = slugsOf(ADMIN_NAV_GROUPS)
    expect(slugs).toEqual([
      'devices', 'trash', 'onvif-settings', 'mediamtx',
      'maps', 'nodes',
      'monitors',
      'storages', 'recording', 'schedules', 'edge-archive',
      'onvif', 'event-routing', 'analytics',
      'deployment', 'users', 'integrations',
    ])
    expect(new Set(slugs).size).toBe(slugs.length)
    expect(ADMIN_NAV_GROUPS).toHaveLength(6)
  })

  it('gives every admin navigation node a thematic icon', () => {
    for (const group of ADMIN_NAV_GROUPS) {
      expect(group.icon, group.key).toBeTruthy()
      for (const leaf of leavesOf(group.items)) {
        expect(leaf.icon, leaf.key).toBeTruthy()
      }
    }
  })

  it('names every group in the locale file', () => {
    const groups = [...ADMIN_NAV_GROUPS, ...operatorGroups()]
    for (const group of groups) {
      // A collapsible group is titled by its section; a single-page group borrows the page's label.
      const prefix = group.target ? 'nav.' : 'nav.groups.'
      expect(group.titleKey.startsWith(prefix)).toBe(true)
    }
  })

  it('stands an admin group with a single page as that page', () => {
    for (const group of ADMIN_NAV_GROUPS) {
      if (group.target) expect(group.items).toHaveLength(0)
      else expect(group.items.length).toBeGreaterThan(1)
    }
  })
})

describe('operator situation group', () => {
  it('leads the navigation with the selected object tabs', () => {
    expect(operatorGroups().map((group) => group.key))
      .toEqual(['situation', 'video', 'events-archive'])

    const situation = operatorGroups()[0]
    expect(situation.titleKey).toBe('nav.groups.situation')
    const leaves = leavesOf(situation.items)
    expect(leaves.map((leaf) => leaf.key)).toEqual(allTabs.map((tab) => operatorTabKey(tab.key)))
    expect(leaves.map((leaf) => leaf.labelKey)).toEqual(allTabs.map((tab) => tab.labelKey))
    expect(leaves[0].target).toBe(`/operator/map?node=${floor}&tab=overview`)
  })

  it('omits the node from a target when none is selected', () => {
    const situation = operatorGroups(situationOf({ nodeId: null }))[0]
    expect(leavesOf(situation.items)[0].target).toBe('/operator/map?tab=overview')
  })

  it('carries the all-objects scope only beside the tab that owns it', () => {
    const leaves = leavesOf(operatorGroups(situationOf({ scope: 'all' }))[0].items)
    const targetOf = (key: string) => leaves.find((leaf) => leaf.key === key)?.target
    // The control tab acts on the selected object alone: no scope travels with it.
    expect(targetOf(operatorTabKey('control')))
      .toBe(`/operator/map?node=${floor}&tab=control`)
    expect(targetOf(operatorTabKey('alarms')))
      .toBe(`/operator/map?node=${floor}&tab=alarms&scope=all`)
    expect(targetOf(operatorTabKey('overview')))
      .toBe(`/operator/map?node=${floor}&tab=overview`)
  })

  it('keeps the archive leaves under Archive', () => {
    const archive = operatorGroups()[2]
    expect(archive.titleKey).toBe('nav.groups.eventsArchive')
    expect(leavesOf(archive.items).map((leaf) => leaf.slug))
      .toEqual(['events', 'object-findings', 'gaps'])
  })
})

describe('operator tree', () => {
  const wallOne = wall('w1')
  const wallTwo = wall('w2')
  const boardOne = board('b1')

  it('hangs the walls and the investigation boards under Video', () => {
    const groups = operatorNavGroups([wallOne, wallTwo], [boardOne], situationOf())
    const video = groups[1]
    expect(video.key).toBe('video')
    expect(video.titleKey).toBe('nav.groups.video')

    const leaves = leavesOf(video.items)
    expect(leaves.map((leaf) => leaf.key)).toEqual([
      monitorKey(wallOne.monitorId),
      monitorKey(wallTwo.monitorId),
      monitorKey(boardOne.monitorId),
    ])
    expect(leaves[0].label).toBe(wallOne.name)
    expect(leaves[0].target).toBe(`/operator/monitors?monitorId=${wallOne.monitorId}`)

    const investigations = branchOf(video.items, 'investigations')
    expect(investigations.labelKey).toBe('nav.investigations')
    expect(investigations.target).toBe('/operator/investigations')
    expect(branchLeaves(investigations)).toEqual([
      expect.objectContaining({ target: `/operator/investigations?monitorId=${boardOne.monitorId}` }),
    ])
  })

  it('explains an empty wall or board list with a placeholder', () => {
    const video = operatorNavGroups([], [], situationOf())[1]
    expect(video.items[0]).toMatchObject({
      type: 'placeholder',
      key: 'placeholder:walls',
      labelKey: 'monitors.noMonitors',
    })
    const investigations = branchOf(video.items, 'investigations')
    expect(investigations.children[0]).toMatchObject({
      type: 'placeholder',
      key: 'placeholder:boards',
      labelKey: 'monitors.noBoards',
    })
  })

  it('keeps every node key unique', () => {
    const groups = operatorNavGroups([wallOne, wallTwo], [boardOne], situationOf())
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
    expect(operatorSelectedKey('monitors', monitors, 'w2', 'overview')).toBe(monitorKey('w2'))
    expect(operatorSelectedKey('monitors', monitors, 'gone', 'overview')).toBe(monitorKey('w1'))
    expect(operatorSelectedKey('monitors', [boardMonitor('b1')], null, 'overview'))
      .toBe(slugKey('monitors'))
    expect(operatorSelectedKey('investigations', monitors, 'b1', 'overview')).toBe(monitorKey('b1'))
    expect(operatorSelectedKey('investigations', monitors, null, 'overview')).toBe(monitorKey('b1'))
    expect(operatorSelectedKey('investigations', [wallMonitor('w1')], null, 'overview'))
      .toBe('investigations')
    expect(operatorSelectedKey('events', monitors, null, 'overview')).toBe(slugKey('events'))
    // The workplace's tabs select their own leaves; the redirect target names Control.
    expect(operatorSelectedKey('map', monitors, null, 'alarms')).toBe(operatorTabKey('alarms'))
    expect(operatorSelectedKey('control', monitors, null, 'overview'))
      .toBe(operatorTabKey('control'))
  })

  it('opens only the branches on the way to the selection', () => {
    const groups = operatorGroups()

    expect(ancestorsOf(groups, monitorKey('w1'))).toEqual(new Set(['video']))
    expect(ancestorsOf(groups, monitorKey('b1'))).toEqual(new Set(['video', 'investigations']))
    expect(ancestorsOf(groups, 'investigations')).toEqual(new Set(['video', 'investigations']))
    expect(ancestorsOf(groups, operatorTabKey('map'))).toEqual(new Set(['situation']))
    expect(ancestorsOf(groups, null)).toEqual(new Set())
    expect(ancestorsOf(groups, 'unknown')).toEqual(new Set())
  })
})
