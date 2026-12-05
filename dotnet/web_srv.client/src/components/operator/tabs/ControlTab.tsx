import { Box, Typography } from '@mui/material'
import { useTranslation } from 'react-i18next'
import { useAppSelector } from '../../../store'
import ControlSurface from '../../control/ControlSurface'
import NodeGuard from '../../control/NodeGuard'
import OperatorAreaHeader from '../OperatorAreaHeader'
import { useOperatorContext } from '../operatorState'

/**
 * The Control tab: the equipment of an area — the selected container and everything under it, or
 * every object the caller may see when nothing is selected or the whole system is asked for. It
 * is a list, not a per-device pane — a camera's own switch lives on its card, a part's on its
 * Overview — so no camera and no part gets this tab. The container's own guard heads the list
 * because it reaches every row below it, and nothing in the list stands in for it.
 */
export default function ControlTab() {
  const { t } = useTranslation()
  const { nodeId, marker, capabilities, scope } = useOperatorContext()
  const spaces = useAppSelector((s) => s.spatial.spaces)

  // Nothing selected is the whole system, not an empty list: the tab is a view of an area, and
  // no area is the largest one — the same rule the alarm queue follows.
  const contextId = nodeId && scope !== 'all' ? nodeId : null
  const objectName = marker?.name
    || spaces.find((space) => space.id === contextId)?.name
    || contextId
    || ''

  return (
    <Box sx={{ flex: 1, minHeight: 0, display: 'flex', flexDirection: 'column', p: 1.5 }}>
      <OperatorAreaHeader tab={t('operator.tab.control')} wholeSystem={!contextId} />

      <ControlSurface
        spaceId={contextId ?? undefined}
        emptyHint={contextId ? t('operator.control.empty') : t('control.empty')}
        guard={contextId && capabilities?.armable ? (reload) => (
          <>
            <Typography variant="subtitle1" fontWeight={600}>{objectName}</Typography>
            <Typography variant="caption" color="text.secondary">
              {t('control.spaceGuardHint')}
            </Typography>
            <NodeGuard objectId={contextId} onChanged={reload} />
          </>
        ) : undefined}
      />
    </Box>
  )
}
