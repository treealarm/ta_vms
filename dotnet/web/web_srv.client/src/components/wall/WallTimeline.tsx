import { useCallback, useEffect, useLayoutEffect, useMemo, useRef, useState } from 'react'
import { alpha, Box, Typography } from '@mui/material'
import { useTranslation } from 'react-i18next'

import { useAppDispatch, useAppSelector, useCameraName } from '../../store'
import { panWindow, seekTo, selectWall, setWindow, zoomWindow } from '../../store/wallPlaybackSlice'
import { wallClockBus } from '../../hooks/wallClockBus'
import { useWallCoverage } from '../../hooks/useWallCoverage'
import { buildTicks, labelWidthPx, msToX, xToMs } from '../../utils/timelineTicks'
import { DAY_MS, isSameLocalDay, windowRangeLabel } from '../../utils/wallTime'
import type { WallRange } from '../../utils/wallTime'
import WallTimelineTrack from './WallTimelineTrack'
import WallTimelineLegend from './WallTimelineLegend'
import EventBrackets from './EventBrackets'
import { useWallEvents } from '../../hooks/useWallEvents'

const TICKS_H = 22
const TRACK_H = 16
const ZOOM_STEP = 0.8
// Must match ArchiveWallPlayer's, so both share one cache entry.
const COVERAGE_PSEUDO_WIDTH = 1200
// Refresh the visible window's archive coverage while the timeline is on screen.
const COVERAGE_REFRESH_MS = 8000

type Props = {
  monitorId: string
  /** Cameras currently placed on the wall, for the "all cameras" lane. */
  cameraIds: string[]
  focusedCameraId: string | null
}

export default function WallTimeline({ monitorId, cameraIds, focusedCameraId }: Props) {
  const { t } = useTranslation()
  const dispatch = useAppDispatch()
  const wall = useAppSelector(selectWall(monitorId))
  const focusedName = useCameraName(focusedCameraId)

  const rootRef = useRef<HTMLDivElement>(null)
  const playheadRef = useRef<HTMLDivElement>(null)
  const [pxWidth, setPxWidth] = useState(0)

  const { windowStartMs, windowWidthMs, seekMs } = wall
  const win: WallRange = useMemo(
    () => ({ startMs: windowStartMs, endMs: windowStartMs + windowWidthMs }),
    [windowStartMs, windowWidthMs]
  )

  useLayoutEffect(() => {
    const el = rootRef.current
    if (!el) return
    const ro = new ResizeObserver(([entry]) => setPxWidth(entry.contentRect.width))
    ro.observe(el)
    setPxWidth(el.getBoundingClientRect().width)
    return () => ro.disconnect()
  }, [])

  // Fixed resolution rather than the measured width: the cells request the same coverage, and a
  // key that shifted with the container size would split one batched request into several.
  const coverage = useWallCoverage(
    cameraIds,
    windowStartMs,
    windowWidthMs,
    COVERAGE_PSEUDO_WIDTH,
    COVERAGE_REFRESH_MS
  )
  const focusedSegments = useMemo(
    () => (focusedCameraId ? (coverage.byCamera[focusedCameraId] ?? []) : []),
    [focusedCameraId, coverage.byCamera]
  )
  // A camera with no track in an otherwise successful response stayed silent; that is not the same
  // answer as "it has no recording", so the lane says so instead of staying empty.
  const focusedSilent = !coverage.failed && focusedCameraId !== null && coverage.missing.includes(focusedCameraId)
  const missingCount = coverage.failed ? 0 : coverage.missing.length

  const rangeLabel = windowRangeLabel(win)
  const ticks = useMemo(
    () => buildTicks(win, pxWidth, focusedSegments, labelWidthPx(rangeLabel)),
    [win, pxWidth, focusedSegments, rangeLabel]
  )

  const eventsView = useWallEvents(focusedCameraId, windowStartMs, windowWidthMs)

  // The playhead is moved by mutating style rather than by re-rendering: it ticks several times a
  // second and this component sits above the whole wall.
  useEffect(() => {
    return wallClockBus.subscribePlayhead((ms) => {
      const el = playheadRef.current
      if (!el) return
      if (ms === null) {
        el.style.visibility = 'hidden'
        return
      }
      const ratio = (ms - windowStartMs) / windowWidthMs
      el.style.visibility = ratio < 0 || ratio > 1 ? 'hidden' : 'visible'
      el.style.left = `${ratio * 100}%`
    })
  }, [windowStartMs, windowWidthMs])

  // Keep the playhead on screen while playing — but never drag the window back to "today" once the
  // operator has navigated to an older date. A sample more than a day away from the committed seek
  // is a stale clock from a cell that has not caught up yet, and is ignored outright.
  //
  // The subscription must outlive window changes: re-subscribing on every pan/zoom replays the
  // last playhead immediately and yanks the window back, which turns a wheel gesture into a fight
  // with the follow logic. Manual panning/zooming also pauses follow until the playhead is back on
  // screen or the operator commits a new seek.
  const windowRef = useRef(win)
  const seekMsRef = useRef(seekMs)
  const followSuppressedRef = useRef(false)
  useEffect(() => {
    windowRef.current = win
  }, [win])
  useEffect(() => {
    seekMsRef.current = seekMs
    followSuppressedRef.current = false
  }, [seekMs])
  useEffect(() => {
    return wallClockBus.subscribePlayhead((ms) => {
      if (ms === null) return
      const currentSeek = seekMsRef.current
      if (Math.abs(ms - currentSeek) > DAY_MS) return
      if (!isSameLocalDay(ms, currentSeek)) return
      const current = windowRef.current
      const width = current.endMs - current.startMs
      if (ms >= current.startMs && ms <= current.endMs) {
        followSuppressedRef.current = false
        return
      }
      if (followSuppressedRef.current) return
      dispatch(setWindow({ monitorId, startMs: ms - width / 2, widthMs: width }))
    })
  }, [dispatch, monitorId])

  const msAtClientX = useCallback(
    (clientX: number) => {
      const rect = rootRef.current?.getBoundingClientRect()
      if (!rect || rect.width === 0) return null
      return xToMs(clientX - rect.left, win, rect.width)
    },
    [win]
  )

  const dragRef = useRef<{ startX: number; startWindowMs: number; widthMs: number } | null>(null)

  const finishDrag = (e: React.PointerEvent<HTMLDivElement>) => {
    dragRef.current = null
    if (e.currentTarget.hasPointerCapture(e.pointerId)) {
      e.currentTarget.releasePointerCapture(e.pointerId)
    }
  }

  const handlePointerDown = (e: React.PointerEvent<HTMLDivElement>) => {
    // Shift-drag pans with either mouse button — left is conventional, right avoids accidentally
    // seeking when the drag is short. A plain primary click seeks (handled on pointerup so a drag
    // does not also seek).
    if (!e.shiftKey || (e.button !== 0 && e.button !== 2)) return
    e.preventDefault()
    followSuppressedRef.current = true
    dragRef.current = { startX: e.clientX, startWindowMs: windowStartMs, widthMs: windowWidthMs }
    e.currentTarget.setPointerCapture(e.pointerId)
  }

  const handlePointerMove = (e: React.PointerEvent<HTMLDivElement>) => {
    const drag = dragRef.current
    const rect = rootRef.current?.getBoundingClientRect()
    if (!drag || !rect || rect.width === 0) return
    const deltaMs = ((drag.startX - e.clientX) / rect.width) * drag.widthMs
    dispatch(setWindow({ monitorId, startMs: drag.startWindowMs + deltaMs, widthMs: drag.widthMs }))
  }

  const handlePointerUp = (e: React.PointerEvent<HTMLDivElement>) => {
    if (dragRef.current) {
      finishDrag(e)
      return
    }
    if (e.button !== 0) return
    const target = msAtClientX(e.clientX)
    if (target === null) return
    wallClockBus.reset(target)
    dispatch(seekTo({ monitorId, seekMs: target, arm: true }))
  }

  const handlePointerCancel = (e: React.PointerEvent<HTMLDivElement>) => {
    if (dragRef.current) finishDrag(e)
  }

  // Wheel pans, ctrl/cmd+wheel zooms around the cursor. Bound natively because React's wheel
  // listener is passive and cannot preventDefault the page scroll.
  useEffect(() => {
    const el = rootRef.current
    if (!el) return

    const onWheel = (e: WheelEvent) => {
      e.preventDefault()
      followSuppressedRef.current = true
      if (e.ctrlKey || e.metaKey) {
        const rect = el.getBoundingClientRect()
        const anchorMs = xToMs(e.clientX - rect.left, win, rect.width)
        dispatch(zoomWindow({ monitorId, factor: e.deltaY > 0 ? 1 / ZOOM_STEP : ZOOM_STEP, anchorMs }))
      } else {
        const dir = e.deltaX !== 0 ? e.deltaX : e.deltaY
        dispatch(panWindow({ monitorId, deltaMs: (dir / 500) * windowWidthMs }))
      }
    }

    el.addEventListener('wheel', onWheel, { passive: false })
    return () => el.removeEventListener('wheel', onWheel)
  }, [dispatch, monitorId, win, windowWidthMs])

  return (
    <Box sx={{ userSelect: 'none' }}>
      <Box
        ref={rootRef}
        onPointerDown={handlePointerDown}
        onPointerMove={handlePointerMove}
        onPointerUp={handlePointerUp}
        onPointerCancel={handlePointerCancel}
        onContextMenu={(e) => {
          if (e.shiftKey || dragRef.current) e.preventDefault()
        }}
        sx={{ position: 'relative', cursor: 'pointer', touchAction: 'none' }}
      >
        {/* Ruler. No filled band behind it — a grey strip here would sit on top of the tracks. */}
        <Box sx={{ position: 'relative', height: TICKS_H }}>
          <Typography
            sx={{
              position: 'absolute',
              top: 0,
              right: 0,
              fontSize: '0.62rem',
              lineHeight: 1,
              color: 'text.secondary',
              whiteSpace: 'nowrap',
              pointerEvents: 'none',
            }}
          >
            {rangeLabel}
          </Typography>
          {pxWidth > 0 &&
            ticks.map((tick) => {
              const x = msToX(tick.ms, win, pxWidth)
              if (x < 0 || x > pxWidth) return null
              return (
                <Box
                  key={tick.ms}
                  sx={{
                    position: 'absolute',
                    left: `${x}px`,
                    top: 0,
                    bottom: 0,
                    display: 'flex',
                    alignItems: 'flex-end',
                    pointerEvents: 'none',
                  }}
                >
                  <Box
                    sx={{
                      position: 'absolute',
                      bottom: 0,
                      width: tick.kind === 'minor' ? '1px' : '2px',
                      height: tick.kind === 'minor' ? 5 : tick.kind === 'edge' ? 12 : 10,
                      bgcolor: (th) =>
                        tick.kind === 'edge'
                          ? th.palette.warning.main
                          : alpha(th.palette.text.primary, tick.kind === 'major' ? 0.85 : 0.45),
                    }}
                  />
                  {tick.showLabel && (
                    <Typography
                      sx={{
                        position: 'absolute',
                        bottom: 11,
                        left: 3,
                        fontSize: '0.65rem',
                        lineHeight: 1,
                        whiteSpace: 'nowrap',
                        color: tick.showDate ? 'text.primary' : 'text.secondary',
                        fontWeight: tick.showDate ? 700 : 500,
                      }}
                    >
                      {tick.label}
                    </Typography>
                  )}
                </Box>
              )
            })}
        </Box>

        {/* Selected-camera lane. With nothing selected it stays empty and dimmed rather than
            mirroring the lane below — two identical "all cameras" bars say nothing. */}
        <WallTimelineTrack
          label={
            focusedCameraId ? t('wall.selectedCamera', { name: focusedName }) : t('wall.noCameraSelected')
          }
          segments={focusedCameraId ? focusedSegments : []}
          win={win}
          pxWidth={pxWidth}
          height={TRACK_H}
          emphasis
          disabled={!focusedCameraId}
          state={coverage.failed ? 'unavailable' : focusedSilent ? 'noAnswer' : 'ready'}
        >
          {focusedCameraId && (
            <EventBrackets
              events={eventsView.events}
              segments={focusedSegments}
              win={win}
              pxWidth={pxWidth}
              stale={eventsView.stale}
              onPick={(ms) => {
                wallClockBus.reset(ms)
                dispatch(seekTo({ monitorId, seekMs: ms, arm: true }))
              }}
            />
          )}
        </WallTimelineTrack>

        <WallTimelineTrack
          label={t('wall.allCameras')}
          segments={coverage.union}
          win={win}
          pxWidth={pxWidth}
          height={TRACK_H}
          state={coverage.failed ? 'unavailable' : 'ready'}
          counter={missingCount > 0 ? t('wall.noAnswerCount', { count: missingCount }) : undefined}
        />

        <Box
          ref={playheadRef}
          sx={{
            position: 'absolute',
            top: 0,
            bottom: 0,
            width: '2px',
            bgcolor: 'primary.main',
            visibility: 'hidden',
            pointerEvents: 'none',
            zIndex: 2,
          }}
        />
      </Box>

      <WallTimelineLegend
        failed={coverage.failed}
        onRetry={coverage.retry}
        eventsStatus={focusedCameraId ? eventsView.status : 'idle'}
        eventsStale={eventsView.stale}
        onRetryEvents={focusedCameraId ? eventsView.retry : undefined}
      />
    </Box>
  )
}
