import { useEffect, useMemo, useState } from 'react'
import {
  Box, Button, Stack, ToggleButton, Tooltip, Typography,
} from '@mui/material'
import SearchIcon from '@mui/icons-material/Search'
import PersonPinCircleIcon from '@mui/icons-material/PersonPinCircle'
import TimelineIcon from '@mui/icons-material/Timeline'
import { Polyline } from 'react-leaflet'
import { useTranslation } from 'react-i18next'
import type { CameraPlacementDto, GeoPointDto, PtzGeoAimResultDto } from '../../../dto/dtos'
import { useAppDispatch, useAppSelector } from '../../../store'
import { loadCameras } from '../../../store/liveSlice'
import { errorText, loadPlacements, loadSpaces } from '../../../store/spatialSlice'
import { useMapSpace } from '../../../hooks/useMapSpace'
import SpaceCanvas from '../../../map/SpaceCanvas'
import CanvasTruncatedNotice from '../../../map/CanvasTruncatedNotice'
import PlanOverlay from '../../../map/PlanOverlay'
import FiguresLayer from '../../../map/FiguresLayer'
import TracksLayer from '../../../map/TracksLayer'
import DetectionsLayer from '../../../map/DetectionsLayer'
import { figureAtPlacement, pointsCentre } from '../../../map/geo'
import { CameraMarker, type CameraAlarm } from '../../../map/markers'
import { Footprints } from '../../../map/footprints'
import { DEFAULT_NODE_COLOR, nodeStyle } from '../../../map/nodeStyle'
import { isFault } from '../../alarms/alarmActions'
import DiagramViewer from '../../diagrams/DiagramViewer'
import SpaceNav from '../../maps/SpaceNav'
import ObjectSearch from '../../objects/ObjectSearch'
import LiveTracks from './LiveTracks'
import { useDeviceDiagramLink } from '../../maps/useDeviceDiagram'
import { useMapView } from '../mapViewState'
import { useOperatorContext } from '../operatorState'
import { useMapSpatialContext } from '../useMapSpatialContext'

/** The camera list carries recording state and stream freshness; this is how stale the map may get. */
const CAMERA_POLL_MS = 5000
/** Placements change when an administrator edits the map — rarely. */
const PLACEMENT_POLL_MS = 30000

/**
 * The Map tab: the canvas of the space (or the mnemoscheme) where the selected object stands.
 * Everything the tab shows it reads from `MapViewProvider`, so switching to States and back finds
 * the same space and focus. The object tree, the alarm list and the selected object's card live
 * outside it — in the navigation panel and the details panel — so the canvas keeps the centre.
 */
export default function MapTab() {
  const { t } = useTranslation()
  const dispatch = useAppDispatch()
  const { nodeId, marker, selectMarker, selectCamera, selectNode } = useOperatorContext()
  const mapView = useMapView()
  const { space, selectedPlacement } = useMapSpatialContext()

  const spaces = useAppSelector((s) => s.spatial.spaces)
  const placements = useAppSelector((s) => s.spatial.placements)
  const loaded = useAppSelector((s) => s.spatial.loaded)
  const camerasById = useAppSelector((s) => s.live.cameraStatesById)
  const markers = useAppSelector((s) => s.objects.markers)
  const statesById = useAppSelector((s) => s.states.states)
  const alarmsById = useAppSelector((s) => s.states.alarms)
  const descriptions = useAppSelector((s) => s.states.descriptions)
  const openAlarms = useAppSelector((s) => s.alarms.open)
  const closedAlarms = useAppSelector((s) => s.alarms.closed)
  const levels = useAppSelector((s) => s.levels.levels)
  const tracks = useAppSelector((s) => s.tracks.tracks)
  const tracksSpaceId = useAppSelector((s) => s.tracks.spaceId)

  const [searchOpen, setSearchOpen] = useState(false)
  const spaceData = useMapSpace(space)

  useEffect(() => {
    void dispatch(loadSpaces())
    void dispatch(loadPlacements())
    const cams = window.setInterval(() => void dispatch(loadCameras()), CAMERA_POLL_MS)
    const places = window.setInterval(() => void dispatch(loadPlacements()), PLACEMENT_POLL_MS)
    return () => {
      window.clearInterval(cams)
      window.clearInterval(places)
    }
  }, [dispatch])

  // A stored space that no longer exists falls back to the first root, and is remembered as such.
  useEffect(() => {
    // Opening the stored (or first) space is the tab's own start; a mnemoscheme the operator has
    // just opened is a canvas too, and this must not replace it and clear the diagram id.
    if (mapView.diagramId) return
    if (space?.id && space.id !== mapView.spaceId) mapView.openSpace(space.id)
  }, [space?.id, mapView, mapView.diagramId])

  // A space or a diagram selected in the tree opens its own canvas on this tab; a camera or a
  // figure is brought into view where it is drawn.
  useEffect(() => {
    if (!marker) return

    // A mnemoscheme is the canvas while it is open: picking a node in it must not replace it with
    // the space that node stands in. A space chosen in the tree is a different canvas, and opening
    // it does close the diagram (the provider's own `openSpace`).
    if (mapView.diagramId && marker.nodeKind !== 'space') return

    if (marker.nodeKind === 'diagram') {
      if (mapView.diagramId !== marker.id) mapView.openDiagram(marker.id)
      return
    }
    if (marker.nodeKind === 'space') {
      if (marker.id !== mapView.spaceId) mapView.openSpace(marker.id)
      return
    }

    const cameraId = marker.cameraId
    if (cameraId) {
      const placement = placements.find((p) => p.cameraId === cameraId && p.isReference)
        ?? placements.find((p) => p.cameraId === cameraId && p.spaceId === space?.id)
      if (placement && placement.spaceId !== space?.id) mapView.openSpace(placement.spaceId)
      if (placement) mapView.focusOn({ lat: placement.lat, lon: placement.lon })
      return
    }

    const figure = spaceData.figures.find((candidate) => candidate.id === marker.id)
    const centre = pointsCentre(figure?.geometry?.coord ?? [])
    if (centre) mapView.focusOn(centre)
    // The centring is a reaction to the selection, not to a placements poll: the rest of the deps
    // would re-pan the map every time an administrator moved a camera.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [marker?.id, marker?.nodeKind, marker?.cameraId, space?.id])

  const here = placements
    .filter((p) => p.spaceId === space?.id && camerasById[p.cameraId])
    .sort((a, b) => (camerasById[a.cameraId].name || a.cameraId)
      .localeCompare(camerasById[b.cameraId].name || b.cameraId))

  const nested = useMemo(() => {
    const onCanvas = new Set(spaceData.markers.filter((m) => m.nodeKind === 'space').map((m) => m.id))
    return spaces.filter((s) => !!s.id && onCanvas.has(s.id))
  }, [spaceData.markers, spaces])

  const selectedMarker = nodeId ? markers[nodeId] : undefined
  const selectedCameraId = selectedMarker?.cameraId ?? null
  const deviceDiagram = useDeviceDiagramLink(selectedMarker)

  const figureById = useMemo(
    () => new Map(spaceData.figures.map((figure) => [figure.id, figure])),
    [spaceData.figures],
  )
  const spaceZoomLevels = useMemo(() => {
    const bySpace: Record<string, string | undefined> = {}
    for (const s of spaces) {
      if (s.id) bySpace[s.id] = figureById.get(s.id)?.zoomLevel
    }
    return bySpace
  }, [spaces, figureById])

  const nodeForPlacement = (p: { cameraId: string }) =>
    figureAtPlacement(spaceData.figures, p as CameraPlacementDto)
      ?? spaceData.markers.find((m) => m.cameraId === p.cameraId)

  const placementColor = (p: { cameraId: string; isReference: boolean }) => {
    const node = nodeForPlacement(p)
    if (!node) return DEFAULT_NODE_COLOR
    return nodeStyle(
      figureById.get(node.id), statesById[node.id], alarmsById[node.id], descriptions, node.present,
    ).color
  }

  const cameraFigureIds = useMemo(() => {
    const ids = new Set<string>()
    for (const placement of here) {
      const figure = figureAtPlacement(spaceData.figures, placement)
      if (figure) ids.add(figure.id)
    }
    return ids
  }, [spaceData.figures, here])

  const alarmed = useMemo(() => {
    const ids = new Set<string>()
    for (const candidate of spaces) {
      const id = candidate.id
      if (!id) continue
      const alarm = alarmsById[id]
      if (alarm?.alarm || (alarm?.childrenAlarms ?? 0) > 0) ids.add(id)
    }
    return ids
  }, [spaces, alarmsById])

  const alarmRows = useMemo(() => [...openAlarms, ...closedAlarms], [openAlarms, closedAlarms])

  const byCamera = useMemo(() => {
    const rank: Record<Exclude<CameraAlarm, null>, number> = {
      active: 4, fault: 3, faultReturned: 2, recent: 1,
    }
    const result = new Map<string, CameraAlarm>()
    for (const alarm of alarmRows) {
      const cameraId = alarm.cameraId || (alarm.objectId ? markers[alarm.objectId]?.cameraId : undefined)
      if (!cameraId) continue

      const kind: CameraAlarm = isFault(alarm)
        ? alarm.status === 'closed' ? null : alarm.conditionActive ? 'fault' : 'faultReturned'
        : alarm.status === 'closed' ? 'recent' : 'active'
      if (!kind) continue

      const known = result.get(cameraId)
      if (!known || rank[kind] > rank[known]) result.set(cameraId, kind)
    }
    return result
  }, [alarmRows, markers])

  const aimAt = async (at: GeoPointDto) => {
    if (!selectedCameraId || !space?.id) return
    mapView.setAimTarget(at)
    mapView.setAimError(null)
    mapView.setAimResult(null)
    try {
      const response = await fetch(`/api/ptz-geo/${encodeURIComponent(selectedCameraId)}/aim`, {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ spaceId: space.id, lat: at.lat, lon: at.lon, heightM: 0 }),
      })
      if (!response.ok) throw new Error(`${response.status} ${response.statusText}`)
      mapView.setAimResult(await response.json() as PtzGeoAimResultDto)
    } catch (e) {
      mapView.setAimError(errorText(e))
    }
  }

  if (loaded && !space) {
    return <Typography color="text.secondary" sx={{ p: 2 }}>{t('maps.noSpacesOperator')}</Typography>
  }
  if (!space) return null

  return (
    <Box sx={{ flex: 1, minHeight: 0, display: 'flex', flexDirection: 'column' }}>
      {mapView.diagramId ? (
        <DiagramViewer
          diagramId={mapView.diagramId}
          selectedId={nodeId}
          onPick={(picked) => selectMarker(picked)}
          onOpen={(picked) => {
            if (picked.nodeKind !== 'diagram') mapView.openDiagram(null)
            selectMarker(picked)
          }}
        />
      ) : (
        <>
          <CanvasTruncatedNotice canvasId={space.id} />
          <SpaceCanvas
            key={space.id}
            space={space}
            picking={mapView.aiming}
            focus={mapView.focus}
            onMapClick={(at) => (mapView.aiming ? void aimAt(at) : selectNode(null))}
            overlay={(
              <>
                <SpaceNav spaces={spaces} space={space} onOpen={(id) => mapView.openSpace(id)} alarmed={alarmed} />
                <Stack
                  direction="row"
                  spacing={0.5}
                  sx={{ position: 'absolute', left: 10, bottom: 36, zIndex: 1000 }}
                >
                  <DetectionsToggle on={mapView.detections} onChange={mapView.setDetections} />
                  <TracksToggle on={mapView.tracks} onChange={mapView.setTracks} />
                </Stack>
                <Tooltip title={t('maps.search.tab')} placement="right">
                  <Button
                    size="small"
                    variant="contained"
                    aria-label={t('maps.search.tab')}
                    onClick={() => setSearchOpen((open) => !open)}
                    sx={{ position: 'absolute', left: 10, bottom: 76, zIndex: 1000, minWidth: 0, px: 1 }}
                  >
                    <SearchIcon fontSize="small" />
                  </Button>
                </Tooltip>
                {searchOpen ? (
                  <Box sx={{
                    position: 'absolute', left: 10, top: 56, bottom: 112, width: 340, zIndex: 1200,
                    overflowY: 'auto', bgcolor: 'rgba(40,40,40,0.96)', borderRadius: 1, p: 1,
                    border: 1, borderColor: 'divider',
                  }}>
                    <ObjectSearch space={space} onSelect={(picked) => {
                      setSearchOpen(false)
                      selectMarker(picked)
                    }} />
                  </Box>
                ) : null}
                <LiveTracks space={space} />
              </>
            )}
          >
            {space.plan && <PlanOverlay space={space} />}
            {mapView.detections && space.id && <DetectionsLayer spaceId={space.id} />}
            <FiguresLayer
              figures={spaceData.figures}
              states={statesById}
              alarms={alarmsById}
              descriptions={descriptions}
              levels={levels}
              selectedId={nodeId}
              onSelect={(id) => { const picked = markers[id]; if (picked) selectMarker(picked) }}
              skipIds={cameraFigureIds}
            />
            {tracksSpaceId === space.id && tracks.length > 0 && (
              <TracksLayer tracks={tracks} markers={markers} />
            )}
            <Footprints
              nested={nested}
              alarmed={alarmed}
              levels={levels}
              zoomLevels={spaceZoomLevels}
              onPick={(nestedSpace) => {
                if (!nestedSpace.id) return
                const picked = markers[nestedSpace.id]
                if (picked) selectMarker(picked)
              }}
            />
            {here.map((p) => {
              const camera = camerasById[p.cameraId]
              const node = nodeForPlacement(p)
              return (
                <CameraMarker
                  key={p.cameraId}
                  placement={p}
                  label={camera?.name || p.cameraId}
                  color={placementColor(p)}
                  selected={p.cameraId === selectedCameraId}
                  dimmed={!!selectedCameraId && p.cameraId !== selectedCameraId}
                  alarm={byCamera.get(p.cameraId) ?? null}
                  levels={levels}
                  visual={node ? figureById.get(node.id)?.visual : undefined}
                  zoomLevel={node ? figureById.get(node.id)?.zoomLevel : undefined}
                  diagramLink={deviceDiagram && node?.id === nodeId
                    ? {
                        label: t('diagramEditor.openDeviceDiagram'),
                        visual: deviceDiagram.visual,
                        onOpen: () => {
                          mapView.openDiagram(deviceDiagram.diagram.id)
                          selectNode(deviceDiagram.diagram.id)
                        },
                      }
                    : undefined}
                  onSelect={() => void selectCamera(p.cameraId)}
                />
              )
            })}
            {selectedPlacement && mapView.aimTarget && (
              <Polyline
                positions={[[selectedPlacement.lat, selectedPlacement.lon],
                  [mapView.aimTarget.lat, mapView.aimTarget.lon]]}
                pathOptions={{ color: mapView.aimError ? '#ef5350' : '#ffca28', weight: 2, dashArray: '6 6' }}
                interactive={false}
              />
            )}
          </SpaceCanvas>
        </>
      )}
    </Box>
  )
}

/** The look the map's corner switches share; their row is positioned by the Stack that holds them. */
const mapToggleSx = {
  py: 0.25, px: 1,
  bgcolor: 'rgba(40,40,40,0.85)', '&.Mui-selected': { bgcolor: 'rgba(40,40,40,0.95)' },
}

/** Shows or hides detections on the map, in the map's corner above the scale. */
function DetectionsToggle({ on, onChange }: { on: boolean; onChange: (on: boolean) => void }) {
  const { t } = useTranslation()
  return (
    <Tooltip title={t('maps.detectionsHint')} placement="right">
      <ToggleButton
        value="detections"
        size="small"
        selected={on}
        onChange={() => onChange(!on)}
        sx={mapToggleSx}
      >
        <PersonPinCircleIcon fontSize="small" sx={{ mr: 0.5 }} />
        {t('maps.detections')}
      </ToggleButton>
    </Tooltip>
  )
}

/** Shows or hides the live layer of recorded observations, beside the detections switch. */
function TracksToggle({ on, onChange }: { on: boolean; onChange: (on: boolean) => void }) {
  const { t } = useTranslation()
  return (
    <Tooltip title={t('maps.tracks.hint')} placement="right">
      <ToggleButton
        value="tracks"
        size="small"
        selected={on}
        onChange={() => onChange(!on)}
        sx={mapToggleSx}
      >
        <TimelineIcon fontSize="small" sx={{ mr: 0.5 }} />
        {t('maps.tracks.label')}
      </ToggleButton>
    </Tooltip>
  )
}
