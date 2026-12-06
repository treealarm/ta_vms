import { configureStore } from '@reduxjs/toolkit'
import { describe, expect, it, vi } from 'vitest'
import type { MapTrackPoint } from '../dto/mapDtos'
import { mapApi } from '../api/mapApi'
import reducer, { clearTracks, loadTracks, type TracksRequest } from './tracksSlice'

vi.mock('../api/mapApi', () => ({ mapApi: { getTracksByBox: vi.fn() } }))

const SPACE = 'space-1'
const OLD_REQUEST = 'old'
const NEW_REQUEST = 'new'
const ARG: TracksRequest = { spaceId: SPACE, box: {} }

const point = (timestamp: string): MapTrackPoint => ({
  figure: { id: 'camera-1', location: { type: 'Point', coord: [{ lat: 41.3, lon: 69.24 }] } },
  timestamp,
})

const OLDER = point('2026-12-06T12:00:00Z')
const NEWER = point('2026-12-06T12:00:02Z')

const loaded = (tracks: MapTrackPoint[], truncated = false, requestId = NEW_REQUEST) =>
  loadTracks.fulfilled({ spaceId: SPACE, tracks, truncated }, requestId, ARG)

const store = () => configureStore({ reducer: { tracks: reducer } })

describe('the track list', () => {
  it('drops the answer of a read a newer one has replaced', () => {
    let state = reducer(undefined, loadTracks.pending(NEW_REQUEST, ARG))
    state = reducer(state, loaded([NEWER]))
    state = reducer(state, loaded([OLDER], false, OLD_REQUEST))

    // The live layer polls faster than an answer can be drawn; an old answer must not paint over
    // the newer picture.
    expect(state.tracks).toEqual([NEWER])
  })

  it('does not report a read the operator cancelled', () => {
    let state = reducer(undefined, loadTracks.pending(NEW_REQUEST, ARG))
    state = reducer(state, {
      type: loadTracks.rejected.type,
      error: { name: 'AbortError', message: 'Aborted' },
      meta: { requestId: NEW_REQUEST, arg: ARG, aborted: true, condition: false, rejectedWithValue: false },
    })

    expect(state.error).toBeNull()
    expect(state.loading).toBe(false)
  })

  it('does not raise a progress bar for a quiet poll', () => {
    const state = reducer(undefined, loadTracks.pending(NEW_REQUEST, { ...ARG, quiet: true }))

    expect(state.loading).toBe(false)
    expect(state.activeRequestId).toBe(NEW_REQUEST)
  })

  it('does not restore what clearTracks has cleared', () => {
    let state = reducer(undefined, loadTracks.pending(NEW_REQUEST, ARG))
    state = reducer(state, clearTracks())
    state = reducer(state, loaded([OLDER]))

    expect(state.tracks).toEqual([])
    expect(state.spaceId).toBeNull()
  })

  it('keeps the truncation flag the server set', () => {
    let state = reducer(undefined, loadTracks.pending(NEW_REQUEST, ARG))
    state = reducer(state, loaded([NEWER], true))

    expect(state.truncated).toBe(true)
  })

  it('reads an answer without the flag as a complete window', () => {
    let state = reducer(undefined, loadTracks.pending(NEW_REQUEST, ARG))
    state = reducer(state, loaded([NEWER], false))

    expect(state.truncated).toBe(false)
  })
})

describe('the track read', () => {
  it('asks newest first and passes its abort signal to the request', async () => {
    vi.mocked(mapApi.getTracksByBox).mockResolvedValueOnce({ tracks: [OLDER] })
    const controller = new AbortController()

    await store().dispatch(loadTracks({ ...ARG, signal: controller.signal })).unwrap()

    expect(mapApi.getTracksByBox).toHaveBeenCalledWith(
      expect.objectContaining({ sort: -1 }),
      controller.signal,
    )
  })
})
