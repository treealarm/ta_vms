import { configureStore } from '@reduxjs/toolkit'
import { beforeEach, describe, expect, it, vi } from 'vitest'
import type { MapEvent } from '../dto/mapDtos'
import { mapApi } from '../api/mapApi'
import reducer, {
  MIN_SEARCH_LENGTH, RECENT_ALARM_MINUTES, emptyEventsFilter, loadEvents, loadObjectEvents,
  loadRecentAlarms,
} from './eventsSlice'

// The read itself is mocked: what these tests pin is what the store puts on the wire, the cursor
// included. The server filters the journal; the client must not quietly drop or widen the filter.
vi.mock('../api/mapApi', () => ({ mapApi: { getEvents: vi.fn() } }))

const PAGE_SIZE = 2
const ALARM = 'alarm'
const SENSOR = 'sensor'
const CAMERA = 'camera-1'
const SEARCH = 'front'
const FIRST_PAGE = 'first page'
const SECOND_PAGE = 'second page'
const THIRD_PAGE = 'third page'

const event = (id: string): MapEvent => ({
  id,
  timestamp: '2026-12-02T10:00:00.000Z',
  eventName: ALARM,
})

const store = () => configureStore({ reducer: { events: reducer } })

const requested = () => {
  const calls = vi.mocked(mapApi.getEvents).mock.calls
  return calls[calls.length - 1][0]
}

beforeEach(() => {
  vi.mocked(mapApi.getEvents).mockReset()
})

describe('the journal filter on the wire', () => {
  it('sends the type and text with the first page and without a cursor', async () => {
    vi.mocked(mapApi.getEvents).mockResolvedValueOnce({ events: [event(FIRST_PAGE)] })

    await store().dispatch(loadEvents({
      filter: { ...emptyEventsFilter, eventNames: [ALARM], search: SEARCH, count: PAGE_SIZE },
    }))

    const request = requested()
    expect(request.eventNames).toEqual([ALARM])
    expect(request.search).toBe(SEARCH)
    expect(request.count).toBe(PAGE_SIZE)
    expect(request.sortKey).toBe('timestamp')
    expect(request.sortOrder).toBe('desc')
    expect(request.startId).toBeUndefined()
  })

  it('sends no type or text when the whole journal is asked for', async () => {
    vi.mocked(mapApi.getEvents).mockResolvedValueOnce({ events: [] })

    await store().dispatch(loadEvents({ filter: emptyEventsFilter }))

    expect(requested().eventNames).toBeUndefined()
    expect(requested().search).toBeUndefined()
  })

  it('does not send a search shorter than the trigram minimum', async () => {
    vi.mocked(mapApi.getEvents).mockResolvedValueOnce({ events: [] })

    await store().dispatch(loadEvents({
      filter: { ...emptyEventsFilter, search: 'a'.repeat(MIN_SEARCH_LENGTH - 1) },
    }))

    expect(requested().search).toBeUndefined()
  })

  it('sends a search from the minimum length on', async () => {
    vi.mocked(mapApi.getEvents).mockResolvedValueOnce({ events: [] })
    const search = 'f'.repeat(MIN_SEARCH_LENGTH)

    await store().dispatch(loadEvents({ filter: { ...emptyEventsFilter, search } }))

    expect(requested().search).toBe(search)
  })
})

describe('the journal page cursor', () => {
  it('continues from the last row and appends the page', async () => {
    const first = [event(FIRST_PAGE), event(SECOND_PAGE)]
    const second = [event(THIRD_PAGE)]
    vi.mocked(mapApi.getEvents)
      .mockResolvedValueOnce({ events: first })
      .mockResolvedValueOnce({ events: second })

    const s = store()
    await s.dispatch(loadEvents({ filter: { ...emptyEventsFilter, count: PAGE_SIZE } }))
    await s.dispatch(loadEvents({ filter: s.getState().events.filter, append: true }))

    expect(requested().startId).toBe(SECOND_PAGE)
    expect(s.getState().events.rows.map((row) => row.id)).toEqual([
      FIRST_PAGE, SECOND_PAGE, THIRD_PAGE,
    ])
  })
})

describe('the journal end', () => {
  it('takes hasMore from the server, not from the page length', async () => {
    // A short page because rights hid the rest: older visible rows still wait.
    vi.mocked(mapApi.getEvents).mockResolvedValueOnce({ events: [event(FIRST_PAGE)], hasMore: true })

    const s = store()
    await s.dispatch(loadEvents({ filter: { ...emptyEventsFilter, count: PAGE_SIZE } }))

    expect(s.getState().events.hasMore).toBe(true)
  })

  it('turns Load older off on a full page the server calls the end', async () => {
    const page = [event(FIRST_PAGE), event(SECOND_PAGE)]
    vi.mocked(mapApi.getEvents).mockResolvedValueOnce({ events: page, hasMore: false })

    const s = store()
    await s.dispatch(loadEvents({ filter: { ...emptyEventsFilter, count: PAGE_SIZE } }))

    expect(s.getState().events.rows).toHaveLength(PAGE_SIZE)
    expect(s.getState().events.hasMore).toBe(false)
  })

  it('reads an absent hasMore as the end', async () => {
    vi.mocked(mapApi.getEvents).mockResolvedValueOnce({ events: [event(FIRST_PAGE)] })

    const s = store()
    await s.dispatch(loadEvents({ filter: emptyEventsFilter }))

    expect(s.getState().events.hasMore).toBe(false)
  })

  it('carries the flag on an appended page too', async () => {
    vi.mocked(mapApi.getEvents)
      .mockResolvedValueOnce({ events: [event(FIRST_PAGE)], hasMore: true })
      .mockResolvedValueOnce({ events: [event(SECOND_PAGE)], hasMore: false })

    const s = store()
    await s.dispatch(loadEvents({ filter: { ...emptyEventsFilter, count: PAGE_SIZE } }))
    await s.dispatch(loadEvents({ filter: s.getState().events.filter, append: true }))

    expect(s.getState().events.rows).toHaveLength(PAGE_SIZE)
    expect(s.getState().events.hasMore).toBe(false)
  })
})

describe('the other journal reads', () => {
  it('keeps the type and text filters out of the alarm and node reads', async () => {
    vi.mocked(mapApi.getEvents).mockResolvedValue({ events: [] })

    const s = store()
    await s.dispatch(loadRecentAlarms(RECENT_ALARM_MINUTES))
    expect(requested().eventNames).toBeUndefined()
    expect(requested().search).toBeUndefined()

    await s.dispatch(loadObjectEvents(CAMERA))
    expect(requested().eventNames).toBeUndefined()
    expect(requested().search).toBeUndefined()
  })
})

describe('a stale answer', () => {
  const latestFilter = { ...emptyEventsFilter, eventNames: [ALARM] }
  const staleFilter = { ...emptyEventsFilter, eventNames: [SENSOR] }
  const latestArg = { filter: latestFilter }
  const staleArg = { filter: staleFilter }

  it('keeps the page of the latest request when an older one answers later', () => {
    let state = reducer(undefined, loadEvents.pending('stale', staleArg))
    state = reducer(state, loadEvents.pending('latest', latestArg))
    state = reducer(state, loadEvents.fulfilled(
      { filter: latestFilter, events: [event(FIRST_PAGE)], hasMore: false, append: false },
      'latest', latestArg))
    state = reducer(state, loadEvents.fulfilled(
      { filter: staleFilter, events: [event(SECOND_PAGE)], hasMore: true, append: false },
      'stale', staleArg))

    expect(state.rows.map((row) => row.id)).toEqual([FIRST_PAGE])
    expect(state.filter).toEqual(latestFilter)
    expect(state.loading).toBe(false)
  })

  it('keeps the page when the stale answer fails', () => {
    let state = reducer(undefined, loadEvents.pending('stale', staleArg))
    state = reducer(state, loadEvents.pending('latest', latestArg))
    state = reducer(state, loadEvents.fulfilled(
      { filter: latestFilter, events: [event(FIRST_PAGE)], hasMore: false, append: false },
      'latest', latestArg))
    state = reducer(state, loadEvents.rejected(new Error('stale'), 'stale', staleArg))

    expect(state.error).toBeNull()
    expect(state.rows.map((row) => row.id)).toEqual([FIRST_PAGE])
  })
})
