import { createAsyncThunk, createSlice } from '@reduxjs/toolkit'
import { mapApi } from '../api/mapApi'
import type { MapBox, MapTrackPoint } from '../dto/mapDtos'

export type TracksRequest = {
  /** The space whose rectangle is asked about; the answer is only shown in that space. */
  spaceId: string
  box: MapBox
  timeStart?: string
  timeEnd?: string
  /** A poll refreshing what is already on the canvas: no progress bar, and the picture stays
   *  while the answer is on its way. */
  quiet?: boolean
  /** Cancels the read when the operator changes the period, the space or the layer. */
  signal?: AbortSignal
}

export type TracksState = {
  tracks: MapTrackPoint[]
  /** The space the shown tracks were read in; they are stale anywhere else. */
  spaceId: string | null
  /** The server cut the window at its limit: the canvas shows the newest part of the period. */
  truncated: boolean
  loading: boolean
  error: string | null
  /** The read whose answer is still wanted. A late answer to an older read must not overwrite a
   *  newer one: the live layer polls every few seconds, so the two are always in flight together. */
  activeRequestId: string | null
}

const initialState: TracksState = {
  tracks: [],
  spaceId: null,
  truncated: false,
  loading: false,
  error: null,
  activeRequestId: null,
}

/** The track points recorded in a rectangle over a period. The map refuses a box without both
 *  ends of the period, so the caller always passes them. */
export const loadTracks = createAsyncThunk(
  'tracks/loadTracks',
  async (request: TracksRequest) => {
    const response = await mapApi.getTracksByBox({
      box: request.box,
      timeStart: request.timeStart,
      timeEnd: request.timeEnd,
      // Newest first: both the retro view and the live layer open on what just happened.
      sort: -1,
    }, request.signal)

    return {
      spaceId: request.spaceId,
      tracks: response.tracks ?? [],
      truncated: response.truncated === true,
    }
  },
)

const tracksSlice = createSlice({
  name: 'tracks',
  initialState,
  reducers: {
    clearTracks: (state) => {
      // Forgetting the active read as well: its answer is no longer wanted, and landing it after
      // the clear would put back exactly what was cleared.
      state.activeRequestId = null
      state.tracks = []
      state.spaceId = null
      state.truncated = false
      state.loading = false
      state.error = null
    },
  },
  extraReducers: (builder) => {
    builder
      .addCase(loadTracks.pending, (state, action) => {
        state.activeRequestId = action.meta.requestId
        if (!action.meta.arg.quiet) {
          state.loading = true
          state.error = null
        }
      })
      .addCase(loadTracks.fulfilled, (state, action) => {
        if (action.meta.requestId !== state.activeRequestId) return
        state.loading = false
        state.tracks = action.payload.tracks
        state.spaceId = action.payload.spaceId
        state.truncated = action.payload.truncated
        state.error = null
      })
      .addCase(loadTracks.rejected, (state, action) => {
        // An aborted read is the operator's own doing, not a failure to report — but it still
        // ends the wait it started.
        if (action.meta.aborted || action.error.name === 'AbortError') {
          if (action.meta.requestId === state.activeRequestId) state.loading = false
          return
        }
        if (action.meta.requestId !== state.activeRequestId) return
        state.loading = false
        state.error = action.error.message ?? 'Unknown error'
      })
  },
})

export const { clearTracks } = tracksSlice.actions
export default tracksSlice.reducer
