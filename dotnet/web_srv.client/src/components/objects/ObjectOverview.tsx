import { useEffect, useState, type ReactNode } from 'react'
import { Alert, Box, Button, Chip, Divider, Stack, Typography } from '@mui/material'
import { useTranslation } from 'react-i18next'
import type { MapExtraProperty } from '../../dto/mapDtos'
import type { ControlObjectDto } from '../../dto/dtos'
import { getControlObject, getNodeArming } from '../../api/controlApi'
import { useAppDispatch, useAppSelector } from '../../store'
import { loadNodes, loadObjProps } from '../../store/objectsSlice'
import { loadObjectEvents } from '../../store/eventsSlice'
import { AlarmActionButton } from '../alarms/AlarmAction'
import { alarmsForNode } from '../alarms/alarmActions'
import CameraUnifiedCard from '../CameraUnifiedCard'
import ObjectControl from '../control/ObjectControl'
import NodeGuard from '../control/NodeGuard'
import NodeIdentity from './NodeIdentity'
import NodeStateChips from './NodeStateChips'

type Props = {
  nodeId: string
  onSelect: (id: string) => void
  onSelectCamera?: (cameraId: string) => void
  /** The summary lists are limited; the full ones live in their own tabs. */
  onOpenAlarms: () => void
  onOpenStates: () => void
}

/** How many rows a summary section shows before it links to the full tab. */
const SUMMARY_ROWS = 5

/**
 * The Overview tab: what the node is, its live card, its own state, its properties and latest
 * events — a summary, not a second full screen. Lists stop at a handful of rows and link into the
 * States and Alarms tabs; paging, filters and bulk actions never live here.
 */
export default function ObjectOverview({
  nodeId, onSelect, onSelectCamera, onOpenAlarms, onOpenStates,
}: Props) {
  const { t } = useTranslation()
  const dispatch = useAppDispatch()
  const marker = useAppSelector((s) => s.objects.markers[nodeId])
  const props = useAppSelector((s) => s.objects.props[nodeId])
  const state = useAppSelector((s) => s.states.states[nodeId])
  const alarm = useAppSelector((s) => s.states.alarms[nodeId])
  const descriptions = useAppSelector((s) => s.states.descriptions)
  const events = useAppSelector((s) => s.events.byObject[nodeId])
  const openAlarms = useAppSelector((s) => s.alarms.open)
  const closedAlarms = useAppSelector((s) => s.alarms.closed)
  const camera = useAppSelector((s) => {
    const cameraId = s.objects.markers[nodeId]?.cameraId
    return cameraId ? s.live.cameraStatesById[cameraId] : undefined
  })

  useEffect(() => {
    void dispatch(loadObjProps(nodeId))
    void dispatch(loadObjectEvents(nodeId))
  }, [nodeId, dispatch])

  // A node selected on the canvas may arrive before the tree has read it.
  useEffect(() => {
    if (!marker) void dispatch(loadNodes([nodeId]))
  }, [marker, nodeId, dispatch])

  const kind = marker?.nodeKind ?? 'object'
  const childrenAlarms = alarm?.childrenAlarms ?? 0
  const states = state?.states ?? []
  // The alarm entity is the map's, not this panel's: a camera shows its sensors' alarms too, since
  // the circle on the map is the camera while the condition may stand on a part of it.
  const nodeAlarms = marker
    ? alarmsForNode([...openAlarms, ...closedAlarms], marker)
    : []

  // A device part answers with the same control row the Control panel shows, resolved by the
  // server through its owner. A camera needs none of this: its card above already arms it.
  const [control, setControl] = useState<{ nodeId: string; row: ControlObjectDto | null } | null>(null)
  const [controlNonce, setControlNonce] = useState(0)
  useEffect(() => {
    if (kind !== 'part') return

    let cancelled = false
    void getControlObject(nodeId)
      .then((row) => { if (!cancelled) setControl({ nodeId, row }) })
      .catch(() => { if (!cancelled) setControl({ nodeId, row: null }) })
    return () => { cancelled = true }
  }, [kind, nodeId, controlNonce])

  const controlRow = kind === 'part' && control?.nodeId === nodeId ? control.row : null

  // A container — a space, a zone drawn on the map, a mnemonic — is guarded as a whole, and only
  // when devices actually stand through it.
  const [arming, setArming] = useState<{ nodeId: string; armable: boolean } | null>(null)
  useEffect(() => {
    if (kind === 'part' || kind === 'camera') return

    let cancelled = false
    void getNodeArming(nodeId)
      .then((answer) => { if (!cancelled) setArming({ nodeId, armable: answer?.armable ?? false }) })
      .catch(() => { if (!cancelled) setArming(null) })
    return () => { cancelled = true }
  }, [kind, nodeId, controlNonce])

  const guardable = arming?.nodeId === nodeId && arming.armable

  return (
    <Box sx={{ flex: 1, minHeight: 0, overflowY: 'auto', p: 2 }}>
      <Box sx={{ maxWidth: 900 }}>
        {marker ? (
          <Box sx={{ mb: 1.5 }}>
            <NodeIdentity
              node={marker}
              device={props?.device}
              onSelect={onSelect}
              onSelectCamera={onSelectCamera}
            />
          </Box>
        ) : null}

        {/* Presence is read from the node itself, not from a fault alarm. */}
        {marker?.present === false ? (
          <Alert severity="warning" sx={{ mb: 1.5 }}>{t('alarms.deviceAbsent')}</Alert>
        ) : null}

        {camera ? (
          <Box sx={{ height: 340, mb: 1.5 }}>
            <CameraUnifiedCard camera={camera} slotKey={`map:${camera.cameraId}`} />
          </Box>
        ) : marker?.cameraId ? (
          <Alert severity="info" sx={{ mb: 1.5 }}>{t('maps.node.cameraMissing')}</Alert>
        ) : null}

        {controlRow && (
          <Section title={t('control.title')}>
            <ObjectControl row={controlRow} onChanged={() => setControlNonce((n) => n + 1)} />
          </Section>
        )}

        {guardable && (
          <Section title={t('control.title')}>
            <NodeGuard objectId={nodeId} onChanged={() => setControlNonce((n) => n + 1)} />
          </Section>
        )}

        <Section
          title={t('alarms.section')}
          action={(
            <Button size="small" onClick={onOpenAlarms}>
              {t('operator.overview.openAlarms')}
            </Button>
          )}
        >
          {nodeAlarms.length > 0 ? (
            <Stack spacing={1}>
              {nodeAlarms.slice(0, SUMMARY_ROWS).map((row) => (
                <Box key={row.id ?? `${row.objectId}:${row.raisedAt}`}>
                  <Stack direction="row" spacing={1} alignItems="center">
                    <Typography variant="body2" noWrap sx={{ flex: 1, minWidth: 0 }}>
                      {row.objectName || nodeId}
                    </Typography>
                    <Typography variant="caption" color="text.secondary">
                      {t(`alarms.status.${row.status || 'active'}`)}
                    </Typography>
                  </Stack>
                  <Typography variant="caption" color="text.secondary" sx={{ display: 'block' }}>
                    {[
                      t(`alarms.source.${row.source || 'sensor'}`),
                      row.severity ? t(`alarms.severity.${row.severity}`) : '',
                      row.raisedAt ? formatTime(row.raisedAt) : '',
                    ].filter(Boolean).join(' · ')}
                  </Typography>
                  {row.status === 'closed' && row.closeReason === 'reset' ? (
                    <Typography variant="caption" color="text.secondary" sx={{ display: 'block' }}>
                      {t('alarms.closeReason.reset')}
                    </Typography>
                  ) : null}
                  {row.deviceAbsent ? (
                    <Chip size="small" color="warning" label={t('alarms.deviceAbsent')} sx={{ my: 0.5 }} />
                  ) : null}
                  {row.status !== 'closed' ? (
                    <Box sx={{ mt: 0.5 }}>
                      <AlarmActionButton alarm={row} />
                    </Box>
                  ) : null}
                </Box>
              ))}
              {nodeAlarms.length > SUMMARY_ROWS ? (
                <Button size="small" onClick={onOpenAlarms}>
                  {t('operator.overview.moreAlarms', { count: nodeAlarms.length })}
                </Button>
              ) : null}
            </Stack>
          ) : (
            <Typography variant="body2" color="text.secondary">{t('maps.noAlarms')}</Typography>
          )}
        </Section>

        <Section
          title={t('maps.node.states')}
          action={(
            <Button size="small" onClick={onOpenStates}>
              {t('operator.overview.openStates')}
            </Button>
          )}
        >
          <Stack direction="row" spacing={0.5} flexWrap="wrap" useFlexGap>
            {childrenAlarms > 0 ? (
              <Chip
                size="small"
                variant="outlined"
                color="error"
                label={t('maps.node.childAlarms', { count: childrenAlarms })}
              />
            ) : null}
            <NodeStateChips state={state} alarm={alarm} descriptions={descriptions} present={marker?.present} />
            {!alarm?.alarm && childrenAlarms === 0 && marker?.present !== false && states.length === 0 ? (
              <Typography variant="body2" color="text.secondary">{t('maps.node.noStates')}</Typography>
            ) : null}
          </Stack>
        </Section>

        <Section title={t('maps.node.properties')}>
          {props?.extraProps?.length ? (
            props.extraProps.map((prop) => <PropertyRow key={prop.propName} prop={prop} />)
          ) : (
            <Typography variant="body2" color="text.secondary">{t('maps.node.noProperties')}</Typography>
          )}
          {props?.visual?.color ? (
            <PropertyRow prop={{ propName: t('maps.node.color'), strVal: props.visual.color, visualType: '__clr' }} />
          ) : null}
          {props?.visual?.text ? (
            <PropertyRow prop={{ propName: t('maps.node.caption'), strVal: props.visual.text }} />
          ) : null}
        </Section>

        <Section title={t('maps.node.lastEvents')}>
          {events?.length ? (
            events.slice(0, SUMMARY_ROWS).map((event) => (
              <Stack key={event.id ?? event.timestamp} direction="row" spacing={1} sx={{ py: 0.15 }}>
                <Typography variant="caption" color="text.secondary" sx={{ whiteSpace: 'nowrap' }}>
                  {formatTime(event.timestamp)}
                </Typography>
                <Typography variant="body2" noWrap>
                  {[event.eventName, event.param0, event.param1].filter(Boolean).join(' · ')}
                </Typography>
              </Stack>
            ))
          ) : (
            <Typography variant="body2" color="text.secondary">{t('maps.node.noEvents')}</Typography>
          )}
        </Section>
      </Box>
    </Box>
  )
}

function Section({ title, action, children }: {
  title: string
  action?: ReactNode
  children: ReactNode
}) {
  return (
    <Box sx={{ mb: 1.5 }}>
      <Stack direction="row" alignItems="center">
        <Typography variant="overline" color="text.secondary" sx={{ flex: 1, lineHeight: 1.6 }}>
          {title}
        </Typography>
        {action}
      </Stack>
      <Divider sx={{ mb: 0.75 }} />
      {children}
    </Box>
  )
}

function PropertyRow({ prop }: { prop: MapExtraProperty }) {
  const raw = prop.strVal ?? ''
  const isColor = prop.visualType === '__clr'
  const text = prop.visualType === '__datetime' ? formatTime(raw) : raw

  return (
    <Stack direction="row" spacing={1} alignItems="flex-start" sx={{ py: 0.15 }}>
      <Typography variant="body2" color="text.secondary" sx={{ minWidth: 110, flexShrink: 0 }}>
        {prop.propName}
      </Typography>
      {isColor ? (
        <Box sx={{ width: 14, height: 14, borderRadius: 0.5, bgcolor: raw, mt: 0.25, flexShrink: 0 }} />
      ) : null}
      <Typography variant="body2" sx={{ wordBreak: 'break-word' }}>{text}</Typography>
    </Stack>
  )
}

function formatTime(iso?: string): string {
  if (!iso) return ''
  const date = new Date(iso)
  return Number.isNaN(date.getTime()) ? iso : date.toLocaleString()
}
