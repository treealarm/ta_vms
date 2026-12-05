import { useState, type ReactNode } from 'react'
import {
  Alert, Box, Button, Chip, CircularProgress, Stack, Typography,
} from '@mui/material'
import { useTranslation } from 'react-i18next'
import { useControlObjects } from '../../hooks/useControlObjects'
import ControlObjectsList from './ControlObjectsList'
import ObjectControl from './ObjectControl'

/** The kinds the list can be cut down to; none chosen means every kind. */
const KIND_FILTERS = ['camera', 'digital_input', 'relay'] as const

const KIND_LABEL: Record<(typeof KIND_FILTERS)[number], string> = {
  camera: 'control.kindCamera',
  digital_input: 'control.kindSensor',
  relay: 'control.kindRelay',
}

/**
 * The control list and the pane beside it, for one area. The full Control page and the workplace's
 * Control tab are the same surface with different areas; the page adds its space picker and the
 * tab adds the area's header and the selected container's own guard, which is why both are slots
 * here rather than features of this component. The kind chips belong to the list itself: they
 * only decide which rows it holds, and any combination of kinds may be shown at once.
 */
export default function ControlSurface({
  spaceId, guard, emptyHint,
}: {
  /** A space's subtree; undefined asks for every object the caller may see. */
  spaceId?: string
  /** The selected container's own guard, above the rows it reaches; it re-reads the list after an action. */
  guard?: (reload: () => void) => ReactNode
  emptyHint?: string
}) {
  const { t } = useTranslation()
  const [kinds, setKinds] = useState<readonly string[]>([])
  const [selectedId, setSelectedId] = useState<string | null>(null)
  const { rows, loading, error, hasMore, more, reload } = useControlObjects({ spaceId, kinds })

  const chooseKinds = (next: readonly string[]) => {
    setKinds(next)
    // The row the pane showed may not be in the new list; the pane falls back to its first row.
    setSelectedId(null)
  }

  const toggleKind = (kind: string) => {
    chooseKinds(kinds.includes(kind)
      ? kinds.filter((candidate) => candidate !== kind)
      : [...kinds, kind])
  }

  // The selected row survives a reload; a filtered-out one falls back to the first row, so the
  // pane is never empty while the list is not.
  const selected = rows.find((row) => row.objectId === selectedId) ?? rows[0] ?? null

  return (
    <>
      <Stack direction="row" spacing={0.75} alignItems="center" flexWrap="wrap">
        <Chip
          size="small"
          label={t('control.kindAll')}
          color={kinds.length === 0 ? 'primary' : 'default'}
          variant={kinds.length === 0 ? 'filled' : 'outlined'}
          onClick={() => chooseKinds([])}
        />
        {KIND_FILTERS.map((kind) => {
          const on = kinds.includes(kind)
          return (
            <Chip
              key={kind}
              size="small"
              label={t(KIND_LABEL[kind])}
              color={on ? 'primary' : 'default'}
              variant={on ? 'filled' : 'outlined'}
              onClick={() => toggleKind(kind)}
            />
          )
        })}
        <Typography variant="caption" color="text.secondary">{t('control.spaceHint')}</Typography>
      </Stack>

      {error ? <Alert severity="error" sx={{ mt: 1 }}>{error}</Alert> : null}

      <Box sx={{ flex: 1, minHeight: 0, display: 'flex', mt: 1 }}>
        <Box
          sx={{
            width: 380, flexShrink: 0, minHeight: 0, display: 'flex', flexDirection: 'column',
            borderRight: 1, borderColor: 'divider',
          }}
        >
          <Box sx={{ flex: 1, minHeight: 0, overflowY: 'auto' }}>
            <ControlObjectsList rows={rows} selectedId={selected?.objectId ?? null} onSelect={(row) => setSelectedId(row.objectId)} />

            {!loading && rows.length === 0 ? (
              <Typography variant="body2" color="text.secondary" sx={{ p: 2 }}>
                {emptyHint ?? t('control.empty')}
              </Typography>
            ) : null}
            {loading && rows.length === 0 ? (
              <Stack alignItems="center" py={3}><CircularProgress size={22} /></Stack>
            ) : null}
          </Box>

          <Stack direction="row" alignItems="center" spacing={1} sx={{ px: 1, py: 0.75, borderTop: 1, borderColor: 'divider' }}>
            {hasMore ? (
              <Button size="small" onClick={() => void more()} disabled={loading}>
                {t('control.more')}
              </Button>
            ) : null}
            {loading && rows.length > 0 ? <CircularProgress size={16} /> : null}
            <Box sx={{ flex: 1 }} />
            <Typography variant="caption" color="text.secondary">
              {t('control.loaded', { count: rows.length })}
            </Typography>
          </Stack>
        </Box>

        <Box sx={{ flex: 1, minWidth: 0, overflowY: 'auto', p: 2 }}>
          {guard ? (
            <Stack spacing={1} sx={{ pb: 2, mb: 2, borderBottom: 1, borderColor: 'divider' }}>
              {guard(() => void reload())}
            </Stack>
          ) : null}
          {selected ? (
            <ObjectControl key={selected.objectId} row={selected} onChanged={() => void reload()} heading />
          ) : (
            <Typography variant="body2" color="text.secondary">
              {t('control.nothingSelected')}
            </Typography>
          )}
        </Box>
      </Box>
    </>
  )
}
