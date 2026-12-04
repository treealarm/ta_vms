import { useEffect, useState } from 'react'
import {
  Alert, Box, Button, Chip, CircularProgress, Stack, Table, TableBody, TableCell, TableHead,
  TableRow, ToggleButton, ToggleButtonGroup, Typography,
} from '@mui/material'
import { useTranslation } from 'react-i18next'
import { useAppDispatch, useAppSelector } from '../../../store'
import {
  loadContextStates,
  nextContextStatesGeneration,
} from '../../../store/contextStatesSlice'
import { loadStateDescriptions } from '../../../store/statesSlice'
import { ALARM_COLOR, ALARM_STATE, FAULT_COLOR } from '../../../map/nodeStyle'
import StatesTable from '../../events/StatesTable'
import { useOperatorContext } from '../operatorState'
import type { MapContextStateRow, MapStateDescription } from '../../../dto/mapDtos'

type Mode = 'context' | 'checked'

/** The key one table is kept under: the node and the table mode. */
const statesKey = (nodeId: string | null, mode: Mode) => `${nodeId ?? ''}|${mode}`

/**
 * The States tab. The context table is the server's keyset page: the selected node's area — its
 * descendants and the device families of the cameras standing in it — with the caller's rights
 * applied before the page is cut. The "checked" mode is the old tree-selection table, kept as a
 * second mode rather than a replacement: a group operation is a different question from the
 * context.
 */
export default function StatesTab() {
  const { t } = useTranslation()
  const dispatch = useAppDispatch()
  const context = useOperatorContext()
  const { nodeId, checkedIds, selectMarker, selectNode } = context
  const [mode, setMode] = useState<Mode>('context')

  const key = statesKey(nodeId, mode)
  const page = useAppSelector((s) => s.contextStates.pages[key])
  const descriptions = useAppSelector((s) => s.states.descriptions)
  const descriptionsLoaded = useAppSelector((s) => s.states.descriptionsLoaded)

  useEffect(() => {
    if (!descriptionsLoaded) void dispatch(loadStateDescriptions())
  }, [descriptionsLoaded, dispatch])

  useEffect(() => {
    if (mode !== 'context' || !nodeId) return

    dispatch(loadContextStates({
      key,
      objectId: nodeId,
      includeDescendants: true,
      includeDevices: true,
      generation: nextContextStatesGeneration(key),
    }))
  }, [dispatch, key, mode, nodeId])

  if (mode === 'checked') {
    return (
      <Box sx={{ flex: 1, minHeight: 0, overflowY: 'auto', p: 1.5 }}>
        <ModeSwitch mode={mode} setMode={setMode} checked={checkedIds.size} />
        <StatesTable ids={checkedIds} selectedId={nodeId} onSelect={selectMarker} />
      </Box>
    )
  }

  if (!nodeId) {
    return (
      <Box sx={{ p: 3 }}>
        <Typography variant="body2" color="text.secondary">{t('operator.noSelection')}</Typography>
      </Box>
    )
  }

  const more = () => {
    if (!nodeId) return
    void dispatch(loadContextStates({
      key,
      objectId: nodeId,
      includeDescendants: true,
      includeDevices: true,
      more: true,
      generation: nextContextStatesGeneration(key),
    }))
  }

  return (
    <Box sx={{ flex: 1, minHeight: 0, display: 'flex', flexDirection: 'column', p: 1.5 }}>
      <ModeSwitch mode={mode} setMode={setMode} checked={checkedIds.size} />
      {page?.error ? <Alert severity="error" sx={{ mb: 1 }}>{page.error}</Alert> : null}

      <Box sx={{ flex: 1, minHeight: 0, overflowY: 'auto' }}>
        {!page?.loaded && page?.loading ? (
          <Stack alignItems="center" py={3}><CircularProgress size={22} /></Stack>
        ) : page?.items.length ? (
          <Table size="small" stickyHeader>
            <TableHead>
              <TableRow>
                <TableCell>{t('maps.states.name')}</TableCell>
                <TableCell>{t('maps.states.states')}</TableCell>
              </TableRow>
            </TableHead>
            <TableBody>
              {page.items.map((row) => (
                <StateRow
                  key={row.id}
                  row={row}
                  selected={row.id === nodeId}
                  descriptions={descriptions}
                  onSelect={() => {
                    if (row.id) selectNode(row.id)
                  }}
                />
              ))}
            </TableBody>
          </Table>
        ) : (
          <Typography variant="body2" color="text.secondary" sx={{ p: 2 }}>
            {t('operator.states.empty')}
          </Typography>
        )}
      </Box>

      <Stack direction="row" alignItems="center" spacing={1} sx={{ pt: 1 }}>
        {page?.hasMore ? (
          <Button size="small" disabled={page.loading} onClick={more}>
            {t('maps.tree.more')}
          </Button>
        ) : null}
        {page?.loading && page.items.length > 0 ? <CircularProgress size={16} /> : null}
        <Box sx={{ flex: 1 }} />
        <Typography variant="caption" color="text.secondary">
          {t('operator.states.loaded', { count: page?.items.length ?? 0 })}
        </Typography>
      </Stack>
    </Box>
  )
}

function ModeSwitch({ mode, setMode, checked }: {
  mode: Mode
  setMode: (mode: Mode) => void
  checked: number
}) {
  const { t } = useTranslation()
  return (
    <ToggleButtonGroup
      size="small"
      exclusive
      value={mode}
      onChange={(_, value: Mode | null) => { if (value) setMode(value) }}
      sx={{ mb: 1 }}
    >
      <ToggleButton value="context">{t('operator.states.context')}</ToggleButton>
      <ToggleButton value="checked">
        {t('operator.states.checked', { count: checked })}
      </ToggleButton>
    </ToggleButtonGroup>
  )
}

function StateRow({ row, selected, descriptions, onSelect }: {
  row: MapContextStateRow
  selected: boolean
  descriptions: Record<string, MapStateDescription>
  onSelect: () => void
}) {
  const { t } = useTranslation()
  // The table's own ALARM state is shown as the alarm chip, not as a second state chip.
  const names = (row.states ?? []).filter((name) => !(row.alarm && name === ALARM_STATE))
  const alarming = !!row.alarm || (row.childrenAlarms ?? 0) > 0

  return (
    <TableRow
      hover
      selected={selected}
      onClick={onSelect}
      sx={{ cursor: 'pointer', bgcolor: alarming ? `${ALARM_COLOR}22` : undefined }}
    >
      <TableCell sx={{ py: 0.5 }}>
        <Typography variant="body2" noWrap>{row.name || row.id}</Typography>
        <Typography variant="caption" color="text.secondary">
          {t(`maps.node.kind.${row.nodeKind ?? 'object'}`)}
        </Typography>
      </TableCell>
      <TableCell sx={{ py: 0.5 }}>
        <Stack direction="row" spacing={0.5} flexWrap="wrap" useFlexGap>
          {row.alarm ? (
            <Chip size="small" label={t('maps.node.alarm')} sx={{ bgcolor: ALARM_COLOR, color: '#fff' }} />
          ) : null}
          {row.present === false ? (
            <Chip size="small" label={t('maps.node.fault')} sx={{ bgcolor: FAULT_COLOR, color: '#000' }} />
          ) : null}
          {(row.childrenAlarms ?? 0) > 0 ? (
            <Chip size="small" variant="outlined" color="error"
              label={t('maps.node.childAlarms', { count: row.childrenAlarms })} />
          ) : null}
          {names.map((name) => {
            const description = descriptions[name]
            return (
              <Chip
                key={name}
                size="small"
                variant="outlined"
                label={description?.stateDescr || name}
                sx={{ borderColor: description?.stateColor }}
              />
            )
          })}
          {!row.alarm && !(row.childrenAlarms ?? 0) && row.present !== false && names.length === 0 ? (
            <Typography variant="caption" color="text.secondary">—</Typography>
          ) : null}
        </Stack>
      </TableCell>
    </TableRow>
  )
}
