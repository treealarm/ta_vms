import { createAsyncThunk, createSlice } from '@reduxjs/toolkit'
import type { RootState } from '.'
import type { EpisodeDto, RetentionEventGroupsListDto } from '../dto/dtos'
import { parseJson } from './api'

/** One retention episode reduced to what the timeline draws. */
export type WallEvent = {
  eventUuid: string
  eventId: string
  cameraId: string
  startMs: number
  /** Null while the episode is still open. */
  endMs: number | null
  objectId?: string
}

export type WallEventsStatus = 'loading' | 'ready' | 'incomplete' | 'error'

/** The composite keyset cursor a retry has to restart from (both parts, never one alone). */
export type WallEventsRetryBoundary = {
  beforeAlarmStart: string
  beforeEventId?: string
}

export type WallEventsEntry = {
  events: WallEvent[]
  /** Events confirmed before the first gap; a retry replaces only the overlapping range. */
  confirmedEvents: WallEvent[]
  status: WallEventsStatus
  /** True while the shown events are not confirmed by a complete latest read. */
  stale: boolean
  retry: WallEventsRetryBoundary | null
  unavailableSources: string[]
  error: string | null
}

type WallEventsState = {
  byKey: Record<string, WallEventsEntry>
  loadingKeys: string[]
  status: string
}

export type WallEventsQuery = {
  cameraId: string
  fromUtc: string
  toUtc: string
  limit?: number
}

export type WallEventsFetchArgs = WallEventsQuery & {
  /** A retry resumes from the boundary saved when the first gap was hit. */
  retryFrom?: WallEventsRetryBoundary | null
}

export type WallEventsFetchResult = {
  events: WallEvent[]
  confirmedEvents: WallEvent[]
  status: Exclude<WallEventsStatus, 'loading'>
  stale: boolean
  retry: WallEventsRetryBoundary | null
  unavailableSources: string[]
  error: string | null
}

export const wallEventsKey = (q: WallEventsQuery) => `${q.cameraId}|${q.fromUtc}|${q.toUtc}`

const initialState: WallEventsState = { byKey: {}, loadingKeys: [], status: 'Ready' }

// The server answers newest-first with a LIMIT, so one page of a busy camera stops short of the
// window's start and the OLDEST events silently disappear from the timeline. Page backwards until
// the window is covered, bounded so a pathological camera cannot spin here forever. A gap (an
// incomplete page or a failed request) stops the walk at its boundary instead of advancing the
// cursor past rows nobody answered for.
const MAX_PAGES = 5
const DEFAULT_LIMIT = 200

export function mergeWallEvents(...lists: readonly WallEvent[][]): WallEvent[] {
  // Later lists replace earlier entries with the same eventUuid, so a retried range replaces the
  // intersection without duplicates while earlier confirmed pages stay.
  const byUuid = new Map<string, WallEvent>()
  for (const list of lists) {
    for (const event of list) byUuid.set(event.eventUuid, event)
  }
  return [...byUuid.values()].sort(
    (a, b) => a.startMs - b.startMs || a.eventUuid.localeCompare(b.eventUuid)
  )
}

function mergeSources(...lists: readonly string[][]): string[] {
  return [...new Set(lists.flat())].sort((a, b) => a.localeCompare(b))
}

function toWallEvent(ep: EpisodeDto): WallEvent | null {
  const startMs = Date.parse(ep.alarmStartTs)
  if (!Number.isFinite(startMs)) return null
  const endParsed = ep.alarmEndTs ? Date.parse(ep.alarmEndTs) : NaN
  return {
    eventUuid: ep.eventUuid,
    eventId: ep.eventId,
    cameraId: ep.cameraId,
    startMs,
    endMs: Number.isFinite(endParsed) && endParsed > startMs ? endParsed : null,
    objectId: ep.objectId,
  }
}

function eventsFromGroups(groups: RetentionEventGroupsListDto['groups'], cameraId: string): WallEvent[] {
  const events: WallEvent[] = []
  for (const group of groups ?? []) {
    for (const ep of group.episodes ?? []) {
      if (ep.cameraId !== cameraId) continue
      const event = toWallEvent(ep)
      if (event) events.push(event)
    }
  }
  return mergeWallEvents(events)
}

export const fetchWallEvents = createAsyncThunk(
  'wallEvents/fetch',
  async (args: WallEventsFetchArgs): Promise<WallEventsFetchResult> => {
    const { retryFrom, ...query } = args
    const limit = query.limit ?? DEFAULT_LIMIT
    let before = retryFrom?.beforeAlarmStart ?? query.toUtc
    let beforeEventId = retryFrom?.beforeEventId
    let confirmed: WallEvent[] = []
    let unavailableSources: string[] = []

    const ready = (): WallEventsFetchResult => ({
      events: confirmed,
      confirmedEvents: confirmed,
      status: 'ready',
      stale: false,
      retry: null,
      unavailableSources: [],
      error: null,
    })

    for (let page = 0; page < MAX_PAGES; page++) {
      const pageBoundary: WallEventsRetryBoundary = { beforeAlarmStart: before, beforeEventId }
      // cameraId goes to the server rather than being filtered here: a global "newest N" page is
      // mostly other cameras' events, so the wanted ones would be crowded out before arrival.
      const params = new URLSearchParams({
        cameraId: query.cameraId,
        from: query.fromUtc,
        before,
        limit: String(limit),
      })
      if (beforeEventId) params.set('beforeEventId', beforeEventId)

      let dto: RetentionEventGroupsListDto
      try {
        const response = await fetch(`/api/fs/retention-events?${params.toString()}`)
        dto = await parseJson<RetentionEventGroupsListDto>(response)
      } catch (error) {
        return {
          events: confirmed,
          confirmedEvents: confirmed,
          status: 'error',
          stale: confirmed.length > 0,
          retry: pageBoundary,
          unavailableSources,
          error: error instanceof Error ? error.message : 'wall events failed',
        }
      }

      const pageEvents = eventsFromGroups(dto.groups, query.cameraId)
      unavailableSources = mergeSources(unavailableSources, dto.unavailableSources ?? [])

      if (dto.incomplete) {
        // First gap: stop advancing. Keep both parts of this page's cursor (or the server's
        // retry pair) and the events already confirmed before it; the partial page's events are
        // shown, and a retry will replace them from the same boundary.
        const retry: WallEventsRetryBoundary = {
          beforeAlarmStart: dto.retryBeforeAlarmStart ?? pageBoundary.beforeAlarmStart,
          beforeEventId: dto.retryBeforeEventId ?? pageBoundary.beforeEventId,
        }
        const events = mergeWallEvents(confirmed, pageEvents)
        return {
          events,
          confirmedEvents: confirmed,
          status: 'incomplete',
          stale: events.length > 0,
          retry,
          unavailableSources,
          error: null,
        }
      }

      confirmed = mergeWallEvents(confirmed, pageEvents)
      const nextStart = dto.nextBeforeAlarmStart
      if (!dto.hasMore || !nextStart) return ready()
      // Reached back past the window we care about. Equal timestamps at the window's floor may
      // still have more groups behind the composite cursor, so only strictly older stops here.
      if (Date.parse(nextStart) < Date.parse(query.fromUtc)) return ready()
      // No forward progress — stop rather than request the same page again.
      if (nextStart === before && dto.nextBeforeEventId === beforeEventId) return ready()
      before = nextStart
      beforeEventId = dto.nextBeforeEventId
    }

    // The page bound stopped a walk that still had more on the server: a gap at the next cursor,
    // not a complete window.
    return {
      events: confirmed,
      confirmedEvents: confirmed,
      status: 'incomplete',
      stale: confirmed.length > 0,
      retry: { beforeAlarmStart: before, beforeEventId },
      unavailableSources,
      error: null,
    }
  }
)

const wallEventsSlice = createSlice({
  name: 'wallEvents',
  initialState,
  reducers: {},
  extraReducers: (builder) => {
    builder
      .addCase(fetchWallEvents.pending, (state, action) => {
        const key = wallEventsKey(action.meta.arg)
        if (!state.loadingKeys.includes(key)) state.loadingKeys.push(key)
        if (!state.byKey[key]) {
          state.byKey[key] = {
            events: [],
            confirmedEvents: [],
            status: 'loading',
            stale: false,
            retry: null,
            unavailableSources: [],
            error: null,
          }
        }
      })
      .addCase(fetchWallEvents.fulfilled, (state, action) => {
        const args = action.meta.arg
        const key = wallEventsKey(args)
        const prev = state.byKey[key]
        const payload = action.payload
        const isRetry = Boolean(args.retryFrom)
        state.loadingKeys = state.loadingKeys.filter((k) => k !== key)
        state.status = 'Ready'

        if (payload.status === 'ready') {
          const events = isRetry && prev
            ? mergeWallEvents(prev.confirmedEvents, payload.events)
            : payload.events
          state.byKey[key] = {
            events,
            confirmedEvents: events,
            status: 'ready',
            stale: false,
            retry: null,
            unavailableSources: [],
            error: null,
          }
          return
        }

        if (payload.status === 'incomplete') {
          const prefix = isRetry && prev ? prev.confirmedEvents : []
          const confirmedEvents = mergeWallEvents(prefix, payload.confirmedEvents)
          const events = mergeWallEvents(confirmedEvents, payload.events)
          state.byKey[key] = {
            events,
            confirmedEvents,
            status: 'incomplete',
            stale: events.length > 0,
            retry: payload.retry,
            unavailableSources: payload.unavailableSources,
            error: null,
          }
          return
        }

        // error: keep previously confirmed events and mark them stale; the retry boundary stays
        // measurable so the next attempt resumes where the walk stopped.
        const confirmedEvents = isRetry && prev
          ? mergeWallEvents(prev.confirmedEvents, payload.confirmedEvents)
          : payload.confirmedEvents
        const events = isRetry && prev
          ? mergeWallEvents(prev.events, confirmedEvents, payload.events)
          : payload.events
        state.byKey[key] = {
          events,
          confirmedEvents,
          status: 'error',
          stale: events.length > 0,
          retry: payload.retry ?? prev?.retry ?? null,
          unavailableSources: payload.unavailableSources,
          error: payload.error,
        }
      })
      .addCase(fetchWallEvents.rejected, (state, action) => {
        const key = wallEventsKey(action.meta.arg)
        const prev = state.byKey[key]
        state.loadingKeys = state.loadingKeys.filter((k) => k !== key)
        state.status = `Error: ${action.error.message ?? 'wall events failed'}`
        const events = prev?.events ?? []
        state.byKey[key] = {
          events,
          confirmedEvents: prev?.confirmedEvents ?? [],
          status: 'error',
          stale: events.length > 0,
          retry: prev?.retry ?? { beforeAlarmStart: action.meta.arg.toUtc },
          unavailableSources: prev?.unavailableSources ?? [],
          error: action.error.message ?? 'wall events failed',
        }
      })
  },
})

export const selectWallEventsEntry =
  (key: string) =>
  (state: RootState): WallEventsEntry | undefined =>
    state.wallEvents.byKey[key]

export const selectWallEvents =
  (key: string) =>
  (state: RootState): WallEvent[] | undefined =>
    state.wallEvents.byKey[key]?.events

export const selectWallEventsLoading =
  (key: string) =>
  (state: RootState): boolean =>
    state.wallEvents.loadingKeys.includes(key)

export default wallEventsSlice.reducer
