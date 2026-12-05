import { useMemo } from 'react'
import { useTranslation } from 'react-i18next'
import type { CameraPlacementDto, SpaceDto } from '../../dto/dtos'
import { useAppSelector } from '../../store'
import { rootsOf, sharesGeometry } from '../maps/spatialUtils'
import { useMapView } from './mapViewState'
import { useOperatorContext } from './operatorState'

export type MapSpatialContext = {
  /** The canvas's space: the one opened, else the first root. */
  space: SpaceDto | null
  cameraId: string | null
  /** The camera's reference placement, which the aim rule is about. */
  reference: CameraPlacementDto | undefined
  referenceSpace: SpaceDto | undefined
  /** The camera's placement in the open space — the line the aim click draws from. */
  selectedPlacement: CameraPlacementDto | undefined
  hasTelemetry: boolean
  /** Why aiming is impossible here, or null when it is possible. */
  aimUnavailable: string | null
}

/**
 * The spatial context both the map canvas and the selected object's card need: which space is
 * open, where the selected camera's reference stands and whether aiming can reach this canvas.
 * It lives in one place so the canvas and the card cannot disagree about the space they act on.
 */
export function useMapSpatialContext(): MapSpatialContext {
  const { t } = useTranslation()
  const mapView = useMapView()
  const { marker } = useOperatorContext()
  const spaces = useAppSelector((s) => s.spatial.spaces)
  const placements = useAppSelector((s) => s.spatial.placements)
  const camerasById = useAppSelector((s) => s.live.cameraStatesById)

  return useMemo(() => {
    const space = spaces.find((candidate) => candidate.id === mapView.spaceId)
      ?? rootsOf(spaces)[0]
      ?? null
    const cameraId = marker?.cameraId ?? null
    const reference = placements.find((p) => p.cameraId === cameraId && p.isReference)
    const referenceSpace = spaces.find((candidate) => candidate.id === reference?.spaceId)
    const selectedPlacement = cameraId
      ? placements.find((p) => p.cameraId === cameraId && p.spaceId === space?.id)
      : undefined
    const hasTelemetry = !!(cameraId && camerasById[cameraId]?.hasTelemetry)

    const aimUnavailable = !cameraId
      ? null
      : !reference
        ? t('maps.aimNoReference')
        : !sharesGeometry(referenceSpace, space ?? undefined)
          ? t('maps.aimOtherWorld', { name: referenceSpace?.name ?? '?' })
          : null

    return {
      space,
      cameraId,
      reference,
      referenceSpace,
      selectedPlacement,
      hasTelemetry,
      aimUnavailable,
    }
  }, [spaces, placements, camerasById, mapView.spaceId, marker?.cameraId, t])
}
