import { useEffect } from 'react'
import { useNavigate } from 'react-router-dom'
import { Badge, Box, Button, IconButton, Stack, Tooltip, Typography } from '@mui/material'
import AccountTreeIcon from '@mui/icons-material/AccountTree'
import CenterFocusStrongIcon from '@mui/icons-material/CenterFocusStrong'
import CloseIcon from '@mui/icons-material/Close'
import NotificationsActiveIcon from '@mui/icons-material/NotificationsActive'
import OpenInNewIcon from '@mui/icons-material/OpenInNew'
import { useTranslation } from 'react-i18next'
import { useAppDispatch, useAppSelector } from '../../store'
import { contextAlarmsKey, loadContextAlarms, nextContextAlarmsGeneration } from '../../store/contextAlarmsSlice'
import { useDeviceDiagramLink } from '../maps/useDeviceDiagram'
import { useMapView } from './mapViewState'
import { useOperatorContext } from './operatorState'
import { tabsForNode } from './tabRegistry'

/** How stale the header's alarm count may get; an alarm is a state, like the map's list reads it. */
const COUNTER_POLL_MS = 15000

/**
 * The selected node's identity and the things an operator does with it from anywhere: find it on
 * a canvas, show it in the tree, open its journal, open the diagram its template draws. The alarm
 * counter is the loaded, permitted open alarms — with a `+` while another page exists — never a
 * claim about the whole deployment.
 */
export default function OperatorNodeHeader() {
  const { t } = useTranslation()
  const dispatch = useAppDispatch()
  const navigate = useNavigate()
  const { nodeId, marker, capabilities, tab, setTab, selectNode, showInTree } = useOperatorContext()
  const mapView = useMapView()

  const key = contextAlarmsKey(nodeId, 'context')
  const counter = useAppSelector((s) => s.contextAlarms.pages[key])
  // A zone acknowledgement names no rows, so the counter reloads rather than patching its page.
  const revision = useAppSelector((s) => s.contextAlarms.revision)
  const deviceDiagram = useDeviceDiagramLink(marker)
  const tabs = tabsForNode(marker?.nodeKind, capabilities)
  const hasMapTab = tabs.some((candidate) => candidate.key === 'map')

  useEffect(() => {
    if (!nodeId) return

    const load = () => dispatch(loadContextAlarms({
      key,
      objectId: nodeId,
      includeDescendants: true,
      includeDevices: true,
      generation: nextContextAlarmsGeneration(key),
    }))
    void load()
    const timer = window.setInterval(() => void load(), COUNTER_POLL_MS)
    return () => window.clearInterval(timer)
  }, [dispatch, key, nodeId, revision])

  if (!nodeId) return null

  const open = counter?.open.length ?? 0
  const more = counter?.openHasMore ?? false
  const kind = marker?.nodeKind ?? 'object'

  return (
    <Stack
      direction="row"
      alignItems="center"
      spacing={1}
      sx={{ px: 1.5, py: 0.75, borderBottom: 1, borderColor: 'divider', flexShrink: 0 }}
    >
      <Box sx={{ flex: 1, minWidth: 0 }}>
        <Typography variant="subtitle1" fontWeight={600} noWrap>
          {marker?.name || nodeId}
        </Typography>
        <Typography variant="caption" color="text.secondary">
          {t(`maps.node.kind.${kind}`)}
        </Typography>
      </Box>

      <Tooltip title={t('operator.header.openAlarmsHint')}>
        <Badge
          color="error"
          badgeContent={open > 0 ? `${open}${more ? '+' : ''}` : undefined}
          overlap="rectangular"
        >
          <Button
            size="small"
            startIcon={<NotificationsActiveIcon fontSize="small" />}
            onClick={() => setTab('alarms')}
            sx={{ minWidth: 0 }}
          >
            {t('operator.header.openAlarms', { count: open })}
          </Button>
        </Badge>
      </Tooltip>

      {hasMapTab ? (
        <Tooltip title={t('maps.node.locate')}>
          <span>
            <IconButton
              size="small"
              aria-label={t('maps.node.locate')}
              onClick={() => setTab('map')}
              color={tab === 'map' ? 'primary' : 'default'}
            >
              <CenterFocusStrongIcon fontSize="small" />
            </IconButton>
          </span>
        </Tooltip>
      ) : null}

      {deviceDiagram ? (
        <Tooltip title={t('diagramEditor.openDeviceDiagram')}>
          <Button
            size="small"
            startIcon={<OpenInNewIcon fontSize="small" />}
            onClick={() => {
              mapView.openDiagram(deviceDiagram.diagram.id)
              setTab('map')
            }}
          >
            {t('diagramEditor.deviceDiagram')}
          </Button>
        </Tooltip>
      ) : null}

      <Tooltip title={t('maps.node.showInTree')}>
        <IconButton
          size="small"
          aria-label={t('maps.node.showInTree')}
          onClick={() => void showInTree(nodeId)}
        >
          <AccountTreeIcon fontSize="small" />
        </IconButton>
      </Tooltip>

      <Button
        size="small"
        onClick={() => navigate(`/operator/events?node=${encodeURIComponent(nodeId)}`)}
      >
        {t('maps.node.journal')}
      </Button>

      <Tooltip title={t('operator.header.clear')}>
        <IconButton size="small" aria-label={t('operator.header.clear')} onClick={() => selectNode(null)}>
          <CloseIcon fontSize="small" />
        </IconButton>
      </Tooltip>
    </Stack>
  )
}
