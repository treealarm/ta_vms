import { useEffect, useState } from 'react'
import { Alert, Box, Chip, Stack, ToggleButton, Tooltip, Typography } from '@mui/material'
import GpsFixedIcon from '@mui/icons-material/GpsFixed'
import { useTranslation } from 'react-i18next'
import type { ControlObjectDto } from '../../dto/dtos'
import { useAppSelector } from '../../store'
import { getControlObject } from '../../api/controlApi'
import ObjectControl from '../control/ObjectControl'
import NodeGuard from '../control/NodeGuard'
import NodeStateChips from '../objects/NodeStateChips'
import { useMapView } from './mapViewState'
import { useOperatorContext } from './operatorState'
import { useMapSpatialContext } from './useMapSpatialContext'

/**
 * The selected object's live block: its state and the controls that belong to it — a camera's, a
 * sensor's or a relay's row from the control list, or a container's own guard — plus PTZ aiming
 * for a camera with telemetry. It is a section of the right details panel and never floats over
 * the canvas; the object's name and the way into its Overview belong to the panel's own header.
 */
export default function MapObjectCard() {
  const { t } = useTranslation()
  const { marker, capabilities } = useOperatorContext()
  const mapView = useMapView()
  const { cameraId, hasTelemetry, aimUnavailable } = useMapSpatialContext()
  const { setAiming } = mapView

  // Aiming is an armed click on the canvas, and this card holds its only control: leaving the
  // card — another tab, a folded panel, another camera — disarms it, or the canvas would keep
  // picking points with nothing on screen to stop it. The result of the last aim stays.
  useEffect(() => () => setAiming(false), [setAiming, cameraId])

  const state = useAppSelector((s) => (marker ? s.states.states[marker.id] : undefined))
  const alarm = useAppSelector((s) => (marker ? s.states.alarms[marker.id] : undefined))
  const descriptions = useAppSelector((s) => s.states.descriptions)
  const camera = useAppSelector((s) => (cameraId ? s.live.cameraStatesById[cameraId] : undefined))
  const [control, setControl] = useState<{ nodeId: string; row: ControlObjectDto | null } | null>(null)
  const [nonce, setNonce] = useState(0)

  const markerId = marker?.id ?? null
  const markerKind = marker?.nodeKind ?? null
  useEffect(() => {
    // A camera and a part both have a control row; a container has its own guard instead.
    if (!markerId || (markerKind !== 'part' && markerKind !== 'camera')) return

    let cancelled = false
    void getControlObject(markerId)
      .then((row) => { if (!cancelled) setControl({ nodeId: markerId, row }) })
      .catch(() => { if (!cancelled) setControl({ nodeId: markerId, row: null }) })
    return () => { cancelled = true }
  }, [markerId, markerKind, nonce])

  if (!marker) return null

  // The answer must be this node's: a part selected before keeps its row until the next lands.
  const controlRow = (marker.nodeKind === 'part' || marker.nodeKind === 'camera')
    && control?.nodeId === marker.id
    ? control.row
    : null
  const guardable = marker.nodeKind !== 'part' && marker.nodeKind !== 'camera'
    && capabilities?.armable === true

  return (
    <Box sx={{ display: 'flex', flexDirection: 'column', gap: 1 }}>
      <Stack direction="row" spacing={0.5} flexWrap="wrap" useFlexGap>
        {marker.present === false
          ? <Chip size="small" color="warning" label={t('maps.node.fault')} />
          : <NodeStateChips state={state} alarm={alarm} descriptions={descriptions} present={marker.present} />}
      </Stack>

      {controlRow ? (
        <ObjectControl row={controlRow} onChanged={() => setNonce((n) => n + 1)} />
      ) : null}

      {guardable ? (
        <NodeGuard objectId={marker.id} onChanged={() => setNonce((n) => n + 1)} />
      ) : null}

      {camera && hasTelemetry ? (
        <Stack spacing={0.75}>
          <Tooltip title={aimUnavailable ?? t('maps.aimHint')}>
            <span>
              <ToggleButton
                size="small"
                value="aim"
                fullWidth
                disabled={!!aimUnavailable}
                selected={mapView.aiming}
                onChange={() => mapView.setAiming(!mapView.aiming)}
              >
                <GpsFixedIcon fontSize="small" sx={{ mr: 1 }} />{t('maps.aimHere')}
              </ToggleButton>
            </span>
          </Tooltip>
          {aimUnavailable ? (
            <Typography variant="caption" color="text.secondary">{aimUnavailable}</Typography>
          ) : null}
          {mapView.aimError ? <Alert severity="error">{mapView.aimError}</Alert> : null}
          {mapView.aimResult ? (
            <Alert severity={mapView.aimResult.extrapolated ? 'warning' : 'success'}>
              {t('maps.aimed', {
                dist: mapView.aimResult.distanceM.toFixed(0),
                az: mapView.aimResult.azimuthDeg.toFixed(0),
              })}
              {mapView.aimResult.extrapolated ? ` ${t('ptzGeo.extrapolated')}` : ''}
            </Alert>
          ) : null}
        </Stack>
      ) : null}
    </Box>
  )
}
