import { useEffect, useMemo, useState } from 'react'
import { Box, MenuItem, Stack, TextField, Typography } from '@mui/material'
import { useTranslation } from 'react-i18next'

import { useAppDispatch, useAppSelector } from '../../store'
import { loadSpaces } from '../../store/spatialSlice'
import { treeOf } from '../maps/spatialUtils'
import ControlSurface from './ControlSurface'
import NodeGuard from './NodeGuard'

const STORAGE_KEY = 'control.space'
// The select needs a value that is not the empty string: MUI renders '' as nothing at all.
const ALL_SPACES = 'all'

/**
 * Operator → Control: the whole control surface, with a space picker. The list itself, its paging
 * and its actions are the shared `ControlSurface`; this page only decides the area and keeps the
 * operator's last choice.
 */
export default function ControlPanel() {
  const { t } = useTranslation()
  const dispatch = useAppDispatch()
  const spaces = useAppSelector((s) => s.spatial.spaces)
  const spatialLoaded = useAppSelector((s) => s.spatial.loaded)

  const tree = useMemo(() => treeOf(spaces), [spaces])
  const [spaceId, setSpaceId] = useState<string>(
    () => localStorage.getItem(STORAGE_KEY) || ALL_SPACES,
  )
  const effectiveSpaceId = spaces.some((s) => s.id === spaceId) ? spaceId : ''

  useEffect(() => {
    if (!spatialLoaded) void dispatch(loadSpaces())
  }, [dispatch, spatialLoaded])

  return (
    <Stack spacing={1.5} sx={{ height: '100%', minHeight: 0 }}>
      <Stack direction="row" spacing={1.5} alignItems="center" flexWrap="wrap">
        <TextField
          select
          size="small"
          label={t('control.space')}
          value={spaceId === ALL_SPACES || effectiveSpaceId ? spaceId : ALL_SPACES}
          onChange={(e) => {
            setSpaceId(e.target.value)
            localStorage.setItem(STORAGE_KEY, e.target.value)
          }}
          sx={{ minWidth: 260 }}
        >
          <MenuItem value={ALL_SPACES}>{t('control.allSpaces')}</MenuItem>
          {tree.map(({ space, depth }) => (
            <MenuItem key={space.id ?? space.name} value={space.id ?? ''}>
              {`${'  '.repeat(depth)}${space.name}`}
            </MenuItem>
          ))}
        </TextField>
      </Stack>

      <Box sx={{ flex: 1, minHeight: 0, display: 'flex', flexDirection: 'column' }}>
        <ControlSurface
          spaceId={effectiveSpaceId || undefined}
          guard={effectiveSpaceId ? (reload) => (
            <>
              <Typography variant="subtitle1" fontWeight={600}>
                {spaces.find((s) => s.id === effectiveSpaceId)?.name ?? t('control.space')}
              </Typography>
              <Typography variant="caption" color="text.secondary">
                {t('control.spaceGuardHint')}
              </Typography>
              <NodeGuard objectId={effectiveSpaceId} onChanged={reload} />
            </>
          ) : undefined}
        />
      </Box>
    </Stack>
  )
}
