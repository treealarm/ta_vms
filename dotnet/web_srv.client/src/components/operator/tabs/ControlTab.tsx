import { useEffect, useState } from 'react'
import { Box, CircularProgress, Stack, Typography } from '@mui/material'
import { useTranslation } from 'react-i18next'
import type { ControlObjectDto } from '../../../dto/dtos'
import { getControlObject } from '../../../api/controlApi'
import ObjectControl from '../../control/ObjectControl'
import NodeGuard from '../../control/NodeGuard'
import { useOperatorContext } from '../operatorState'

/**
 * The Control tab: the handles of the selected object and nothing else. The tree is the single
 * source of the selection, so this is one object's surface — a camera's, a sensor's or a relay's
 * row from the control list, or a space's own guard. An object with no handles says so instead of
 * offering a list; selecting what to act on is the tree's job, and acting on several is a group
 * selection problem (docs/future_plans/35-operator-group-control.md), not a list of its own.
 */
export default function ControlTab() {
  const { t } = useTranslation()
  const { nodeId, marker, nodeStatus, capabilities } = useOperatorContext()
  // The row of this node, keyed so a stale answer of the previous selection is never shown.
  const [resolved, setResolved] = useState<{ nodeId: string; row: ControlObjectDto | null } | null>(null)
  const [nonce, setNonce] = useState(0)

  useEffect(() => {
    if (!nodeId) return

    let cancelled = false
    void getControlObject(nodeId)
      .then((row) => { if (!cancelled) setResolved({ nodeId, row }) })
      .catch(() => { if (!cancelled) setResolved({ nodeId, row: null }) })
    return () => { cancelled = true }
  }, [nodeId, nonce])

  if (!nodeId) return null

  const row = resolved?.nodeId === nodeId ? resolved.row : null
  // A container is not a device row; its own arming is the handle.
  const guardable = !row && capabilities?.armable === true
  const loading = nodeStatus === 'loading' || resolved?.nodeId !== nodeId

  const reload = () => setNonce((count) => count + 1)

  return (
    <Box sx={{ flex: 1, minHeight: 0, overflowY: 'auto', p: 2, maxWidth: 560 }}>
      {loading && !row && !guardable ? (
        <Stack alignItems="center" py={3}><CircularProgress size={22} /></Stack>
      ) : row ? (
        <ObjectControl row={row} heading onChanged={reload} />
      ) : guardable ? (
        <Stack spacing={1}>
          <Typography variant="subtitle1" fontWeight={600}>{marker?.name ?? nodeId}</Typography>
          <Typography variant="caption" color="text.secondary">{t('control.spaceGuardHint')}</Typography>
          <NodeGuard objectId={nodeId} onChanged={reload} />
        </Stack>
      ) : nodeStatus === 'missing' ? (
        <Typography variant="body2" color="text.secondary">{t('operator.details.missing')}</Typography>
      ) : (
        <Typography variant="body2" color="text.secondary">{t('operator.control.none')}</Typography>
      )}
    </Box>
  )
}
