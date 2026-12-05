import { useEffect } from 'react'
import { Box, Typography } from '@mui/material'
import { useTranslation } from 'react-i18next'
import { useAppDispatch, useAppSelector } from '../../store'
import { loadAlarms } from '../../store/alarmsSlice'
import { loadSpaces } from '../../store/spatialSlice'
import { useAlarmFeed } from '../../hooks/useAlarmFeed'
import AlarmsTab from './tabs/AlarmsTab'
import MapTab from './tabs/MapTab'
import OverviewTab from './tabs/OverviewTab'
import StatesTab from './tabs/StatesTab'
import ControlTab from './tabs/ControlTab'
import { useOperatorContext } from './operatorState'
import { MapViewProvider } from './MapViewProvider'
import OperatorDetailsPanel from './OperatorDetailsPanel'

/** The global alarm entity changes when an operator acts or a condition moves. */
const ALARM_POLL_MS = 15000

/**
 * Operator → Objects: the workplace. The navigation picks the way of working — the selected
 * object's tabs are navigation leaves now — the object tree picks the object, and the right panel
 * carries that object's identity and actions from every tab. The centre belongs to the tab.
 */
export default function OperatorWorkplace() {
  return (
    <MapViewProvider>
      <WorkplaceBody />
    </MapViewProvider>
  )
}

function WorkplaceBody() {
  const { t } = useTranslation()
  const dispatch = useAppDispatch()
  const { nodeId, tab } = useOperatorContext()
  const spatialLoaded = useAppSelector((s) => s.spatial.loaded)

  useAlarmFeed()

  useEffect(() => {
    if (!spatialLoaded) void dispatch(loadSpaces())
  }, [dispatch, spatialLoaded])

  // The Overview summary, the map's rings and the "All alarms" queue read the same entity; one
  // poll keeps all of them fresh whichever tab is open.
  useEffect(() => {
    void dispatch(loadAlarms({}))
    const timer = window.setInterval(() => void dispatch(loadAlarms({})), ALARM_POLL_MS)
    return () => window.clearInterval(timer)
  }, [dispatch])

  return (
    <Box
      sx={{
        height: '100%',
        minHeight: 0,
        display: 'flex',
        border: 1,
        borderColor: 'divider',
        borderRadius: 1,
        overflow: 'hidden',
      }}
    >
      <Box sx={{ flex: 1, minWidth: 0, minHeight: 0, display: 'flex', flexDirection: 'column' }}>
        {/* The map is a view of a space, the alarm queue and the control list of an area — with
            nothing selected, the whole system's. None of them needs an object: clearing the
            selection (an empty click on the canvas, the tree's own toggle) closes the details
            panel but must not tear a view down. The other tabs need their object and say so when
            it is gone. */}
        {tab === 'map' ? (
          <MapTab />
        ) : tab === 'alarms' ? (
          <AlarmsTab />
        ) : tab === 'control' ? (
          <ControlTab />
        ) : !nodeId ? (
          <Box sx={{ p: 3 }}>
            <Typography variant="body2" color="text.secondary">{t('operator.noSelection')}</Typography>
          </Box>
        ) : tab === 'states' ? (
          <StatesTab />
        ) : (
          <OverviewTab />
        )}
      </Box>

      <OperatorDetailsPanel />
    </Box>
  )
}
