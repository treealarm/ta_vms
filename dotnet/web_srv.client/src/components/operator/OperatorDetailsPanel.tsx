import { useEffect } from 'react'
import { useNavigate } from 'react-router-dom'
import {
  Badge, Box, Button, CircularProgress, Divider, IconButton, Stack, Tooltip, Typography,
} from '@mui/material'
import AccountTreeIcon from '@mui/icons-material/AccountTree'
import CenterFocusStrongIcon from '@mui/icons-material/CenterFocusStrong'
import ChevronLeftIcon from '@mui/icons-material/ChevronLeft'
import ChevronRightIcon from '@mui/icons-material/ChevronRight'
import CloseIcon from '@mui/icons-material/Close'
import HistoryIcon from '@mui/icons-material/History'
import NotificationsActiveIcon from '@mui/icons-material/NotificationsActive'
import OpenInNewIcon from '@mui/icons-material/OpenInNew'
import { useTranslation } from 'react-i18next'
import { useAppDispatch, useAppSelector } from '../../store'
import {
  contextAlarmsKey, loadContextAlarms, nextContextAlarmsGeneration,
} from '../../store/contextAlarmsSlice'
import { useDeviceDiagramLink } from '../maps/useDeviceDiagram'
import MapObjectCard from './MapObjectCard'
import { useMapView } from './mapViewState'
import { useOperatorContext } from './operatorState'
import { tabsForNode } from './tabRegistry'

/** How stale the panel's alarm count may get; an alarm is a state, like the map's list reads it. */
const COUNTER_POLL_MS = 15000

/**
 * The right panel: the selected object wherever the operator is in the workplace. It carries the
 * identity and the actions the object needs from any tab — find it on a canvas, show it in the
 * tree, open its journal, open the diagram its template draws, drop the selection — and, on the
 * Map tab, the live card that used to float over the canvas. Collapsing it leaves a rail and
 * keeps the selection; the panel's content unmounts, so its alarm polling stops with it.
 */
export default function OperatorDetailsPanel() {
  const { t } = useTranslation()
  const dispatch = useAppDispatch()
  const navigate = useNavigate()
  const {
    nodeId, marker, capabilities, tab, setTab, selectNode, showInTree, nodeStatus,
    detailsCollapsed, setDetailsCollapsed,
  } = useOperatorContext()
  const mapView = useMapView()

  const key = contextAlarmsKey(nodeId, 'context')
  const counter = useAppSelector((s) => s.contextAlarms.pages[key])
  // A zone acknowledgement names no rows, so the counter reloads rather than patching its page.
  const revision = useAppSelector((s) => s.contextAlarms.revision)
  const deviceDiagram = useDeviceDiagramLink(marker)
  const tabs = tabsForNode(marker?.nodeKind, capabilities)
  const hasMapTab = tabs.some((candidate) => candidate.key === 'map')

  useEffect(() => {
    // A collapsed panel shows no counter, so it does not poll; a node that is gone has none.
    if (!nodeId || nodeStatus !== 'ready' || detailsCollapsed) return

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
  }, [dispatch, key, nodeId, revision, nodeStatus, detailsCollapsed])

  if (!nodeId) return null

  if (detailsCollapsed) {
    return (
      <Box
        component="aside"
        sx={{
          width: 36,
          flexShrink: 0,
          borderLeft: 1,
          borderColor: 'divider',
          display: 'flex',
          flexDirection: 'column',
          alignItems: 'center',
          minHeight: 0,
        }}
      >
        <Tooltip title={t('operator.details.expand')} placement="left">
          <IconButton
            size="small"
            aria-label={t('operator.details.expand')}
            onClick={() => setDetailsCollapsed(false)}
            sx={{ mt: 0.5 }}
          >
            <ChevronLeftIcon fontSize="small" />
          </IconButton>
        </Tooltip>
      </Box>
    )
  }

  const open = counter?.open.length ?? 0
  const more = counter?.openHasMore ?? false
  const missing = nodeStatus === 'missing'
  const kind = marker?.nodeKind ?? 'object'

  return (
    <Box
      component="aside"
      aria-label={t('operator.details.title')}
      sx={{
        width: 320,
        flexShrink: 0,
        borderLeft: 1,
        borderColor: 'divider',
        display: 'flex',
        flexDirection: 'column',
        minHeight: 0,
      }}
    >
      <Stack
        direction="row"
        alignItems="flex-start"
        spacing={0.5}
        sx={{ px: 1.5, pt: 1, pb: 0.5, flexShrink: 0 }}
      >
        <Box sx={{ flex: 1, minWidth: 0 }}>
          <Typography variant="subtitle1" fontWeight={600} noWrap title={marker?.name || nodeId}>
            {marker?.name || nodeId}
          </Typography>
          <Typography variant="caption" color="text.secondary">
            {missing ? t('operator.details.missing') : t(`maps.node.kind.${kind}`)}
          </Typography>
        </Box>
        {nodeStatus === 'loading' ? <CircularProgress size={16} sx={{ mt: 0.5 }} /> : null}
        <Tooltip title={t('operator.details.collapse')}>
          <IconButton
            size="small"
            aria-label={t('operator.details.collapse')}
            onClick={() => setDetailsCollapsed(true)}
          >
            <ChevronRightIcon fontSize="small" />
          </IconButton>
        </Tooltip>
      </Stack>

      {missing ? (
        <Box sx={{ px: 1.5, pb: 1.5 }}>
          <Button size="small" onClick={() => selectNode(null)}>{t('operator.header.clear')}</Button>
        </Box>
      ) : (
        <Box
          sx={{
            flex: 1,
            minHeight: 0,
            overflowY: 'auto',
            px: 1.5,
            pb: 1.5,
            display: 'flex',
            flexDirection: 'column',
            gap: 1,
          }}
        >
          <Box>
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
          </Box>

          <Stack direction="row" spacing={0.25} flexWrap="wrap" useFlexGap>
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
                <IconButton
                  size="small"
                  aria-label={t('diagramEditor.openDeviceDiagram')}
                  onClick={() => {
                    mapView.openDiagram(deviceDiagram.diagram.id)
                    setTab('map')
                  }}
                >
                  <OpenInNewIcon fontSize="small" />
                </IconButton>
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

            <Tooltip title={t('maps.node.journal')}>
              <IconButton
                size="small"
                aria-label={t('maps.node.journal')}
                onClick={() => navigate(`/operator/events?node=${encodeURIComponent(nodeId)}`)}
              >
                <HistoryIcon fontSize="small" />
              </IconButton>
            </Tooltip>

            <Tooltip title={t('operator.header.clear')}>
              <IconButton
                size="small"
                aria-label={t('operator.header.clear')}
                onClick={() => selectNode(null)}
              >
                <CloseIcon fontSize="small" />
              </IconButton>
            </Tooltip>
          </Stack>

          {tab !== 'overview' ? (
            <Button
              size="small"
              onClick={() => setTab('overview')}
              sx={{ alignSelf: 'flex-start' }}
            >
              {t('operator.quick.overview')}
            </Button>
          ) : null}

          {tab === 'map' ? (
            <>
              <Divider />
              <MapObjectCard />
            </>
          ) : null}
        </Box>
      )}
    </Box>
  )
}
