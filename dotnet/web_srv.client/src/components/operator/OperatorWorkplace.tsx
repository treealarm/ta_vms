import { useEffect } from 'react'
import { useSearchParams } from 'react-router-dom'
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
import { parseOperatorRoute } from './operatorRoute'
import { useOperatorContext } from './operatorState'
import { OperatorStateProvider } from './OperatorStateProvider'
import { MapViewProvider } from './MapViewProvider'
import ObjectTreePane from './ObjectTreePane'
import OperatorNodeHeader from './OperatorNodeHeader'
import OperatorTabs from './OperatorTabs'

/** The global alarm entity changes when an operator acts or a condition moves. */
const ALARM_POLL_MS = 15000

/**
 * Operator → Objects: the workplace. The navigation picks it, the permanent tree picks the object,
 * the horizontal tabs pick how to work with it and the Overview tab carries the details. The map,
 * the states and the alarms are no longer columns of one screen.
 */
export default function OperatorWorkplace() {
  const [searchParams] = useSearchParams()
  const initial = parseOperatorRoute(searchParams)

  return (
    <OperatorStateProvider initial={initial}>
      <MapViewProvider>
        <WorkplaceBody />
      </MapViewProvider>
    </OperatorStateProvider>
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
    <Box sx={{ height: '100%', minHeight: 0, display: 'flex', flexDirection: 'column' }}>
      {nodeId ? (
        <>
          <OperatorNodeHeader />
          <OperatorTabs />
        </>
      ) : null}

      <Box sx={{
        flex: 1, minHeight: 0, display: 'flex',
        border: 1, borderColor: 'divider', borderRadius: 1, overflow: 'hidden', mt: 1,
      }}>
        <ObjectTreePane />
        <Box sx={{ flex: 1, minWidth: 0, minHeight: 0, display: 'flex', flexDirection: 'column' }}>
          {!nodeId ? (
            <Box sx={{ p: 3 }}>
              <Typography variant="body2" color="text.secondary">{t('operator.noSelection')}</Typography>
            </Box>
          ) : tab === 'map' ? (
            <MapTab />
          ) : tab === 'states' ? (
            <StatesTab />
          ) : tab === 'alarms' ? (
            <AlarmsTab />
          ) : tab === 'control' ? (
            <ControlTab />
          ) : (
            <OverviewTab />
          )}
        </Box>
      </Box>
    </Box>
  )
}
