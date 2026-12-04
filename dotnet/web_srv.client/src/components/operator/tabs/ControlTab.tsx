import { Box, Stack, ToggleButton, ToggleButtonGroup, Typography } from '@mui/material'
import { useTranslation } from 'react-i18next'
import { useAppSelector } from '../../../store'
import ControlSurface from '../../control/ControlSurface'
import NodeGuard from '../../control/NodeGuard'
import { useOperatorContext } from '../operatorState'

/**
 * The Control tab: the equipment of the selected container, or every object the caller may see.
 * It is a list, not a per-device pane — a camera's own switch lives on its card, a part's on its
 * Overview — so no camera and no part gets this tab. The container's own guard heads the list
 * because it reaches every row below it, and nothing in the list stands in for it.
 */
export default function ControlTab() {
  const { t } = useTranslation()
  const { nodeId, marker, capabilities, scope, setScope } = useOperatorContext()
  const spaces = useAppSelector((s) => s.spatial.spaces)

  if (!nodeId) {
    return (
      <Box sx={{ p: 3 }}>
        <Typography variant="body2" color="text.secondary">{t('operator.noSelection')}</Typography>
      </Box>
    )
  }

  const objectName = marker?.name
    || spaces.find((space) => space.id === nodeId)?.name
    || nodeId
  const armable = capabilities?.armable === true
  const contextMode = scope !== 'all'

  return (
    <Box sx={{ flex: 1, minHeight: 0, display: 'flex', flexDirection: 'column', p: 1.5 }}>
      <Stack direction="row" spacing={1.5} alignItems="center" sx={{ mb: 1 }}>
        <ToggleButtonGroup
          size="small"
          exclusive
          value={contextMode ? 'context' : 'all'}
          onChange={(_, value: 'context' | 'all' | null) => { if (value) setScope(value) }}
        >
          <ToggleButton value="context">{t('operator.control.context')}</ToggleButton>
          <ToggleButton value="all">{t('operator.control.all')}</ToggleButton>
        </ToggleButtonGroup>
        {contextMode ? (
          <Typography variant="caption" color="text.secondary">{objectName}</Typography>
        ) : null}
      </Stack>

      <ControlSurface
        spaceId={contextMode ? nodeId : undefined}
        emptyHint={contextMode ? t('operator.control.empty') : t('control.empty')}
        guard={contextMode && armable ? (reload) => (
          <>
            <Typography variant="subtitle1" fontWeight={600}>{objectName}</Typography>
            <Typography variant="caption" color="text.secondary">
              {t('control.spaceGuardHint')}
            </Typography>
            <NodeGuard objectId={nodeId} onChanged={reload} />
          </>
        ) : undefined}
      />
    </Box>
  )
}
