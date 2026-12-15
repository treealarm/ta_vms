import { createAsyncThunk, createSlice } from '@reduxjs/toolkit'
import { mapApi } from '../api/mapApi'
import type { MapAlarm, MapAlarmCursor } from '../dto/mapDtos'
import { acknowledgeAlarm, closeAlarm } from './alarmsSlice'

/** Rows per branch; the queue pages by keyset, so this is a page, not a cap. */
export const CONTEXT_ALARM_PAGE = 100

export type ContextAlarmsPage = {
  open: MapAlarm[]
  closed: MapAlarm[]
  openCursor?: MapAlarmCursor
  closedCursor?: MapAlarmCursor
  openHasMore: boolean
  closedHasMore: boolean
  loaded: boolean
  /** The sequence of the answer that filled this page; an older answer changes nothing. */
  generation: number
  loading: boolean
  error: string | null
}

type LoadArgs = {
  /** The selection key: the object and the scope mode. One page set per key. */
  key: string
  /** Empty asks for the whole visible queue — the "All alarms" mode. */
  objectId?: string
  includeDescendants: boolean
  includeDevices: boolean
  more?: boolean
  generation: number
}

export type ContextAlarmsState = {
  pages: Record<string, ContextAlarmsPage>
  /**
   * Bumped when a change reached the queue without naming the rows it touched. Consumers reload
   * the area they show; a page nobody shows is reloaded when it mounts.
   */
  revision: number
}

const initialState: ContextAlarmsState = { pages: {}, revision: 0 }

const emptyPage = (): ContextAlarmsPage => ({
  open: [],
  closed: [],
  openHasMore: false,
  closedHasMore: false,
  loaded: false,
  generation: 0,
  loading: false,
  error: null,
})

const sequences: Record<string, number> = {}

/** The key one alarm page is kept under: the object and the scope mode. */
export const contextAlarmsKey = (objectId: string | null, scope: 'context' | 'all') =>
  `${objectId ?? ''}|${scope}`

/** The next request identity for one selection key; see the context states slice. */
export function nextContextAlarmsGeneration(key: string): number {
  return (sequences[key] = (sequences[key] ?? 0) + 1)
}

/**
 * One page of the alarm queue for one area. The context queue and "All alarms" are the same
 * loader with different arguments, and each key keeps its own rows and cursors: switching the
 * mode does not throw away the other page, and an answer of the area the operator has left is
 * discarded by its generation.
 */
export const loadContextAlarms = createAsyncThunk(
  'contextAlarms/load',
  async (args: LoadArgs, api) => {
    const state = (api.getState() as { contextAlarms: ContextAlarmsState }).contextAlarms
    const page = state.pages[args.key]

    const response = await mapApi.getAlarms({
      pageSize: CONTEXT_ALARM_PAGE,
      objectId: args.objectId || undefined,
      includeDescendants: args.includeDescendants,
      includeDevices: args.includeDevices,
      openAfter: args.more ? page?.openCursor : undefined,
      closedAfter: args.more ? page?.closedCursor : undefined,
    })

    return {
      ...args,
      open: response.open?.alarms ?? [],
      closed: response.closed?.alarms ?? [],
      openHasMore: !!response.open?.hasMore,
      closedHasMore: !!response.closed?.hasMore,
      openCursor: response.open?.next,
      closedCursor: response.closed?.next,
    }
  },
)

/** One row changed: replace it wherever a mounted page already carries it. */
function placeAlarm(page: ContextAlarmsPage, alarm: MapAlarm) {
  if (!alarm.id) return

  page.open = page.open.filter((known) => known.id !== alarm.id)
  page.closed = page.closed.filter((known) => known.id !== alarm.id)

  if (alarm.status === 'closed') page.closed = [alarm, ...page.closed]
  else page.open = [alarm, ...page.open]
}

const contextAlarmsSlice = createSlice({
  name: 'contextAlarms',
  initialState,
  reducers: {
    /**
     * A zone acknowledgement answers with counts, not rows, so no cached page can be patched in
     * place: bumping the revision makes every mounted queue reload, and any other page reloads
     * when the operator opens it. The pages themselves are kept — an acknowledgement does not
     * remove an alarm from the queue, it only changes what may be done with it.
     */
    contextAlarmsInvalidated: (state) => {
      state.revision += 1
    },
  },
  extraReducers: (builder) => {
    builder
      .addCase(loadContextAlarms.pending, (state, action) => {
        const { key, generation } = action.meta.arg
        const page = state.pages[key] ?? emptyPage()
        if (generation < page.generation) return

        page.loading = true
        page.error = null
        state.pages[key] = page
      })
      .addCase(loadContextAlarms.fulfilled, (state, action) => {
        const { key, more, generation } = action.payload
        const page = state.pages[key] ?? emptyPage()
        if (generation < page.generation) return

        page.open = more ? [...page.open, ...action.payload.open] : action.payload.open
        page.closed = more ? [...page.closed, ...action.payload.closed] : action.payload.closed
        page.openHasMore = action.payload.openHasMore
        page.closedHasMore = action.payload.closedHasMore
        page.openCursor = action.payload.openCursor
        page.closedCursor = action.payload.closedCursor
        page.generation = generation
        page.loaded = true
        page.loading = false
        page.error = null
        state.pages[key] = page
      })
      .addCase(loadContextAlarms.rejected, (state, action) => {
        const { key, generation } = action.meta.arg
        const page = state.pages[key] ?? emptyPage()
        if (generation < page.generation) return

        page.generation = generation
        page.loading = false
        page.loaded = true
        page.error = action.error.message ?? 'Unknown error'
        state.pages[key] = page
      })
      // One acknowledgement reaches every mounted view: the alarm entity is the same row in the
      // context queue, the "all" queue and the Overview tab, wherever it was handled.
      .addCase(acknowledgeAlarm.fulfilled, (state, action) => {
        for (const page of Object.values(state.pages)) placeAlarm(page, action.payload)
      })
      .addCase(closeAlarm.fulfilled, (state, action) => {
        for (const page of Object.values(state.pages)) placeAlarm(page, action.payload)
      })
  },
})

export const { contextAlarmsInvalidated } = contextAlarmsSlice.actions

export default contextAlarmsSlice.reducer
