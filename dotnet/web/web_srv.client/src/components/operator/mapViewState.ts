import { createContext, useContext } from 'react'
import type { GeoPointDto, PtzGeoAimResultDto } from '../../dto/dtos'
import type { MapFocus } from '../../map/SpaceCanvas'

/**
 * The state of the canvas, kept apart from the object context: which space or diagram is open,
 * where it is focused, whether aiming is armed, and what detections are drawn. It is mounted at
 * the workplace level, beside the tabs, so "Map → Alarms → Map" comes back to the same space and
 * focus instead of rebuilding them.
 */
export type MapViewState = {
  spaceId: string | null
  diagramId: string | null
  focus: MapFocus | null
  aiming: boolean
  aimTarget: GeoPointDto | null
  aimResult: PtzGeoAimResultDto | null
  aimError: string | null
  detections: boolean
  /** Whether the live track layer is on: where the cameras saw moving objects just now. */
  tracks: boolean

  openSpace: (id: string) => void
  openDiagram: (id: string | null) => void
  focusOn: (at: GeoPointDto) => void
  setAiming: (on: boolean) => void
  setAimTarget: (at: GeoPointDto | null) => void
  setAimResult: (result: PtzGeoAimResultDto | null) => void
  setAimError: (error: string | null) => void
  resetAim: () => void
  setDetections: (on: boolean) => void
  setTracks: (on: boolean) => void
}

export const MapViewContext = createContext<MapViewState | null>(null)

export function useMapView(): MapViewState {
  const state = useContext(MapViewContext)
  if (!state) throw new Error('useMapView outside MapViewProvider')
  return state
}

/** Which space the operator last looked at, so the page reopens there. */
export const LAST_SPACE_KEY = 'maps.operator.space'
/** Whether detections are drawn on the map; on unless the operator turned them off. */
export const DETECTIONS_KEY = 'maps.operator.detections'
/** Whether the live track layer is drawn; off until the operator asks for it. */
export const TRACKS_KEY = 'maps.operator.tracks'

export function readLastSpace(): string | null {
  try {
    return localStorage.getItem(LAST_SPACE_KEY)
  } catch {
    return null
  }
}

export function writeLastSpace(id: string): void {
  try {
    localStorage.setItem(LAST_SPACE_KEY, id)
  } catch {
    /* private mode */
  }
}

export function readDetections(): boolean {
  try {
    return localStorage.getItem(DETECTIONS_KEY) !== 'off'
  } catch {
    return true
  }
}

export function writeDetections(on: boolean): void {
  try {
    localStorage.setItem(DETECTIONS_KEY, on ? 'on' : 'off')
  } catch {
    /* private mode */
  }
}

export function readTracks(): boolean {
  try {
    return localStorage.getItem(TRACKS_KEY) === 'on'
  } catch {
    return false
  }
}

export function writeTracks(on: boolean): void {
  try {
    localStorage.setItem(TRACKS_KEY, on ? 'on' : 'off')
  } catch {
    /* private mode */
  }
}
