import { configureStore } from '@reduxjs/toolkit'
import { afterEach, describe, expect, it, vi } from 'vitest'
import reducer, {
  fetchWallEvents, mergeWallEvents, wallEventsKey,
  type WallEventsQuery, type WallEvent,
} from './wallEventsSlice'

const CAMERA = 'camera-a'
const OTHER_CAMERA = 'camera-b'
const EVENT_1 = 'event-uuid-1'
const EVENT_2 = 'event-uuid-2'
const EVENT_3 = 'event-uuid-3'
const EVENT_ID_1 = 'group-1'
const EVENT_ID_2 = 'group-2'
const FROM = '2026-12-29T09:00:00.000Z'
const TO = '2026-12-29T11:00:00.000Z'
const T10 = '2026-12-29T10:00:00.000Z'
const T9 = '2026-12-29T09:30:00.000Z'
const REQUEST = 'request'
const SOURCE_ERROR = 'source down'

const query = (cameraId = CAMERA): WallEventsQuery => ({ cameraId, fromUtc: FROM, toUtc: TO })

const episode = (eventUuid: string, eventId: string, start: string, cameraId = CAMERA) => ({
  eventUuid,
  eventId,
  cameraId,
  alarmStartTs: start,
  alarmEndTs: start,
})

const group = (eventId: string, start: string, episodes: ReturnType<typeof episode>[]) => ({
  eventId,
  representativeCameraId: CAMERA,
  earliestAlarmStart: start,
  latestAlarmStart: start,
  episodes,
})

const responsePage = (groups: unknown[], extra: Record<string, unknown> = {}) => ({
  groups,
  hasMore: false,
  ...extra,
})

const jsonResponse = (body: unknown, status = 200) =>
  new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } })

const makeStore = () => configureStore({ reducer: { wallEvents: reducer } })

function mockFetchSequence(handler: (url: URL, call: number) => Response | Promise<Response>) {
  const urls: URL[] = []
  const fetchMock = vi.fn(async (input: RequestInfo | URL) => {
    const url = new URL(String(input), 'http://localhost')
    urls.push(url)
    return handler(url, urls.length)
  })
  vi.stubGlobal('fetch', fetchMock)
  return { urls, fetchMock }
}

afterEach(() => {
  vi.unstubAllGlobals()
})

describe('wall events store', () => {
  it('stops at the first incomplete page, keeps the whole retry boundary and recovers without duplicates', async () => {
    const { urls } = mockFetchSequence((url, call) => {
      if (call === 1) {
        return jsonResponse(responsePage(
          [group(EVENT_ID_1, T10, [episode(EVENT_1, EVENT_ID_1, T10)])],
          {
            incomplete: true,
            unavailableSources: ['vmsfs-a'],
            retryBeforeAlarmStart: TO,
            hasMore: true,
            nextBeforeAlarmStart: T9,
            nextBeforeEventId: EVENT_ID_1,
          }
        ))
      }
      expect(url.searchParams.get('before')).toBe(TO)
      expect(url.searchParams.get('beforeEventId')).toBeNull()
      return jsonResponse(responsePage([
        group(EVENT_ID_1, T10, [episode(EVENT_1, EVENT_ID_1, T10)]),
        group(EVENT_ID_2, T9, [episode(EVENT_2, EVENT_ID_2, T9)]),
      ]))
    })
    const store = makeStore()
    const target = query()

    await store.dispatch(fetchWallEvents(target))
    const key = wallEventsKey(target)
    let entry = store.getState().wallEvents.byKey[key]
    expect(entry.status).toBe('incomplete')
    expect(entry.stale).toBe(true)
    expect(entry.events.map((e) => e.eventUuid)).toEqual([EVENT_1])
    expect(entry.unavailableSources).toEqual(['vmsfs-a'])
    expect(entry.retry).toEqual({ beforeAlarmStart: TO, beforeEventId: undefined })
    expect(urls).toHaveLength(1)

    await store.dispatch(fetchWallEvents({ ...target, retryFrom: entry.retry }))
    entry = store.getState().wallEvents.byKey[key]
    expect(entry.status).toBe('ready')
    expect(entry.stale).toBe(false)
    expect(entry.retry).toBeNull()
    expect(entry.events.map((e) => e.eventUuid)).toEqual([EVENT_2, EVENT_1])
    expect(entry.unavailableSources).toEqual([])
  })

  it('saves the composite boundary of a second incomplete page and replaces its overlap on retry', async () => {
    const { urls } = mockFetchSequence((url, call) => {
      if (call === 1) {
        return jsonResponse(responsePage(
          [group(EVENT_ID_1, T10, [episode(EVENT_1, EVENT_ID_1, T10)])],
          { hasMore: true, nextBeforeAlarmStart: T10, nextBeforeEventId: EVENT_ID_1 }
        ))
      }
      if (call === 2) {
        expect(url.searchParams.get('before')).toBe(T10)
        expect(url.searchParams.get('beforeEventId')).toBe(EVENT_ID_1)
        return jsonResponse(responsePage(
          [group(EVENT_ID_2, T10, [episode(EVENT_2, EVENT_ID_2, T10)])],
          {
            incomplete: true,
            retryBeforeAlarmStart: T10,
            retryBeforeEventId: EVENT_ID_1,
            unavailableSources: ['vmsfs-a'],
          }
        ))
      }
      expect(url.searchParams.get('before')).toBe(T10)
      expect(url.searchParams.get('beforeEventId')).toBe(EVENT_ID_1)
      // The retry re-reads the same page, returning the previously partial event with its final
      // end and the missing event.
      return jsonResponse(responsePage([
        group(EVENT_ID_1, T10, [episode(EVENT_1, EVENT_ID_1, T10)]),
        group(EVENT_ID_2, T10, [
          { ...episode(EVENT_2, EVENT_ID_2, T10), alarmEndTs: '2026-12-29T10:00:30.000Z' },
          episode(EVENT_3, EVENT_ID_2, '2026-12-29T09:45:00.000Z'),
        ]),
      ]))
    })
    const store = makeStore()
    const target = query()

    await store.dispatch(fetchWallEvents(target))
    const key = wallEventsKey(target)
    let entry = store.getState().wallEvents.byKey[key]
    expect(entry.status).toBe('incomplete')
    expect(entry.confirmedEvents.map((e) => e.eventUuid)).toEqual([EVENT_1])
    expect(entry.events.map((e) => e.eventUuid)).toEqual([EVENT_1, EVENT_2])
    expect(entry.retry).toEqual({ beforeAlarmStart: T10, beforeEventId: EVENT_ID_1 })
    expect(urls).toHaveLength(2)

    await store.dispatch(fetchWallEvents({ ...target, retryFrom: entry.retry }))
    entry = store.getState().wallEvents.byKey[key]
    expect(entry.status).toBe('ready')
    expect(entry.events.map((e) => e.eventUuid)).toEqual([EVENT_3, EVENT_1, EVENT_2])
    expect(new Set(entry.events.map((e) => e.eventUuid)).size).toBe(entry.events.length)
    const replaced = entry.events.find((e) => e.eventUuid === EVENT_2)
    expect(replaced?.endMs).toBe(Date.parse('2026-12-29T10:00:30.000Z'))
  })

  it('pages through equal timestamps using the event-id part of the cursor and does not stop at the window floor', async () => {
    const { urls } = mockFetchSequence((url, call) => {
      if (call === 1) {
        return jsonResponse(responsePage(
          [group(EVENT_ID_1, FROM, [episode(EVENT_1, EVENT_ID_1, FROM)])],
          { hasMore: true, nextBeforeAlarmStart: FROM, nextBeforeEventId: EVENT_ID_1 }
        ))
      }
      expect(url.searchParams.get('before')).toBe(FROM)
      expect(url.searchParams.get('beforeEventId')).toBe(EVENT_ID_1)
      return jsonResponse(responsePage(
        [group(EVENT_ID_2, FROM, [episode(EVENT_2, EVENT_ID_2, FROM)])]
      ))
    })
    const store = makeStore()
    const target = query()

    await store.dispatch(fetchWallEvents(target))
    const entry = store.getState().wallEvents.byKey[wallEventsKey(target)]
    expect(entry.status).toBe('ready')
    expect(entry.events.map((e) => e.eventUuid)).toEqual([EVENT_1, EVENT_2])
    expect(urls).toHaveLength(2)
  })

  it('reports a failed next page as error with the earlier confirmed events kept stale, then recovers', async () => {
    const { urls } = mockFetchSequence((url, call) => {
      if (call === 1) {
        return jsonResponse(responsePage(
          [group(EVENT_ID_1, T10, [episode(EVENT_1, EVENT_ID_1, T10)])],
          { hasMore: true, nextBeforeAlarmStart: T9, nextBeforeEventId: EVENT_ID_1 }
        ))
      }
      if (call === 2) {
        expect(url.searchParams.get('before')).toBe(T9)
        return jsonResponse({ error: SOURCE_ERROR }, 503)
      }
      expect(url.searchParams.get('before')).toBe(T9)
      expect(url.searchParams.get('beforeEventId')).toBe(EVENT_ID_1)
      return jsonResponse(responsePage(
        [group(EVENT_ID_2, T9, [episode(EVENT_2, EVENT_ID_2, T9)])]
      ))
    })
    const store = makeStore()
    const target = query()

    await store.dispatch(fetchWallEvents(target))
    const key = wallEventsKey(target)
    let entry = store.getState().wallEvents.byKey[key]
    expect(entry.status).toBe('error')
    expect(entry.stale).toBe(true)
    expect(entry.events.map((e) => e.eventUuid)).toEqual([EVENT_1])
    expect(entry.error).toContain(SOURCE_ERROR)
    expect(entry.retry).toEqual({ beforeAlarmStart: T9, beforeEventId: EVENT_ID_1 })

    await store.dispatch(fetchWallEvents({ ...target, retryFrom: entry.retry }))
    entry = store.getState().wallEvents.byKey[key]
    expect(entry.status).toBe('ready')
    expect(entry.stale).toBe(false)
    expect(entry.events.map((e) => e.eventUuid)).toEqual([EVENT_2, EVENT_1])
    expect(urls).toHaveLength(3)
  })

  it('handles a failed first page and recovers from the original window boundary', async () => {
    const { urls } = mockFetchSequence((url, call) => {
      if (call === 1) return jsonResponse({ error: SOURCE_ERROR }, 503)
      expect(url.searchParams.get('before')).toBe(TO)
      return jsonResponse(responsePage(
        [group(EVENT_ID_1, T10, [episode(EVENT_1, EVENT_ID_1, T10)])]
      ))
    })
    const store = makeStore()
    const target = query()

    await store.dispatch(fetchWallEvents(target))
    const key = wallEventsKey(target)
    let entry = store.getState().wallEvents.byKey[key]
    expect(entry.status).toBe('error')
    expect(entry.events).toEqual([])
    expect(entry.stale).toBe(false)
    expect(entry.retry).toEqual({ beforeAlarmStart: TO, beforeEventId: undefined })

    await store.dispatch(fetchWallEvents({ ...target, retryFrom: entry.retry }))
    entry = store.getState().wallEvents.byKey[key]
    expect(entry.status).toBe('ready')
    expect(entry.events.map((e) => e.eventUuid)).toEqual([EVENT_1])
    expect(urls).toHaveLength(2)
  })

  it('treats an incomplete completion pass as a gap, not as a completed page', async () => {
    mockFetchSequence((_, call) => {
      if (call === 1) {
        return jsonResponse(responsePage(
          [group(EVENT_ID_1, T10, [episode(EVENT_1, EVENT_ID_1, T10)])],
          { incomplete: true, unavailableSources: ['vmsfs-b'], retryBeforeAlarmStart: TO }
        ))
      }
      return jsonResponse(responsePage(
        [group(EVENT_ID_1, T10, [episode(EVENT_1, EVENT_ID_1, T10), episode(EVENT_2, EVENT_ID_1, T9)])]
      ))
    })
    const store = makeStore()
    const target = query()

    await store.dispatch(fetchWallEvents(target))
    const key = wallEventsKey(target)
    let entry = store.getState().wallEvents.byKey[key]
    expect(entry.status).toBe('incomplete')
    expect(entry.events).toHaveLength(1)

    await store.dispatch(fetchWallEvents({ ...target, retryFrom: entry.retry }))
    entry = store.getState().wallEvents.byKey[key]
    expect(entry.status).toBe('ready')
    expect(entry.events.map((e) => e.eventUuid)).toEqual([EVENT_2, EVENT_1])
  })

  it('keeps the empty window distinct from an incomplete one and isolates camera switch', async () => {
    mockFetchSequence((url) => {
      const cameraId = url.searchParams.get('cameraId')
      if (cameraId === CAMERA) {
        return jsonResponse(responsePage([
          group(EVENT_ID_1, T10, [episode(EVENT_1, EVENT_ID_1, T10)]),
        ]))
      }
      if (cameraId === 'camera-incomplete') {
        return jsonResponse(responsePage([], { incomplete: true, retryBeforeAlarmStart: TO }))
      }
      return jsonResponse(responsePage([]))
    })
    const store = makeStore()

    await store.dispatch(fetchWallEvents(query(CAMERA)))
    await store.dispatch(fetchWallEvents(query(OTHER_CAMERA)))
    await store.dispatch(fetchWallEvents(query('camera-incomplete')))

    const readyEmpty = store.getState().wallEvents.byKey[wallEventsKey(query(OTHER_CAMERA))]
    const incompleteEmpty = store.getState().wallEvents.byKey[wallEventsKey(query('camera-incomplete'))]
    const first = store.getState().wallEvents.byKey[wallEventsKey(query(CAMERA))]

    expect(readyEmpty.status).toBe('ready')
    expect(readyEmpty.events).toEqual([])
    expect(readyEmpty.stale).toBe(false)
    expect(readyEmpty.retry).toBeNull()
    expect(incompleteEmpty.status).toBe('incomplete')
    expect(incompleteEmpty.events).toEqual([])
    expect(incompleteEmpty.retry).not.toBeNull()
    expect(first.events.map((e) => e.eventUuid)).toEqual([EVENT_1])
  })

  it('keeps previously confirmed events stale when a later read of the same window fails', () => {
    const target = query()
    const key = wallEventsKey(target)
    const event: WallEvent = {
      eventUuid: EVENT_1,
      eventId: EVENT_ID_1,
      cameraId: CAMERA,
      startMs: Date.parse(T10),
      endMs: null,
    }
    let state = reducer(undefined, fetchWallEvents.pending(REQUEST, target))
    state = reducer(state, fetchWallEvents.fulfilled({
      events: [event],
      confirmedEvents: [event],
      status: 'ready',
      stale: false,
      retry: null,
      unavailableSources: [],
      error: null,
    }, REQUEST, target))
    expect(state.byKey[key].status).toBe('ready')

    state = reducer(state, fetchWallEvents.fulfilled({
      events: [],
      confirmedEvents: [],
      status: 'error',
      stale: false,
      retry: { beforeAlarmStart: TO },
      unavailableSources: [],
      error: SOURCE_ERROR,
    }, REQUEST, { ...target, retryFrom: { beforeAlarmStart: TO } }))

    expect(state.byKey[key].status).toBe('error')
    expect(state.byKey[key].stale).toBe(true)
    expect(state.byKey[key].events.map((e) => e.eventUuid)).toEqual([EVENT_1])
    expect(state.byKey[key].error).toBe(SOURCE_ERROR)
  })

  it('merges later lists over earlier ones by event uuid', () => {
    const oldEvent: WallEvent = {
      eventUuid: EVENT_1, eventId: EVENT_ID_1, cameraId: CAMERA, startMs: 1, endMs: 2,
    }
    const newEvent: WallEvent = {
      eventUuid: EVENT_1, eventId: EVENT_ID_1, cameraId: CAMERA, startMs: 1, endMs: 5,
    }
    const other: WallEvent = {
      eventUuid: EVENT_2, eventId: EVENT_ID_2, cameraId: CAMERA, startMs: 0, endMs: null,
    }

    const merged = mergeWallEvents([oldEvent], [newEvent, other])

    expect(merged.map((e) => e.eventUuid)).toEqual([EVENT_2, EVENT_1])
    expect(merged.find((e) => e.eventUuid === EVENT_1)?.endMs).toBe(5)
  })
})
