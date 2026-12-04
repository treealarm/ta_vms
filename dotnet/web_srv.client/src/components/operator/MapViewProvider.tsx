import { useMemo, useState } from 'react'
import type { GeoPointDto, PtzGeoAimResultDto } from '../../dto/dtos'
import type { MapFocus } from '../../map/SpaceCanvas'
import { useAppDispatch } from '../../store'
import { clearTracks } from '../../store/tracksSlice'
import {
  MapViewContext,
  readDetections,
  readLastSpace,
  writeDetections,
  writeLastSpace,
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
    }
  }, [spaceId, diagramId, focus, aiming, aimTarget, aimResult, aimError, detections, dispatch])

  return <MapViewContext.Provider value={value}>{children}</MapViewContext.Provider>
}
