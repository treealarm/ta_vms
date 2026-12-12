import { useState } from 'react'
import { Box, Button, Collapse, Divider, FormControlLabel, Stack, Switch, TextField, Typography } from '@mui/material'
import ExpandLessIcon from '@mui/icons-material/ExpandLess'
import ExpandMoreIcon from '@mui/icons-material/ExpandMore'
import { useTranslation } from 'react-i18next'
import { useNavigate } from 'react-router-dom'
import type { DevicePlacementDto, CameraSetupDto, GeoPointDto, LandmarkDto, SpaceDto } from '../../dto/dtos'
import type { MapMarker } from '../../dto/mapDtos'
import NodeIdentity from '../objects/NodeIdentity'
import FootprintPoints from './FootprintPoints'
import NumberField from './NumberField'
import ZoomLevelField from './ZoomLevelField'
import CameraUnifiedCard from '../CameraUnifiedCard'
import { formatLatLon } from './spatialUtils'

type CameraProps = {
  camera: CameraSetupDto | undefined
  placement: DevicePlacementDto
  /** The node that carries this placement: its shape carries the scale layer. */
  nodeId?: string
  /** The node itself: its name, id and the device it is a picture of. */
  node?: MapMarker
  /** Whether the canvas this stands on is a map; a plan is looked at at one scale and has no layers. */
  showLayer?: boolean
  /** Where the camera really stands, when that is another space; null when it stands nowhere. */
  referenceSpace: SpaceDto | null
  /** Draws the device's diagram under this picture, and opens it. */
  onDeviceDiagram?: () => void
  onChange: (placement: DevicePlacementDto) => void
  onRemove: () => void
  onCalibrate: () => void
  onGoToReference: () => void
  onClose: () => void
}

/** The selected camera's placement in this space. Each field saves when left; drags on the map save on release. */
export function CameraPlacementPanel({
  camera, placement, nodeId, node, showLayer,
  referenceSpace, onDeviceDiagram, onChange, onRemove, onCalibrate, onGoToReference, onClose,
}: CameraProps) {
  const { t } = useTranslation()
  const navigate = useNavigate()
  // The sector is drawing only -- aiming never reads it -- so it stays folded until asked for.
  const [sectorOpen, setSectorOpen] = useState(false)
  const set = <K extends keyof DevicePlacementDto>(key: K) => (value: DevicePlacementDto[K]) =>
    onChange({ ...placement, [key]: value })

  return (
    <Stack spacing={1.5} sx={{ p: 1.5 }}>
      <Box>
        {/* This picture is a replica: the device's own node — its parts, its diagram — is elsewhere
            in the tree, and the panel names it and goes there. */}
        {node ? (
          <NodeIdentity
            node={node}
            onSelect={(id) => navigate(`/admin/nodes?node=${encodeURIComponent(id)}`)}
          />
        ) : (
          <Typography variant="subtitle2" noWrap>{camera?.name || placement.deviceId}</Typography>
        )}
        <Typography variant="caption" color="text.secondary" display="block" sx={{ mt: 0.5 }}>
          {formatLatLon(placement.lat, placement.lon)}
        </Typography>
      </Box>

      {/* The device itself, beside its placement: one camera, and the map is where it stands. */}
      {camera ? (
        <Box>
          <Box sx={{ height: 200, border: 1, borderColor: 'divider', borderRadius: 1, overflow: 'hidden' }}>
            <CameraUnifiedCard camera={camera} slotKey={`editor:${camera.cameraId}`} />
          </Box>
          <Stack direction="row" spacing={1}>
            <Button
              size="small"
              sx={{ px: 0 }}
              onClick={() => navigate(`/admin/cameras?camera=${encodeURIComponent(camera.cameraId)}`)}
            >
              {t('maps.editor.cameraSettings')}
            </Button>
            {onDeviceDiagram ? (
              <Button size="small" sx={{ px: 0 }} onClick={onDeviceDiagram}>
                {t('diagramEditor.deviceDiagram')}
              </Button>
            ) : null}
          </Stack>
        </Box>
      ) : null}
      <Box>
        <FormControlLabel
          control={<Switch size="small" checked={placement.isReference} onChange={(e) => set('isReference')(e.target.checked)} />}
          label={t('maps.reference')}
        />
        <Typography variant="caption" color="text.secondary" display="block">
          {placement.isReference
            ? t('maps.referenceHint')
            : referenceSpace ? t('maps.pictureOf', { name: referenceSpace.name }) : t('maps.noReference')}
        </Typography>
        {!placement.isReference && referenceSpace && (
          <Button size="small" onClick={onGoToReference} sx={{ px: 0 }}>{t('maps.goToReference')}</Button>
        )}
      </Box>
      <NumberField label={t('maps.cameraHeight')} value={placement.heightM ?? 0} onCommit={set('heightM')} helperText={t('maps.cameraHeightHint')} />
      <NumberField label={t('maps.heading')} value={placement.headingDeg ?? 0} onCommit={set('headingDeg')} helperText={t('maps.headingHint')} />
      <Box>
        <Button
          size="small"
          color="inherit"
          onClick={() => setSectorOpen((v) => !v)}
          startIcon={sectorOpen ? <ExpandLessIcon /> : <ExpandMoreIcon />}
          sx={{ px: 0, color: 'text.secondary', textTransform: 'none' }}
        >
          {t('maps.sector')}
        </Button>
        <Collapse in={sectorOpen}>
          <Typography variant="caption" color="text.secondary" display="block" sx={{ mb: 1 }}>
            {t('maps.sectorHint')}
          </Typography>
          <Stack direction="row" spacing={1}>
            <NumberField label={t('maps.hfov')} value={placement.hfovDeg ?? 0} min={1} max={360} onCommit={set('hfovDeg')} />
            <NumberField label={t('maps.range')} value={placement.rangeM ?? 0} min={1} onCommit={set('rangeM')} />
          </Stack>
        </Collapse>
      </Box>
      {camera && placement.isReference && (
        <>
          <Divider />
          <Typography variant="caption" color="text.secondary">
            {camera.hasTelemetry ? t('ptzGeo.panelHint') : t('ground.panelHint')}
          </Typography>
          <Button variant="outlined" size="small" onClick={onCalibrate}>{t('ptzGeo.open')}</Button>
        </>
      )}
      {showLayer ? (
        <>
          <Divider />
          <ZoomLevelField nodeId={nodeId} />
        </>
      ) : null}
      <Divider />
      <Stack direction="row" spacing={1}>
        <Button color="error" size="small" onClick={onRemove}>{t('maps.removeFromSpace')}</Button>
        <Button size="small" onClick={onClose} sx={{ ml: 'auto' }}>{t('common.close')}</Button>
      </Stack>
    </Stack>
  )
}

type DevicePlacementProps = {
  placement: DevicePlacementDto
  /** The device's name: the replica is a picture of it, not an object of its own. */
  name: string
  /** The kind's label, from the registry descriptor. */
  kindLabel: string
  /** The replica carrying the placement: its scale layer is the node's own. */
  nodeId?: string
  /** Whether the canvas this stands on is a map; a plan has no layers. */
  showLayer?: boolean
  onRemove: () => void
  onClose: () => void
}

/**
 * A non-camera device's picture on a space. The point is the replica's, so the device moves by
 * dragging it on the canvas; this panel says what stands here and takes it off the canvas.
 */
export function DevicePlacementPanel({
  placement, name, kindLabel, nodeId, showLayer, onRemove, onClose,
}: DevicePlacementProps) {
  const { t } = useTranslation()
  return (
    <Stack spacing={1.5} sx={{ p: 1.5 }}>
      <Box>
        <Typography variant="subtitle2" noWrap>{name}</Typography>
        <Typography variant="caption" color="text.secondary" display="block">
          {kindLabel} · {formatLatLon(placement.lat, placement.lon)}
        </Typography>
      </Box>
      <Typography variant="caption" color="text.secondary">{t('maps.devicePlacementHint')}</Typography>
      {showLayer ? (
        <>
          <Divider />
          <ZoomLevelField nodeId={nodeId} />
        </>
      ) : null}
      <Divider />
      <Stack direction="row" spacing={1}>
        <Button color="error" size="small" onClick={onRemove}>{t('maps.removeFromSpace')}</Button>
        <Button size="small" onClick={onClose} sx={{ ml: 'auto' }}>{t('common.close')}</Button>
      </Stack>
    </Stack>
  )
}

type LandmarkProps = {
  landmark: LandmarkDto
  showLayer?: boolean
  onChange: (landmark: LandmarkDto) => void
  onRemove: () => void
  onClose: () => void
}

/** A landmark's name and height. Its position is changed by dragging it. */
export function LandmarkPanel({ landmark, showLayer, onChange, onRemove, onClose }: LandmarkProps) {
  const { t } = useTranslation()
  const [name, setName] = useState(landmark.name)

  return (
    <Stack spacing={1.5} sx={{ p: 1.5 }}>
      <Box>
        <Typography variant="subtitle2">{t('maps.landmark')}</Typography>
        <Typography variant="caption" color="text.secondary">{formatLatLon(landmark.lat, landmark.lon)}</Typography>
      </Box>
      <TextField
        size="small"
        label={t('common.name')}
        value={name}
        onChange={(e) => setName(e.target.value)}
        onBlur={() => { if (name.trim() && name !== landmark.name) onChange({ ...landmark, name: name.trim() }) }}
        onKeyDown={(e) => { if (e.key === 'Enter') (e.target as HTMLInputElement).blur() }}
      />
      <NumberField
        label={t('maps.landmarkHeight')}
        value={landmark.heightM}
        onCommit={(heightM) => onChange({ ...landmark, heightM })}
        helperText={t('maps.landmarkHeightHint')}
      />
      <Typography variant="caption" color="text.secondary">{t('maps.landmarkHint')}</Typography>
      {showLayer ? (
        <>
          <Divider />
          <ZoomLevelField nodeId={landmark.id} />
        </>
      ) : null}
      <Divider />
      <Stack direction="row" spacing={1}>
        <Button color="error" size="small" onClick={onRemove}>{t('common.delete')}</Button>
        <Button size="small" onClick={onClose} sx={{ ml: 'auto' }}>{t('common.close')}</Button>
      </Stack>
    </Stack>
  )
}

type FootprintProps = {
  space: SpaceDto
  /** The ring as it stands, the vertex drag's draft included. */
  points: GeoPointDto[]
  /** The outline was changed by hand: a corner moved by its numbers, added or taken away. */
  onChangePoints: (points: GeoPointDto[]) => void
  showLayer?: boolean
  onOpen: () => void
  onRemoveFootprint: () => void
  onClose: () => void
}

/** A nested space selected by its footprint on this one: open it, or reshape the outline. */
export function FootprintPanel({
  space, points, onChangePoints, showLayer, onOpen, onRemoveFootprint, onClose,
}: FootprintProps) {
  const { t } = useTranslation()
  return (
    <Stack spacing={1.5} sx={{ p: 1.5 }}>
      <Box>
        <Typography variant="subtitle2" noWrap>{space.name}</Typography>
        <Typography variant="caption" color="text.secondary">{t('maps.footprintOf')}</Typography>
      </Box>
      <Button variant="contained" size="small" onClick={onOpen}>{t('maps.openSpace')}</Button>
      <Typography variant="caption" color="text.secondary">{t('maps.footprintHint')}</Typography>
      <Divider />
      <FootprintPoints points={points} onChange={onChangePoints} />
      {showLayer ? (
        <>
          <Divider />
          <ZoomLevelField nodeId={space.id} />
        </>
      ) : null}
      <Divider />
      <Stack direction="row" spacing={1}>
        <Button
          color="error"
          size="small"
          disabled={points.length === 0}
          onClick={() => {
            if (window.confirm(t('maps.confirmRemoveFootprint', { name: space.name }))) onRemoveFootprint()
          }}
        >
          {t('maps.removeFootprint')}
        </Button>
        <Button size="small" onClick={onClose} sx={{ ml: 'auto' }}>{t('common.close')}</Button>
      </Stack>
    </Stack>
  )
}
