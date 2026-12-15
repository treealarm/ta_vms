import { useCallback, useEffect, useMemo } from 'react'

import { useAppDispatch, useAppSelector } from '../store'
import {
  fetchRecordingTimeline,
  selectWallCoverage,
  selectWallCoverageFailed,
  selectWallCoverageLoading,
  selectWallCoverageMissing,
  wallCoverageKey,
} from '../store/wallCoverageSlice'
import type { RecordingTimelineQueryDto } from '../dto/dtos'
import type { Segment } from '../utils/archiveRanges'
import { unionSegments } from '../utils/archiveRanges'

const DEBOUNCE_MS = 300

// Module-level, NOT per-hook: every cell on the wall plus the timeline ask for the same coverage
// with the same key, and a per-instance guard would still let each of them fire its own request —
// exactly the fan-out the batched endpoint exists to avoid.
const inFlight = new Set<string>()
// When each key was last requested, so several hooks polling the same key collapse into one
// request per interval instead of chasing each other's timers.
const lastRequestedAt = new Map<string, number>()

/** Quantizes the window so panning by a few pixels does not mint a fresh cache key every frame. */
function quantize(ms: number, stepMs: number): number {
  return Math.floor(ms / stepMs) * stepMs
}

export type WallCoverage = {
  byCamera: Record<string, Segment[]>
  /** All wall cameras collapsed into one track. */
  union: Segment[]
  loading: boolean
  /** The request failed outright: nothing here is known, as opposed to known to be empty. */
  failed: boolean
  /** Cameras the successful response carried no track for — the camera did not answer. */
  missing: string[]
  retry: () => void
}

const EMPTY: Record<string, Segment[]> = {}
const NO_MISSING: string[] = []

/**
 * Archive coverage for every camera on the wall over the visible window, in one request.
 *
 * The window is padded and quantized so scrubbing reuses cached responses, and `minGapMs` is tied
 * to the pixel size so the payload cannot grow when the operator zooms out to a month.
 */
export function useWallCoverage(
  cameraIds: readonly string[],
  windowStartMs: number,
  windowWidthMs: number,
  pxWidth: number,
  refreshMs = 0
): WallCoverage {
  const dispatch = useAppDispatch()

  const query = useMemo<RecordingTimelineQueryDto | null>(() => {
    if (cameraIds.length === 0 || windowWidthMs <= 0) return null

    // Fetch half a window either side so a small pan is already covered.
    const pad = windowWidthMs / 2
    const step = Math.max(60_000, windowWidthMs / 8)
    const from = quantize(windowStartMs - pad, step)
    const to = quantize(windowStartMs + windowWidthMs + pad, step) + step
    const minGapMs = pxWidth > 0 ? Math.max(1000, Math.floor(windowWidthMs / pxWidth)) : 1000

    return {
      cameraIds: [...cameraIds].sort(),
      fromUtc: new Date(from).toISOString(),
      toUtc: new Date(to).toISOString(),
      minGapMs,
    }
  }, [cameraIds, windowStartMs, windowWidthMs, pxWidth])

  const key = query ? wallCoverageKey(query) : ''
  const cached = useAppSelector(selectWallCoverage(key))
  const loading = useAppSelector(selectWallCoverageLoading(key))
  const failed = useAppSelector(selectWallCoverageFailed(key))
  const missing = useAppSelector(selectWallCoverageMissing(key)) ?? NO_MISSING

  const request = useCallback((target: RecordingTimelineQueryDto, targetKey: string) => {
    if (inFlight.has(targetKey)) return
    inFlight.add(targetKey)
    lastRequestedAt.set(targetKey, Date.now())
    // Released either way: on success the Redux cache answers subsequent renders, and on failure
    // the key must become requestable again — otherwise one transient error leaves this window
    // permanently blank, which also blocks the wall's initial jump.
    void dispatch(fetchRecordingTimeline(target)).finally(() => inFlight.delete(targetKey))
  }, [dispatch])

  useEffect(() => {
    if (!query || cached || inFlight.has(key)) return
    const timer = window.setTimeout(() => request(query, key), DEBOUNCE_MS)
    return () => clearTimeout(timer)
  }, [request, query, key, cached])

  // New clips land in the archive behind the open timeline. Re-ask for the visible window on an
  // interval so its coverage grows without the operator having to pan or zoom first.
  useEffect(() => {
    if (!query || !cached || failed || refreshMs <= 0) return
    const timer = window.setInterval(() => {
      if (inFlight.has(key)) return
      const last = lastRequestedAt.get(key) ?? 0
      if (Date.now() - last < refreshMs) return
      request(query, key)
    }, refreshMs)
    return () => window.clearInterval(timer)
  }, [request, query, key, cached, failed, refreshMs])

  // A failed key is deliberately not retried by the effect: an outage would then hammer the
  // endpoint on every render. The operator asks for it again from the timeline.
  const retry = useCallback(() => {
    if (!query) return
    request(query, key)
  }, [request, query, key])

  const byCamera = cached ?? EMPTY
  const union = useMemo(() => unionSegments(Object.values(byCamera)), [byCamera])

  return {
    byCamera,
    union,
    loading,
    failed,
    // While the request is failing there is no response to be missing from.
    missing: failed ? NO_MISSING : missing,
    retry,
  }
}
