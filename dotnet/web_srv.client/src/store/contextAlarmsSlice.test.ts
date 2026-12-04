import { describe, expect, it, vi } from 'vitest'
import type { MapAlarm } from '../dto/mapDtos'
import reducer, {
  contextAlarmsInvalidated, contextAlarmsKey, loadContextAlarms,
} from './contextAlarmsSlice'

// The reads themselves are mocked: what these tests pin is what the store makes of an answer.
vi.mock('../api/mapApi', () => ({
  mapApi: { getAlarms: vi.fn(), acknowledgeAlarm: vi.fn(), closeAlarm: vi.fn() },
}))

const FLOOR = 'floor'
const FIRST = 1
const SECOND = 2
const REQUEST = 'request'

const alarm = (id: string): MapAlarm => ({ id, status: 'active', objectId: FLOOR })

const args = (generation: number) => ({
  key: contextAlarmsKey(FLOOR, 'context'),
  objectId: FLOOR,
  includeDescendants: true,
  includeDevices: true,
  generation,
})

const answer = (generation: number, open: MapAlarm[]) => loadContextAlarms.fulfilled({
  ...args(generation),
  more: false,
  open,
  closed: [],
  openHasMore: false,
  closedHasMore: false,
  openCursor: undefined,
  closedCursor: undefined,
}, REQUEST, args(generation))

describe('the context alarm queue', () => {
  const key = contextAlarmsKey(FLOOR, 'context')

  it('reloads every consumer after an acknowledgement instead of patching one page', () => {
    const loaded = reducer(undefined, answer(FIRST, [alarm('unacknowledged')]))
    const invalidated = reducer(loaded, contextAlarmsInvalidated())

    expect(invalidated.revision).toBe(loaded.revision + 1)
    // The rows stay: an acknowledgement changes what may be done with them, not the queue.
    expect(invalidated.pages[key].open).toEqual([alarm('unacknowledged')])
  })

  it('keeps a newer page when an older answer arrives late', () => {
    const newest = reducer(undefined, answer(SECOND, [alarm('new')]))
    const late = reducer(newest, answer(FIRST, [alarm('old')]))

    expect(late.pages[key].open).toEqual([alarm('new')])
  })
})
