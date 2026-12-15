import { useMemo, useState } from 'react'
import type { GeoPointDto, PtzGeoAimResultDto } from '../../dto/dtos'
import type { MapFocus } from '../../map/SpaceCanvas'
import { useAppDispatch } from '../../store'
import { clearTracks } from '../../store/tracksSlice'
import {
  MapViewContext,
  readDetections,
  readLastSpace,
  readTracks,
  writeDetections,
  writeLastSpace,
  writeTracks,
  type MapViewState,
} from './mapViewState'

/**
 * The canvas state of the workplace. Mounted once beside the tabs, not inside the Map tab: a
 * switch to States and back keeps the opened space, the focus and the aiming, because nothing
 * here unmounts.
 */
export function MapViewProvider({ children }: { children: React.ReactNode }) {
  const dispatch = useAppDispatch()
  const [spaceId, setSpaceIdState] = useState<string | null>(readLastSpace)
  const [diagramId, setDiagramId] = useState<string | null>(null)
  const [focus, setFocus] = useState<MapFocus | null>(null)
  const [aiming, setAiming] = useState(false)
  const [aimTarget, setAimTarget] = useState<GeoPointDto | null>(null)
  const [aimResult, setAimResult] = useState<PtzGeoAimResultDto | null>(null)
  const [aimError, setAimError] = useState<string | null>(null)
  const [detections, setDetectionsState] = useState(readDetections)
  const [tracks, setTracksState] = useState(readTracks)

  const value = useMemo<MapViewState>(() => {
    const resetAim = () => {
      setAiming(false)
      setAimTarget(null)
      setAimResult(null)
      setAimError(null)
    }

    return {
      spaceId,
      diagramId,
      focus,
      aiming,
      aimTarget,
      aimResult,
      aimError,
      detections,
      tracks,
      openSpace: (id) => {
        // Tracks were read for one space's rectangle; another space asks a different question.
        if (id !== spaceId) void dispatch(clearTracks())
        setSpaceIdState(id)
        writeLastSpace(id)
        setDiagramId(null)
        setFocus(null)
        resetAim()
      },
      openDiagram: (id) => setDiagramId(id),
      focusOn: (at) => setFocus((previous) => ({ ...at, seq: (previous?.seq ?? 0) + 1 })),
      setAiming,
      setAimTarget,
      setAimResult,
      setAimError,
      resetAim,
      setDetections: (on) => {
        setDetectionsState(on)
        writeDetections(on)
      },
      setTracks: (on) => {
        setTracksState(on)
        writeTracks(on)
        // Turning the live layer off leaves nothing for the manual search to collide with, and
        // the points of the previous live window must not pass for a fresh retro read.
        if (!on) void dispatch(clearTracks())
      },
    }
  }, [spaceId, diagramId, focus, aiming, aimTarget, aimResult, aimError, detections, tracks, dispatch])

  return <MapViewContext.Provider value={value}>{children}</MapViewContext.Provider>
}
