import { createAsyncThunk, createSlice } from '@reduxjs/toolkit'
import { mapApi } from '../api/mapApi'
import type { MapContextStateRow, MapStateCursor } from '../dto/mapDtos'

/** Rows per page of the context table; the server caps it at 500. */
export const CONTEXT_STATE_PAGE = 100

export type ContextStatesPage = {
  items: MapContextStateRow[]
  next?: MapStateCursor
  hasMore: boolean
  loaded: boolean
  /** The sequence of the answer that filled this page; an older answer changes nothing. */
  generation: number
  loading: boolean
  error: string | null
}

type LoadArgs = {
  /** The selection key: object, scope mode and the include flags. One page set per key. */
  key: string
  objectId: string
  includeDescendants: boolean
  includeDevices: boolean
  /** Continue from this page's own cursor instead of restarting it. */
  more?: boolean
  /** The request identity a caller takes from `nextContextStatesGeneration`. */
  generation: number
}

export type ContextStatesState = { pages: Record<string, ContextStatesPage> }

const initialState: ContextStatesState = { pages: {} }

const emptyPage = (): ContextStatesPage => ({
  items: [],
  hasMore: false,
  loaded: false,
  generation: 0,
  loading: false,
  error: null,
})

// The per-key sequence lives outside the store: it is a request identity, not state a view reads.
const sequences: Record<string, number> = {}

/**
 * The next request identity for one selection key. It is taken while handling the event that
 * starts the load, so an answer that arrives after a newer ask for the same key is recognisably
 * older — and an answer for another key is never compared with it at all.
 */
export function nextContextStatesGeneration(key: string): number {
  return (sequences[key] = (sequences[key] ?? 0) + 1)
}

/**
 * One page of context states. The key is the whole selection — not just the object — so switching
 * the area or the include flags cannot let an answer of the old selection land in the new table.
 * Every key keeps its own items and cursor; the context and "checked" tables do not fight.
 */
export const loadContextStates = createAsyncThunk(
  'contextStates/load',
  async (args: LoadArgs, api) => {
    const state = (api.getState() as { contextStates: ContextStatesState }).contextStates
    const after = args.more ? state.pages[args.key]?.next : undefined

    const response = await mapApi.getContextStates({
      objectId: args.objectId,
      includeDescendants: args.includeDescendants,
      includeDevices: args.includeDevices,
      pageSize: CONTEXT_STATE_PAGE,
      after,
    })

    return {
      ...args,
      items: response.items ?? [],
      hasMore: !!response.hasMore,
      next: response.next,
    }
  },
)

const contextStatesSlice = createSlice({
  name: 'contextStates',
  initialState,
  reducers: {},
  extraReducers: (builder) => {
    builder
      .addCase(loadContextStates.pending, (state, action) => {
        const { key, generation } = action.meta.arg
        const page = state.pages[key] ?? emptyPage()
        if (generation < page.generation) return

        page.loading = true
        page.error = null
        state.pages[key] = page
      })
      .addCase(loadContextStates.fulfilled, (state, action) => {
        const { key, more, generation } = action.payload
        const page = state.pages[key] ?? emptyPage()
        if (generation < page.generation) return

        page.items = more ? [...page.items, ...action.payload.items] : action.payload.items
        page.hasMore = action.payload.hasMore
        page.next = action.payload.next
        page.generation = generation
        page.loaded = true
        page.loading = false
        page.error = null
        state.pages[key] = page
      })
      .addCase(loadContextStates.rejected, (state, action) => {
        const { key, generation } = action.meta.arg
        const page = state.pages[key] ?? emptyPage()
        if (generation < page.generation) return

        page.generation = generation
        page.loading = false
        page.loaded = true
        page.error = action.error.message ?? 'Unknown error'
        state.pages[key] = page
      })
  },
})

export default contextStatesSlice.reducer
