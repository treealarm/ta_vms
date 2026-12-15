import { useEffect, useMemo } from 'react'
import {
  Alert, Box, Button, Chip, CircularProgress, Stack, Table, TableBody, TableCell, TableHead,
  TableRow, Typography,
} from '@mui/material'
import { useTranslation } from 'react-i18next'
import { useAppDispatch, useAppSelector } from '../../../store'
import {
  loadContextStates,
  nextContextStatesGeneration,
} from '../../../store/contextStatesSlice'
import { loadStateDescriptions } from '../../../store/statesSlice'
import { ALARM_COLOR, ALARM_STATE, FAULT_COLOR } from '../../../map/nodeStyle'
import { useOperatorContext } from '../operatorState'
import { checkedRow, mergeStateRows, type CheckedStateRow } from '../stateRows'
import type { MapContextStateRow, MapStateDescription } from '../../../dto/mapDtos'

/** The key one table is kept under: the selected node. */
const statesKey = (nodeId: string | null) => nodeId ?? ''

/**
 * The States tab: one table of the selected object's area and the nodes ticked in the tree. The
 * area is the server's keyset page — descendants and the device families of the cameras standing
 * in it, with the caller's rights applied before the page is cut — while a ticked node is a live
 * row read from the same stores the canvas paints from, so it needs no request and stays current.
 */
export default function StatesTab() {
  const { t } = useTranslation()
  const dispatch = useAppDispatch()
  const { nodeId, checkedIds, selectNode } = useOperatorContext()
  const markers = useAppSelector((s) => s.objects.markers)
  const liveStates = useAppSelector((s) => s.states.states)
  const liveAlarms = useAppSelector((s) => s.states.alarms)
  const descriptions = useAppSelector((s) => s.states.descriptions)
  const descriptionsLoaded = useAppSelector((s) => s.states.descriptionsLoaded)

  const key = statesKey(nodeId)
  const page = useAppSelector((s) => s.contextStates.pages[key])

  useEffect(() => {
    if (!descriptionsLoaded) void dispatch(loadStateDescriptions())
  }, [descriptionsLoaded, dispatch])

  useEffect(() => {
    if (!nodeId) return

    dispatch(loadContextStates({
      key,
      objectId: nodeId,
      includeDescendants: true,
      includeDevices: true,
      generation: nextContextStatesGeneration(key),
    }))
  }, [dispatch, key, nodeId])

  // A ticked node the store has not seen is still counted by the tree, not shown: there is no row
  // to draw without a marker.
  const checked = useMemo(() => {
    const list: CheckedStateRow[] = []
    for (const id of checkedIds) {
      const marker = markers[id]
      if (marker) list.push(checkedRow(marker, liveStates[id], liveAlarms[id]))
    }
    return list
  }, [checkedIds, markers, liveStates, liveAlarms])

  const rows = mergeStateRows(checked, page?.items ?? [])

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

  const loading = !!page && !page.loaded && page.loading

  return (
    <Box sx={{ flex: 1, minHeight: 0, display: 'flex', flexDirection: 'column', p: 1.5 }}>
      {page?.error ? <Alert severity="error" sx={{ mb: 1 }}>{page.error}</Alert> : null}

      <Box sx={{ flex: 1, minHeight: 0, overflowY: 'auto' }}>
        {rows.length === 0 ? (
          loading ? (
            <Stack alignItems="center" py={3}><CircularProgress size={22} /></Stack>
          ) : (
            <Typography variant="body2" color="text.secondary" sx={{ p: 2 }}>
              {nodeId ? t('operator.states.empty') : t('operator.noSelection')}
            </Typography>
          )
        ) : (
          <Table size="small" stickyHeader>
            <TableHead>
              <TableRow>
                <TableCell>{t('maps.states.name')}</TableCell>
                <TableCell>{t('maps.states.states')}</TableCell>
              </TableRow>
            </TableHead>
            <TableBody>
              {rows.map((row, index) => (
                <StateRow
                  key={row.id ?? index}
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
        )}
      </Box>

      <Stack direction="row" alignItems="center" spacing={1} sx={{ pt: 1 }}>
        {page?.hasMore ? (
          <Button size="small" disabled={page.loading} onClick={more}>
            {t('maps.tree.more')}
          </Button>
        ) : null}
        {page?.loading && rows.length > 0 ? <CircularProgress size={16} /> : null}
        <Box sx={{ flex: 1 }} />
        <Typography variant="caption" color="text.secondary">
          {t('operator.states.loaded', { count: rows.length })}
        </Typography>
      </Stack>
    </Box>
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
