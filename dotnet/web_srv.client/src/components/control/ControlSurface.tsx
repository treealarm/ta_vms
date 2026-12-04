import { useState, type ReactNode } from 'react'
import {
  Alert, Box, Button, CircularProgress, Stack, ToggleButton, ToggleButtonGroup, Typography,
} from '@mui/material'
import { useTranslation } from 'react-i18next'
import { useControlObjects } from '../../hooks/useControlObjects'
import ControlObjectsList from './ControlObjectsList'
import ObjectControl from './ObjectControl'

/**
 * The control list and the pane beside it, for one area. The full Control page and the workplace's
 * Control tab are the same surface with different areas; the page adds its space picker and the
 * tab adds the scope switch and the selected object's own guard, which is why both are slots here
 * rather than features of this component.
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
  const [kind, setKind] = useState('')
  const [selectedId, setSelectedId] = useState<string | null>(null)
  const { rows, loading, error, hasMore, more, reload } = useControlObjects({ spaceId, kind })

  // The selected row survives a reload; a filtered-out one falls back to the first row, so the
  // pane is never empty while the list is not.
  const selected = rows.find((row) => row.objectId === selectedId) ?? rows[0] ?? null

  return (
    <>
      <Stack direction="row" spacing={1.5} alignItems="center" flexWrap="wrap">
        <ToggleButtonGroup
          size="small"
          exclusive
          value={kind}
          onChange={(_, value: string | null) => {
            if (value === null) return
            setKind(value)
            setSelectedId(null)
          }}
        >
          <ToggleButton value="">{t('control.kindAll')}</ToggleButton>
          <ToggleButton value="camera">{t('control.kindCamera')}</ToggleButton>
          <ToggleButton value="digital_input">{t('control.kindSensor')}</ToggleButton>
          <ToggleButton value="relay">{t('control.kindRelay')}</ToggleButton>
        </ToggleButtonGroup>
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
