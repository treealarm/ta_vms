import { Box, Typography } from '@mui/material'
import { useTranslation } from 'react-i18next'
import ObjectOverview from '../../objects/ObjectOverview'
import { useOperatorContext } from '../operatorState'

/** The Overview tab: the node's summary, with the full lists one tab away. */
export default function OverviewTab() {
  const { t } = useTranslation()
  const { nodeId, selectNode, selectCamera, setTab } = useOperatorContext()

  if (!nodeId) {
    return (
      <Box sx={{ p: 3 }}>
        <Typography variant="body2" color="text.secondary">{t('operator.noSelection')}</Typography>
      </Box>
    )
  }

  return (
    <ObjectOverview
      key={nodeId}
      nodeId={nodeId}
      onSelect={(id) => selectNode(id)}
      onSelectCamera={(cameraId) => void selectCamera(cameraId)}
      onOpenAlarms={() => setTab('alarms')}
      onOpenStates={() => setTab('states')}
    />
  )
}
