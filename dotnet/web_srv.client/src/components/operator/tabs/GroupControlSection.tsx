import { useCallback, useEffect, useState } from 'react'
import {
  Alert, Box, Button, Chip, Collapse, IconButton, Stack, Tooltip, Typography,
} from '@mui/material'
import ExpandMoreIcon from '@mui/icons-material/ExpandMore'
import RefreshIcon from '@mui/icons-material/Refresh'
import { useTranslation } from 'react-i18next'

import { errorText } from '../../../api/requestJson'
import type { ControlObjectCursorDto, ControlObjectDto } from '../../../dto/dtos'
import BypassUntilDialog from '../../control/BypassUntilDialog'
import {
  blockedReason,
  groupOperations,
  groupScope,
  groupSummary,
  operationTargets,
  rowStateCategory,
  summarizeGroupResults,
  type GroupCardType,
  type GroupOperation,
  type GroupParentFilter,
  type GroupResult,
  type RowStateCategory,
} from '../groupControl'
import { loadGroupPage } from '../groupPages'

/** How often the visible page is re-read: another operator may be acting on the same rows. */
const GROUP_POLL_MS = 5000

/** The order the summary reads in: guard first, then the relay's own two states, then silence. */
const STATE_ORDER: readonly RowStateCategory[] = [
  'guarded', 'unguarded', 'active', 'inactive', 'notReported',
]

/**
 * Group control lives under the selected parent: a container holds every descendant by card type,
 * a camera its own parts. A card is an explicit door — collapsed it only counts and summarises,
 * opened it lists the page's composition — and every action it offers is the intersection of what
 * its rows can be asked to do, not a table of object kinds.
 */
export default function GroupControlSection({ parent }: { parent: GroupParentFilter }) {
  const { t } = useTranslation()
  // A card's page, cursor and report belong to one parent: a new selection starts them fresh.
  const parentKey = parent.scope === 'space' ? parent.spaceId : parent.cameraId
  // A parent with nothing under it has no section at all, not an empty heading.
  const [visible, setVisible] = useState(false)
  const show = useCallback(() => setVisible(true), [])

  return (
    <Stack spacing={1.25}>
      {visible ? (
        <Box>
          <Typography variant="subtitle2" fontWeight={600}>{t('operator.group.heading')}</Typography>
          <Typography variant="caption" color="text.secondary">
            {t(parent.scope === 'camera'
              ? 'operator.group.subtitleParts'
              : 'operator.group.subtitle')}
          </Typography>
        </Box>
      ) : null}
      {parent.types.map((type) => (
        <GroupCard
          key={`${parentKey}:${type}`}
          parent={parent}
          type={type}
          onVisible={show}
        />
      ))}
    </Stack>
  )
}

function GroupCard({
  parent, type, onVisible,
}: { parent: GroupParentFilter; type: GroupCardType; onVisible: () => void }) {
  const { t } = useTranslation()
  const [rows, setRows] = useState<ControlObjectDto[] | null>(null)
  const [hasMore, setHasMore] = useState(false)
  const [next, setNext] = useState<ControlObjectCursorDto | null>(null)
  const [pageIndex, setPageIndex] = useState(0)
  const [cursor, setCursor] = useState<ControlObjectCursorDto | null>(null)
  const [loadError, setLoadError] = useState<string | null>(null)
  const [open, setOpen] = useState(false)
  const [nonce, setNonce] = useState(0)
  const [busy, setBusy] = useState(false)
  const [bypass, setBypass] = useState<GroupOperation | null>(null)
  const [result, setResult] = useState<GroupResult | null>(null)

  // One read of the visible page, then the same read on a timer: the poll never walks past the
  // page the operator is looking at, and a refresh or an action re-reads it at once.
  useEffect(() => {
    let cancelled = false

    const load = () => {
      void loadGroupPage(parent, type, cursor)
        .then((page) => {
          if (cancelled) return
          setRows(page.rows)
          setHasMore(page.hasMore)
          setNext(page.next)
          setLoadError(null)
          if (page.rows.length > 0) onVisible()
        })
        .catch((e) => { if (!cancelled) setLoadError(errorText(e)) })
    }

    load()
    const timer = window.setInterval(load, GROUP_POLL_MS)
    return () => {
      cancelled = true
      window.clearInterval(timer)
    }
  }, [parent, type, cursor, nonce, onVisible])

  if (rows === null) {
    if (!loadError) return null
    return <Alert severity="error" sx={{ fontSize: '0.8rem' }}>{t('operator.group.error')}</Alert>
  }
  if (rows.length === 0) return null

  const operations = groupOperations(rows)
  const summary = groupSummary(rows)
  const counts = STATE_ORDER
    .filter((category) => summary.counts[category] > 0)
    .map((category) => `${t(`operator.group.state.${category}`)} ${summary.counts[category]}`)
  const paginated = pageIndex > 0 || hasMore
  const scope = operations.length > 0
    ? groupScope(rows, operations[0], { paginated, hasMore })
    : null

  const run = async (operation: GroupOperation, until?: string | null) => {
    const targets = operationTargets(rows, operation)
    if (targets.writable.length === 0) return

    setBusy(true)
    setResult(null)
    try {
      // Every row is written on its own: one refusal does not cancel the others.
      const settled = await Promise.allSettled(
        targets.writable.map((row) => operation.write(row, until)))
      setResult(summarizeGroupResults(targets.writable, targets.refused, settled))
    } finally {
      setBusy(false)
      setNonce((count) => count + 1)
    }
  }

  const restart = () => {
    setResult(null)
    setRows(null)
    setPageIndex(0)
    setCursor(null)
  }

  const advance = () => {
    if (!next) return
    setResult(null)
    setRows(null)
    setPageIndex((index) => index + 1)
    setCursor(next)
  }

  return (
    <Box sx={{ border: 1, borderColor: 'divider', borderRadius: 1, px: 1, py: 0.75 }}>
      <Stack direction="row" alignItems="center" spacing={1}>
        <IconButton
          size="small"
          onClick={() => setOpen((value) => !value)}
          aria-label={t(`operator.group.type.${type}`)}
        >
          <ExpandMoreIcon
            fontSize="small"
            sx={{ transform: open ? 'rotate(180deg)' : 'none', transition: 'transform .15s' }}
          />
        </IconButton>
        <Box
          sx={{ flex: 1, minWidth: 0, cursor: 'pointer' }}
          onClick={() => setOpen((value) => !value)}
        >
          <Typography variant="body2" fontWeight={600}>
            {t(`operator.group.type.${type}`)}
          </Typography>
          <Typography variant="caption" color="text.secondary" noWrap component="div">
            {t('operator.group.shown', { count: rows.length })}
            {hasMore ? ` · ${t('operator.group.more')}` : ''}
            {counts.length > 0 ? ` · ${counts.join(' · ')}` : ''}
            {summary.unavailable > 0
              ? ` · ${t('operator.group.unavailable')}: ${summary.unavailable}`
              : ''}
          </Typography>
        </Box>
        {counts.length > 1 ? (
          <Chip size="small" variant="outlined" label={t('operator.group.mixed')} />
        ) : null}
        <Tooltip title={t('operator.group.refresh')}>
          <IconButton size="small" onClick={() => setNonce((count) => count + 1)}>
            <RefreshIcon fontSize="small" />
          </IconButton>
        </Tooltip>
      </Stack>

      <Collapse in={open}>
        <Stack spacing={1} sx={{ pl: 5, pr: 0.5, pt: 0.5 }}>
          {loadError ? (
            <Alert severity="error" sx={{ fontSize: '0.8rem' }}>
              {t('operator.group.error')} · {loadError}
            </Alert>
          ) : null}

          <Stack spacing={0.25}>
            {rows.map((row) => <GroupRow key={row.objectId} row={row} />)}
          </Stack>

          {operations.length > 0 ? (
            <Stack spacing={0.5}>
              <Stack direction="row" spacing={1} useFlexGap flexWrap="wrap">
                {operations.map((operation) => {
                  const disabled = busy || (scope?.count ?? 0) === 0
                  const button = (
                    <Button
                      size="small"
                      variant="outlined"
                      disabled={disabled}
                      onClick={() => {
                        if (operation.needsUntil) setBypass(operation)
                        else void run(operation)
                      }}
                    >
                      {t(operation.labelKey)}
                    </Button>
                  )
                  return disabled && !busy ? (
                    <Tooltip key={operation.id} title={t('operator.group.noneWritable')}>
                      <span>{button}</span>
                    </Tooltip>
                  ) : (
                    <Box key={operation.id}>{button}</Box>
                  )
                })}
              </Stack>
              {scope && scope.count > 0 ? (
                <Typography variant="caption" color="text.secondary">
                  {t(scope.key, { count: scope.count, total: scope.total ?? 0 })}
                  {scope.pageHint ? ` · ${t('operator.group.pageHint')}` : ''}
                </Typography>
              ) : null}
            </Stack>
          ) : null}

          {pageIndex > 0 || hasMore ? (
            <Stack direction="row" spacing={1}>
              {pageIndex > 0 ? (
                <Button size="small" disabled={busy} onClick={restart}>
                  {t('operator.group.restart')}
                </Button>
              ) : null}
              {hasMore ? (
                <Button size="small" disabled={busy || !next} onClick={advance}>
                  {t('operator.group.next')}
                </Button>
              ) : null}
            </Stack>
          ) : null}

          {result ? <GroupResultAlert result={result} /> : null}
        </Stack>
      </Collapse>

      <BypassUntilDialog
        open={bypass !== null}
        busy={busy}
        onClose={() => setBypass(null)}
        onApply={(until) => {
          const operation = bypass
          setBypass(null)
          if (operation) void run(operation, until)
        }}
      />
    </Box>
  )
}

function GroupRow({ row }: { row: ControlObjectDto }) {
  const { t } = useTranslation()
  const reason = blockedReason(row)

  return (
    <Stack direction="row" spacing={0.75} alignItems="center" sx={{ minWidth: 0 }}>
      <Typography variant="body2" noWrap sx={{ flex: 1, minWidth: 0 }}>
        {row.name}
        {row.cameraName && row.kind !== 'camera' ? ` · ${row.cameraName}` : ''}
      </Typography>
      <Typography variant="caption" color="text.secondary" noWrap>
        {t(`operator.group.state.${rowStateCategory(row)}`)}
      </Typography>
      {reason ? (
        <Tooltip title={t(reason)}>
          <Chip
            size="small"
            variant="outlined"
            color="warning"
            label={t('operator.group.unavailable')}
          />
        </Tooltip>
      ) : null}
    </Stack>
  )
}

function GroupResultAlert({ result }: { result: GroupResult }) {
  const { t } = useTranslation()
  const notChanged = result.refused.length + result.failed.length

  return (
    <Alert severity={notChanged === 0 ? 'success' : 'warning'} sx={{ fontSize: '0.8rem' }}>
      {t('operator.group.applied', { count: result.applied })}
      {notChanged > 0 ? ` · ${t('operator.group.refused', { count: notChanged })}` : ''}
      {notChanged > 0 ? (
        <Box component="ul" sx={{ m: 0, pl: 2 }}>
          {result.refused.map((entry, index) => (
            <li key={`refused:${index}:${entry.name}`}>{entry.name} — {t(entry.reasonKey)}</li>
          ))}
          {result.failed.map((entry, index) => (
            <li key={`failed:${index}:${entry.name}`}>{entry.name} — {entry.message}</li>
          ))}
        </Box>
      ) : null}
    </Alert>
  )
}
