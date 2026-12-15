import { useMemo } from 'react'
import { Navigate, Route, Routes, useLocation, useNavigate, useSearchParams } from 'react-router-dom'
import { Box, IconButton, Stack, Tooltip } from '@mui/material'
import ChevronLeftIcon from '@mui/icons-material/ChevronLeft'
import ChevronRightIcon from '@mui/icons-material/ChevronRight'
import { useTranslation } from 'react-i18next'

import ViewControls from './ViewControls'
import GroupedNav from './GroupedNav'
import { operatorNavGroups, operatorSelectedKey, type NavLeaf } from './navGroups'
import { useAppSelector } from '../store'
import MonitorsView from './MonitorsView'
import EventsJournal from './events/EventsJournal'
import ArchiveGapsTab from './ArchiveGapsTab'
import SimulationFab from './SimulationFab'
import LogToggleButton from './LogToggleButton'
import ForensicSearchTab from './ForensicSearchTab'
import OperatorWorkplace from './operator/OperatorWorkplace'
import { OperatorStateProvider } from './operator/OperatorStateProvider'
import { useOperatorContext } from './operator/operatorState'
import { parseOperatorRoute } from './operator/operatorRoute'
import { operatorTabs } from './operator/tabRegistry'
import ObjectTreeControl from './operator/ObjectTreeControl'

/**
 * The operator shell. The object context lives here, around every operator route, because the
 * navigation and the object tree are one panel: the tree picks the object the navigation's tabs
 * act on, and both must read the same selection. `active` keeps the URL in step only on the
 * workplace route.
 */
export default function OperatorView() {
  const location = useLocation()
  const [searchParams] = useSearchParams()
  const current = location.pathname.split('/').pop() ?? ''
  const initial = parseOperatorRoute(searchParams)

  return (
    <OperatorStateProvider initial={initial} active={current === 'map'}>
      <OperatorShell current={current} />
    </OperatorStateProvider>
  )
}

function OperatorShell({ current }: { current: string }) {
  const { t } = useTranslation()
  const navigate = useNavigate()
  const allMonitors = useAppSelector((state) => state.monitors.monitors)
  const {
    nodeId, tab, scope, marker, treeCollapsed, navCollapsed, setNavCollapsed,
  } = useOperatorContext()

  const walls = useMemo(() => allMonitors.filter((m) => m.kind === 'wall'), [allMonitors])
  const boards = useMemo(() => allMonitors.filter((m) => m.kind === 'investigation'), [allMonitors])

  // The registry's list, the same for every object: the navigation does not change shape with the
  // selection. Only the Map tab's name follows the kind — a diagram's canvas is its schema.
  const tabs = useMemo(() => operatorTabs(marker?.nodeKind), [marker?.nodeKind])

  const groups = useMemo(
    () => operatorNavGroups(walls, boards, { nodeId, scope, tabs }),
    [walls, boards, nodeId, scope, tabs],
  )
  const requestedMonitorId = new URLSearchParams(location.search).get('monitorId')
  const selectedKey = useMemo(
    () => operatorSelectedKey(current, allMonitors, requestedMonitorId, tab),
    [current, allMonitors, requestedMonitorId, tab],
  )

  // A tab of the workplace is the same route with another parameter: on the workplace it
  // replaces the history entry, so Back leaves the workplace instead of walking through every
  // tab the operator tried. Coming from another route it is an ordinary transition and pushes.
  const onWorkplace = current === 'map'
  const openLeaf = (item: NavLeaf) => {
    const sameView = onWorkplace && item.target.startsWith('/operator/map')
    navigate(item.target, sameView ? { replace: true } : undefined)
  }

  const treeOnScreen = current === 'map'
  const navGrows = !treeOnScreen || treeCollapsed

  return (
    <Box sx={{ display: 'flex', height: '100%', overflow: 'hidden' }}>
      <Box sx={{ flex: 1, minWidth: 0, display: 'flex', flexDirection: 'column', overflow: 'hidden' }}>
        <Box sx={{ display: 'flex', justifyContent: 'flex-end', px: { xs: 2, md: 4 }, pt: 1 }}>
          <ViewControls current="operator" />
        </Box>
        <Box sx={{ flex: 1, minHeight: 0, overflow: 'hidden', display: 'flex', flexDirection: 'column', px: { xs: 2, md: 4 }, pt: 1, pb: { xs: 2, md: 4 } }}>
          <Routes>
            <Route path="monitors" element={<MonitorsView readOnly />} />
            <Route path="investigations" element={<MonitorsView readOnly kind="investigation" />} />
            <Route
              path="map"
              element={(
                <Box sx={{ height: '100%', minHeight: 0, display: 'flex', flexDirection: 'column' }}>
                  <OperatorWorkplace />
                </Box>
              )}
            />
            {/* The Control page became the workplace's own tab; the route stays as the deep link
                every existing bookmark and check uses. The tab acts on the selected object, which
                the workplace's own first-root fallback opens on arrival. */}
            <Route
              path="control"
              element={<Navigate to="/operator/map?tab=control" replace />}
            />
            <Route
              path="events"
              element={(
                <Box sx={{ height: '100%', overflow: 'auto' }}>
                  <EventsJournal />
                </Box>
              )}
            />
            <Route
              path="gaps"
              element={(
                <Box sx={{ height: '100%', overflow: 'auto' }}>
                  <ArchiveGapsTab />
                </Box>
              )}
            />
            <Route
              path="object-findings"
              element={(
                <Box sx={{ height: '100%', minHeight: 0, overflow: 'hidden' }}>
                  <ForensicSearchTab />
                </Box>
              )}
            />
            <Route path="forensic" element={<Navigate to="/operator/object-findings" replace />} />
            <Route path="*" element={<Navigate to="/operator/monitors" replace />} />
          </Routes>
        </Box>
      </Box>

      <Box
        component="nav"
        aria-label={t('operator.nav.title')}
        sx={{
          order: -1,
          width: navCollapsed ? 36 : 300,
          flexShrink: 0,
          borderRight: 1,
          borderColor: 'divider',
          display: 'flex',
          flexDirection: 'column',
          minHeight: 0,
          transition: 'width 120ms ease',
        }}
      >
        <Box sx={{ display: 'flex', justifyContent: navCollapsed ? 'center' : 'flex-end', pt: 0.5, pr: 0.5 }}>
          <Tooltip title={t(navCollapsed ? 'operator.nav.expand' : 'operator.nav.collapse')}>
            <IconButton
              size="small"
              aria-label={t(navCollapsed ? 'operator.nav.expand' : 'operator.nav.collapse')}
              onClick={() => setNavCollapsed(!navCollapsed)}
            >
              {navCollapsed
                ? <ChevronRightIcon fontSize="small" />
                : <ChevronLeftIcon fontSize="small" />}
            </IconButton>
          </Tooltip>
        </Box>

        {/* Folded, the panel hides its content instead of dropping it: the search text, the open
            tree rows and the scroll positions are the operator's working state, not the panel's. */}
        <Box
          sx={{
            display: navCollapsed ? 'none' : 'flex',
            flexDirection: 'column',
            flex: '1 1 auto',
            minHeight: 0,
            overflow: 'hidden',
          }}
        >
          <Box
            sx={{
              display: 'flex',
              flexDirection: 'column',
              flex: navGrows ? '1 1 auto' : '0 1 auto',
              maxHeight: navGrows ? undefined : '45%',
              minHeight: 0,
              overflow: 'hidden',
            }}
          >
            <GroupedNav
              groups={groups}
              selectedKey={selectedKey}
              onSelect={openLeaf}
              onBranchTarget={(branch) => {
                if (branch.target) navigate(branch.target)
              }}
            />
          </Box>

          {treeOnScreen ? <ObjectTreeControl /> : null}

          <Stack alignItems="center" sx={{ pb: 1, pt: 1, flexShrink: 0 }}>
            <LogToggleButton />
            <SimulationFab />
          </Stack>
        </Box>
      </Box>
    </Box>
  )
}
