import { useMemo } from 'react'
import { Navigate, Route, Routes, useLocation, useNavigate } from 'react-router-dom'
import { Box, Stack } from '@mui/material'

import ViewControls from './ViewControls'
import GroupedNav from './GroupedNav'
import { operatorNavGroups, operatorSelectedKey } from './navGroups'
import { useAppSelector } from '../store'
import MonitorsView from './MonitorsView'
import EventsJournal from './events/EventsJournal'
import ArchiveGapsTab from './ArchiveGapsTab'
import SimulationFab from './SimulationFab'
import LogToggleButton from './LogToggleButton'
import ForensicSearchTab from './ForensicSearchTab'
import OperatorWorkplace from './operator/OperatorWorkplace'

export default function OperatorView() {
  const navigate = useNavigate()
  const location = useLocation()
  const current = location.pathname.split('/').pop() ?? ''
  const allMonitors = useAppSelector((state) => state.monitors.monitors)
  const walls = useMemo(() => allMonitors.filter((m) => m.kind === 'wall'), [allMonitors])
  const boards = useMemo(() => allMonitors.filter((m) => m.kind === 'investigation'), [allMonitors])
  const groups = useMemo(() => operatorNavGroups(walls, boards), [walls, boards])
  const requestedMonitorId = useMemo(
    () => new URLSearchParams(location.search).get('monitorId'),
    [location.search],
  )
  const selectedKey = useMemo(
    () => operatorSelectedKey(current, allMonitors, requestedMonitorId),
    [current, allMonitors, requestedMonitorId],
  )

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
            {/* The Control page became the workplace's "All objects" tab; the route stays as the
                deep link every existing bookmark and check uses. */}
            <Route
              path="control"
              element={<Navigate to="/operator/map?tab=control&scope=all" replace />}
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
        sx={{
          order: -1,
          borderRight: 1,
          borderColor: 'divider',
          display: 'flex',
          flexDirection: 'column',
          maxWidth: 240,
        }}
      >
        <GroupedNav
          groups={groups}
          selectedKey={selectedKey}
          onSelect={(item) => navigate(item.target)}
          onBranchTarget={(branch) => {
            if (branch.target) navigate(branch.target)
          }}
        />

        <Stack alignItems="center" sx={{ pb: 1, pt: 1 }}>
          <LogToggleButton />
          <SimulationFab />
        </Stack>
      </Box>
    </Box>
  )
}
