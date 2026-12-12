import { useEffect, useMemo, useState } from 'react'
import { Box, CircularProgress, Stack, Typography } from '@mui/material'
import { useTranslation } from 'react-i18next'
import type { ControlObjectDto } from '../../../dto/dtos'
import { getControlObject } from '../../../api/controlApi'
import ObjectControl from '../../control/ObjectControl'
import NodeGuard from '../../control/NodeGuard'
import { useOperatorContext } from '../operatorState'
import { parentFilter } from '../groupControl'
import GroupControlSection from './GroupControlSection'

/**
 * The Control tab: the handles of the selected object, and — when the selection is a parent — the
 * groups under it. The tree is the single source of the selection: the individual surface is the
 * object's own row (a camera's, a sensor's or a relay's) or a container's guard, and the group
 * section below takes every descendant by type. A leaf has no group; a card is a slice of the
 * parent, not a second list of what to act on.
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

  // Stable for a selection: the cards remount only when the parent really changes.
  const row = resolved?.nodeId === nodeId ? resolved.row : null
  const parent = useMemo(
    () => parentFilter({ nodeId, row, capabilities, marker }),
    [nodeId, row, capabilities, marker],
  )

  if (!nodeId) return null

  // A container is not a device row; its own arming is the handle.
  const guardable = !row && capabilities?.armable === true
  const loading = nodeStatus === 'loading' || resolved?.nodeId !== nodeId

  const reload = () => setNonce((count) => count + 1)

  return (
    <Box sx={{ flex: 1, minHeight: 0, overflowY: 'auto', p: 2, maxWidth: 560 }}>
      <Stack spacing={2}>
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

        {parent ? (
          // The heading, the open cards and their reports belong to one parent.
          <GroupControlSection
            key={parent.scope === 'space' ? parent.spaceId : parent.deviceId}
            parent={parent}
          />
        ) : null}
      </Stack>
    </Box>
  )
}
