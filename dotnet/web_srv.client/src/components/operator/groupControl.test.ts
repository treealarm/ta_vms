import { describe, expect, it } from 'vitest'
import type { ControlObjectDto } from '../../dto/dtos'
import type { MapMarker, MapNodeCapabilities } from '../../dto/mapDtos'
import {
  GROUP_OPERATIONS,
  blockedReason,
  guardOperationsFor,
  groupOperations,
  groupScope,
  groupSummary,
  operationTargets,
  operationsFor,
  parentFilter,
  rowStateCategory,
  summarizeGroupResults,
  type GroupOperation,
  type GroupParentFilter,
} from './groupControl'

const deviceModes = ['inherit', 'armed', 'disarmed'] as const
const armingOnly = { armingModes: [...deviceModes], relayOutput: false }
const relayOnly = { armingModes: [], relayOutput: true }

const row = (overrides: Partial<ControlObjectDto> = {}): ControlObjectDto => ({
  objectId: 'camera-1',
  kind: 'camera',
  sourceKind: 'camera',
  sourceId: 'camera-1',
  partKind: 'device',
  partToken: '',
  name: 'camera-1',
  cameraName: '',
  spaceId: 'space-1',
  spaceName: 'site',
  state: '',
  armMode: 'inherit',
  alarmEnabled: false,
  configured: true,
  capabilities: armingOnly,
  armed: false,
  armingSource: 'camera',
  armingSourceObjectId: '',
  canControl: true,
  bypassed: false,
  bypassUntil: null,
  ...overrides,
})

const sensor = (overrides: Partial<ControlObjectDto> = {}) => row({
  objectId: 'input-1',
  kind: 'digital_input',
  partKind: 'digital_input',
  partToken: 'input-1',
  name: 'input-1',
  cameraName: 'camera-1',
  state: 'closed',
  alarmEnabled: true,
  ...overrides,
})

const relay = (overrides: Partial<ControlObjectDto> = {}) => row({
  objectId: 'relay-1',
  kind: 'relay',
  partKind: 'relay',
  partToken: 'relay-1',
  name: 'relay-1',
  state: 'active',
  capabilities: relayOnly,
  armed: false,
  armingSource: '',
  ...overrides,
})

const marker = (overrides: Partial<MapMarker>): MapMarker => ({
  id: 'node-1',
  name: 'node-1',
  ...overrides,
})

const containerCapabilities: MapNodeCapabilities = { armable: true }
const operation = (id: string): GroupOperation =>
  GROUP_OPERATIONS.find((entry) => entry.id === id)!

describe('the parent a selection makes', () => {
  const containerFilter: GroupParentFilter = {
    scope: 'space',
    spaceId: 'space-1',
    types: ['camera', 'digital_input', 'relay'],
  }
  const cameraFilter: GroupParentFilter = {
    scope: 'camera',
    cameraId: 'camera-1',
    types: ['digital_input', 'relay'],
  }

  it('makes a container a parent for every kind under it', () => {
    expect(parentFilter({
      nodeId: 'space-1', row: null, capabilities: containerCapabilities,
      marker: marker({ nodeKind: 'space' }),
    })).toEqual(containerFilter)
  })

  it('makes a zone a parent too, because devices stand under it', () => {
    expect(parentFilter({
      nodeId: 'space-1', row: null, capabilities: containerCapabilities,
      marker: marker({ nodeKind: 'figure' }),
    })).toEqual(containerFilter)
  })

  it('makes a camera a parent for its own parts only', () => {
    expect(parentFilter({
      nodeId: 'node-1', row: row({ kind: 'camera', sourceId: 'camera-1' }),
      capabilities: containerCapabilities, marker: undefined,
    })).toEqual(cameraFilter)
  })

  it('names the camera from its marker before the row arrives', () => {
    expect(parentFilter({
      nodeId: 'node-1', row: null, capabilities: undefined,
      marker: marker({ nodeKind: 'camera', cameraId: 'camera-1' }),
    })).toEqual(cameraFilter)
  })

  it('makes a part a leaf: no group stands under a sensor or a relay', () => {
    expect(parentFilter({
      nodeId: 'node-2', row: sensor(), capabilities: containerCapabilities, marker: undefined,
    })).toBeNull()
    expect(parentFilter({
      nodeId: 'node-3', row: relay(), capabilities: containerCapabilities, marker: undefined,
    })).toBeNull()
  })

  it('leaves a device diagram out: its parts do not stand under its node', () => {
    expect(parentFilter({
      nodeId: 'node-1', row: null, capabilities: containerCapabilities,
      marker: marker({ nodeKind: 'diagram' }),
    })).toBeNull()
  })

  it('waits for the container capability read instead of guessing', () => {
    expect(parentFilter({
      nodeId: 'space-1', row: null, capabilities: undefined,
      marker: marker({ nodeKind: 'space' }),
    })).toBeNull()
  })
})

describe('the operations a row declares', () => {
  const ids = (row: ControlObjectDto) => operationsFor(row).map((entry) => entry.id)

  it('offers the guard operations to a camera and to a sensor', () => {
    expect(ids(row())).toEqual(['arm', 'disarm', 'bypass', 'inherit'])
    expect(ids(sensor())).toEqual(['arm', 'disarm', 'bypass', 'inherit'])
  })

  it('offers the two relay operations to a relay and nothing else', () => {
    expect(ids(relay())).toEqual(['relayOn', 'relayOff'])
  })

  it('keeps an unconfigured sensor in the group: capability is not availability', () => {
    expect(ids(sensor({ configured: false })))
      .toEqual(['arm', 'disarm', 'bypass', 'inherit'])
  })
})

describe('the intersection a group offers', () => {
  it('drops an operation one row does not declare', () => {
    const noInherit = sensor({ capabilities: { armingModes: ['armed', 'disarmed'], relayOutput: false } })

    expect(groupOperations([sensor(), noInherit]).map((entry) => entry.id))
      .toEqual(['arm', 'disarm', 'bypass'])
  })

  it('offers nothing to a group of mixed capabilities', () => {
    expect(groupOperations([sensor(), relay()])).toEqual([])
  })

  it('offers nothing to an empty group', () => {
    expect(groupOperations([])).toEqual([])
  })
})

describe('the guard operations of a node without a control row', () => {
  it('offers the same table a sensor uses, so a container speaks one language', () => {
    expect(guardOperationsFor([...deviceModes]).map((entry) => entry.id))
      .toEqual(['arm', 'disarm', 'bypass', 'inherit'])
  })

  it('drops inherit when the node takes explicit modes only', () => {
    expect(guardOperationsFor(['armed', 'disarmed']).map((entry) => entry.id))
      .toEqual(['arm', 'disarm', 'bypass'])
  })
})

describe('what a row can be acted on now', () => {
  it('reports a missing control right', () => {
    expect(blockedReason(sensor({ canControl: false })))
      .toBe('onvifSettings.deviceIoNoControl')
  })

  it('reports an unconfigured sensor rather than a missing capability', () => {
    expect(blockedReason(sensor({ configured: false }))).toBe('control.notConfigured')
  })

  it('does not block a relay on the configured flag, which means something else there', () => {
    expect(blockedReason(relay({ configured: false }))).toBeNull()
  })

  it('sends what it can and keeps the rest out with a reason', () => {
    const writable = sensor()
    const refused = sensor({ configured: false, objectId: 'input-2' })

    const targets = operationTargets([writable, refused], operation('arm'))

    expect(targets.writable).toEqual([writable])
    expect(targets.refused).toEqual([{ row: refused, reason: 'control.notConfigured' }])
  })

  it('writes two relays of one camera as two commands', () => {
    const first = relay()
    const second = relay({ objectId: 'relay-2', partToken: 'relay-2', name: 'relay-2' })

    expect(operationTargets([first, second], operation('relayOn')).writable)
      .toEqual([first, second])
  })
})

describe('how far an action reaches', () => {
  const rows = [sensor(), sensor({ objectId: 'input-2' })]

  it('says "all" only for a whole, unpaginated group', () => {
    expect(groupScope(rows, operation('arm'), { paginated: false, hasMore: false }))
      .toEqual({ key: 'operator.group.scopeAll', count: rows.length, total: undefined, pageHint: false })
  })

  it('never says "all" for a paginated group, the last page included', () => {
    expect(groupScope(rows, operation('arm'), { paginated: true, hasMore: false }))
      .toEqual({ key: 'operator.group.scopePage', count: rows.length, total: undefined, pageHint: false })
  })

  it('names both counts when some rows are unavailable', () => {
    const withRefused = [...rows, sensor({ objectId: 'input-3', configured: false })]

    expect(groupScope(withRefused, operation('arm'), { paginated: false, hasMore: false }))
      .toEqual({
        key: 'operator.group.scopePartial', count: rows.length, total: withRefused.length, pageHint: false,
      })
  })

  it('hints that the next page repeats the action', () => {
    expect(groupScope(rows, operation('arm'), { paginated: true, hasMore: true }).pageHint).toBe(true)
  })
})

describe('the summary a card shows', () => {
  it('reads the guard of a row with arming modes, never the relay state', () => {
    expect(rowStateCategory(sensor({ armed: true, state: 'open' }))).toBe('guarded')
    expect(rowStateCategory(sensor({ armed: false, state: '' }))).toBe('unguarded')
  })

  it('reads the relay state, with silence as its own category', () => {
    expect(rowStateCategory(relay({ state: 'active' }))).toBe('active')
    expect(rowStateCategory(relay({ state: 'inactive' }))).toBe('inactive')
    expect(rowStateCategory(relay({ state: '' }))).toBe('notReported')
  })

  it('keeps the unavailable rows out of the state counts', () => {
    const summary = groupSummary([
      relay({ state: '' }),
      sensor({ configured: false }),
      sensor({ objectId: 'input-2', armed: true }),
    ])

    expect(summary.counts).toEqual({
      guarded: 1, unguarded: 0, active: 0, inactive: 0, notReported: 1,
    })
    expect(summary.unavailable).toBe(1)
  })

  it('does not let an empty sensor contact say anything about its guard', () => {
    expect(groupSummary([sensor({ state: '', armed: true })]).counts.guarded).toBe(1)
    expect(groupSummary([sensor({ state: '', armed: true })]).counts.notReported).toBe(0)
  })
})

describe('the report one press produces', () => {
  it('counts what landed and keeps every row that did not, with its reason', () => {
    const writable = [sensor(), sensor({ objectId: 'input-2', name: 'input-2' })]
    const refused = [{ row: sensor({ objectId: 'input-3', name: 'input-3' }), reason: 'control.notConfigured' }]
    const settled: PromiseSettledResult<unknown>[] = [
      { status: 'fulfilled', value: undefined },
      { status: 'rejected', reason: new Error('no control right') },
    ]

    expect(summarizeGroupResults(writable, refused, settled)).toEqual({
      applied: 1,
      refused: [{ name: 'input-3', reasonKey: 'control.notConfigured' }],
      failed: [{ name: 'input-2', message: 'no control right' }],
    })
  })
})
