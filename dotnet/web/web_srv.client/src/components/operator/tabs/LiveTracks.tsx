import { useEffect } from 'react'
import { Alert, Box } from '@mui/material'
import { useTranslation } from 'react-i18next'
import type { SpaceDto } from '../../../dto/dtos'
import { spaceBox } from '../../../map/geo'
import { useAppDispatch, useAppSelector } from '../../../store'
import { loadTracks } from '../../../store/tracksSlice'
import { useMapView } from '../mapViewState'

/** The window the live layer shows: the last quarter of an hour, where the recordings are. */
const LIVE_WINDOW_MS = 15 * 60_000
/** How often the window is asked again. The recorder batches every second; five is plenty. */
const LIVE_POLL_MS = 5000

/**
 * The live track layer's engine: it is mounted by the Map tab while the layer is on, asks for the
 * last quarter of an hour of observations in the open space every few seconds, and also says aloud
 * what the operator must know — that the space has no real coordinates, or that the window held
 * more points than one answer can carry.
 */
export default function LiveTracks({ space }: { space: SpaceDto }) {
  const { t } = useTranslation()
  const dispatch = useAppDispatch()
  const live = useMapView().tracks
  const truncated = useAppSelector((state) => state.tracks.truncated)
  const spaceId = space.id

  useEffect(() => {
    // A space in made-up coordinates has no place for a WGS84 track; the notice below says so,
    // and asking would only produce an empty answer.
    if (!live || !spaceId || !space.realCoordinates) return

    const box = spaceBox(space)
    let controller: AbortController | null = null

    const load = () => {
      // The previous answer is no longer interesting: the operator changed the period, the space
      // or the layer. Its late arrival is dropped by the slice's request id.
      controller?.abort()
      controller = new AbortController()
      const now = Date.now()
      void dispatch(loadTracks({
        spaceId,
        box,
        timeStart: new Date(now - LIVE_WINDOW_MS).toISOString(),
        timeEnd: new Date(now).toISOString(),
        quiet: true,
        signal: controller.signal,
      }))
    }

    load()
    const timer = window.setInterval(load, LIVE_POLL_MS)
    return () => {
      window.clearInterval(timer)
      controller?.abort()
    }
  }, [dispatch, live, spaceId, space])

  if (!live) return null

  const notice = !space.realCoordinates
    ? t('maps.tracks.notRealCoordinates')
    : truncated ? t('maps.tracks.truncated') : null

  return (
    <Box sx={{
      position: 'absolute', bottom: 10, left: '50%', transform: 'translateX(-50%)',
      zIndex: 1100, maxWidth: 520,
    }}>
      {notice ? <Alert severity="warning">{notice}</Alert> : null}
    </Box>
  )
}
