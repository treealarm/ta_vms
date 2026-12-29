import { useCallback, useEffect, useMemo } from 'react'

import { useAppDispatch, useAppSelector } from '../store'
import {
  fetchWallEvents,
  selectWallEventsEntry,
  selectWallEventsLoading,
  wallEventsKey,
  type WallEventsQuery,
  type WallEventsRetryBoundary,
  type WallEventsStatus,
  type WallEvent,
} from '../store/wallEventsSlice'

const DEBOUNCE_MS = 400

// Module-level so several consumers of the same window collapse into one request.
const inFlight = new Set<string>()
const EMPTY: WallEvent[] = []
const EMPTY_SOURCES: string[] = []

function quantize(ms: number, stepMs: number): number {
  return Math.floor(ms / stepMs) * stepMs
}

export type WallEventsView = {
  events: WallEvent[]
  status: WallEventsStatus | 'idle'
  /** Earlier confirmed events are still shown while the latest read failed or stopped at a gap. */
  stale: boolean
  unavailableSources: string[]
  loading: boolean
  /** Re-reads from the boundary saved at the first gap (or the window start after a failure). */
  retry: () => void
}

/**
 * Retention events of one camera inside the visible window.
 *
 * The window is padded and quantized like coverage is, so scrubbing reuses cached responses instead
 * of issuing a request per frame. An incomplete answer is kept as incomplete (with its saved retry
 * boundary) rather than rewritten as a completed read; a failed refresh keeps the earlier events
 * and marks them stale until the operator retries.
 */
export function useWallEvents(
  cameraId: string | null,
  windowStartMs: number,
  windowWidthMs: number
): WallEventsView {
  const dispatch = useAppDispatch()

  const query = useMemo<WallEventsQuery | null>(() => {
    if (!cameraId || windowWidthMs <= 0) return null
    const pad = windowWidthMs / 2
    const step = Math.max(60_000, windowWidthMs / 8)
    return {
      cameraId,
      fromUtc: new Date(quantize(windowStartMs - pad, step)).toISOString(),
      toUtc: new Date(quantize(windowStartMs + windowWidthMs + pad, step) + step).toISOString(),
    }
  }, [cameraId, windowStartMs, windowWidthMs])

  const key = query ? wallEventsKey(query) : ''
  const entry = useAppSelector(selectWallEventsEntry(key))
  const loading = useAppSelector(selectWallEventsLoading(key))

  const request = useCallback((target: WallEventsQuery, targetKey: string, retryFrom: WallEventsRetryBoundary | null) => {
    if (inFlight.has(targetKey)) return
    inFlight.add(targetKey)
    // Released on failure too, so a transient error does not make the camera look like it had no
    // alarms in this window until the operator pans away and back.
    const args = retryFrom ? { ...target, retryFrom } : target
    void dispatch(fetchWallEvents(args)).finally(() => inFlight.delete(targetKey))
  }, [dispatch])

  useEffect(() => {
    if (!query || entry || inFlight.has(key)) return
    const timer = window.setTimeout(() => request(query, key, null), DEBOUNCE_MS)
    return () => clearTimeout(timer)
  }, [request, query, key, entry])

  const retryFrom = entry?.retry ?? null
  const retry = useCallback(() => {
    if (!query) return
    request(query, key, retryFrom)
  }, [request, query, key, retryFrom])

  return {
    events: entry?.events ?? EMPTY,
    status: entry?.status ?? (query ? 'loading' : 'idle'),
    stale: entry?.stale ?? false,
    unavailableSources: entry?.unavailableSources ?? EMPTY_SOURCES,
    loading,
    retry,
  }
}
