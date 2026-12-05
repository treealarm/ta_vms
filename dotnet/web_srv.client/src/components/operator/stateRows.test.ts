import { describe, expect, it } from 'vitest'
import { checkedRow, mergeStateRows } from './stateRows'
import type { MapContextStateRow, MapMarker } from '../../dto/mapDtos'

const camera: MapMarker = { id: 'camera-1', name: 'camera-1', nodeKind: 'camera' }
const sensor = 'sensor'
const connected = 'connected'
const areaRow = 'area-row'

const pageRow = (id: string, name: string): MapContextStateRow => ({
  id,
  name,
  nodeKind: 'object',
  states: [connected],
})

describe('checked rows', () => {
  it('takes the live states, alarm and presence of a ticked node', () => {
    const row = checkedRow(
      { ...camera, present: false },
      { id: camera.id, states: [sensor], timestamp: '2026-12-05T10:00:00Z', version: 3 },
      { id: camera.id, alarm: true, childrenAlarms: 2 },
    )

    expect(row).toMatchObject({
      id: camera.id,
      name: camera.name,
      nodeKind: 'camera',
      states: [sensor],
      timestamp: '2026-12-05T10:00:00Z',
      version: 3,
      alarm: true,
      childrenAlarms: 2,
      present: false,
    })
  })

  it('reads a node with no states or alarms as quiet, not as broken', () => {
    expect(checkedRow(camera, undefined, undefined)).toMatchObject({
      id: camera.id,
      states: [],
      alarm: false,
      childrenAlarms: 0,
    })
  })
})

describe('one states list', () => {
  it('puts the ticked nodes first and then the page', () => {
    const ticked = [checkedRow(camera, undefined, undefined)]
    const page = [pageRow(areaRow, 'floor'), pageRow('camera-2', 'camera-2')]

    expect(mergeStateRows(ticked, page).map((row) => row.id))
      .toEqual([camera.id, areaRow, 'camera-2'])
  })

  it('shows a ticked node once, as the live row, when the page already holds it', () => {
    const live = checkedRow(camera, { id: camera.id, states: [sensor] }, undefined)
    const stale = pageRow(camera.id, 'camera-1')

    const rows = mergeStateRows([live], [stale])
    expect(rows).toHaveLength(1)
    expect(rows.every((row) => row.states?.includes(sensor))).toBe(true)
  })

  it('shows two ticked drawings of one object once, keeping the first pick', () => {
    const second: MapMarker = { ...camera, id: 'placement-2', ownerId: camera.id }
    const rows = mergeStateRows([
      checkedRow({ ...camera, id: 'placement-1', ownerId: camera.id }, undefined, undefined),
      checkedRow(second, undefined, undefined),
    ], [])

    expect(rows.map((row) => row.id)).toEqual(['placement-1'])
  })

  it('hides the page row of a ticked replica, which the page names by its owner', () => {
    const replica: MapMarker = { ...camera, id: 'placement-1', ownerId: camera.id }
    const ticked = checkedRow(replica, undefined, undefined)

    const rows = mergeStateRows([ticked], [pageRow(camera.id, 'camera-1')])
    expect(rows.map((row) => row.id)).toEqual([replica.id])
  })

  it('is the page alone when nothing is ticked', () => {
    const page = [pageRow(areaRow, 'floor')]
    expect(mergeStateRows([], page)).toEqual(page)
  })
})
