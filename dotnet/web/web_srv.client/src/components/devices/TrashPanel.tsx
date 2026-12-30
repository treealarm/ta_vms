import { useCallback, useEffect, useMemo, useState } from 'react'
import {
  Alert, Box, Button, Chip, CircularProgress, Divider, List, MenuItem, Select, Stack, Typography,
} from '@mui/material'
import RefreshIcon from '@mui/icons-material/Refresh'
import RestoreIcon from '@mui/icons-material/Restore'
import DeleteForeverIcon from '@mui/icons-material/DeleteForever'
import { useTranslation } from 'react-i18next'
import {
  confirmDevicePurgeCarrier, getDeviceHistory, listTrashedDevices, purgeDevice, restoreDevice,
  type DeviceHistoryDto,
} from '../../api/devicesApi'
import { errorText } from '../../api/requestJson'
import type { TrashedDeviceDto } from '../../dto/dtos'
import {
  canPurgeFromTrash, canRestoreFromTrash, trashStatusKey,
} from '../../devices/trashStatus'
import { useConfirm } from '../settings/confirmContext'
import MasterDetailLayout from '../settings/MasterDetailLayout'
import SettingsListItem from '../settings/SettingsListItem'

type Props = {
  /** Called after a restore so a surrounding list can refresh. */
  onRestored?: () => void
}

const PageSize = 100
const PollIntervalMs = 10_000

/**
 * Admin → Devices → Trash. Rows are devices moved out of the registry's active list; the detail
 * shows the remaining journal and closed alarms and offers restore while the row is still in the
 * trash. A deleting device keeps only its history until the background purge removes it.
 */
export default function TrashPanel({ onRestored }: Props) {
  const { t } = useTranslation()
  const confirm = useConfirm()
  const [devices, setDevices] = useState<TrashedDeviceDto[]>([])
  const [nextToken, setNextToken] = useState('')
  const [loading, setLoading] = useState(true)
  const [loadingMore, setLoadingMore] = useState(false)
  const [error, setError] = useState<string | null>(null)
  const [selectedId, setSelectedId] = useState<string | null>(null)
  const [restoring, setRestoring] = useState(false)
  const [purging, setPurging] = useState(false)
  const [carrierDispositions, setCarrierDispositions] = useState<Record<string, string>>({})
  const [confirmingCarrier, setConfirmingCarrier] = useState(false)
  const [history, setHistory] = useState<DeviceHistoryDto | null>(null)
  const [historyVersion, setHistoryVersion] = useState(0)
  const [historyLoading, setHistoryLoading] = useState(false)
  const [historyError, setHistoryError] = useState<string | null>(null)

  const reload = useCallback(async () => {
    try {
      const page = await listTrashedDevices(PageSize)
      setDevices(page.devices)
      setNextToken(page.nextPageToken)
      setError(null)
    } catch (e) {
      setError(errorText(e))
    } finally {
      setLoading(false)
      // While a device is being purged its remaining history shrinks; every poll refreshes it.
      setHistoryVersion((version) => version + 1)
    }
  }, [])

  useEffect(() => {
    void reload()
    const timer = window.setInterval(() => { void reload() }, PollIntervalMs)
    return () => window.clearInterval(timer)
  }, [reload])

  const loadMore = useCallback(async () => {
    if (!nextToken || loadingMore) return
    setLoadingMore(true)
    try {
      const page = await listTrashedDevices(PageSize, nextToken)
      setDevices((previous) => {
        const seen = new Set(previous.map((device) => device.id))
        return [...previous, ...page.devices.filter((device) => !seen.has(device.id))]
      })
      setNextToken(page.nextPageToken)
    } catch (e) {
      setError(errorText(e))
    } finally {
      setLoadingMore(false)
    }
  }, [nextToken, loadingMore])

  const selected = useMemo(
    () => devices.find((device) => device.id === selectedId) ?? null,
    [devices, selectedId],
  )

  useEffect(() => {
    if (!selectedId) {
      setHistory(null)
      return
    }
    let cancelled = false
    setHistoryLoading(true)
    setHistoryError(null)
    void getDeviceHistory(selectedId)
      .then((result) => { if (!cancelled) setHistory(result) })
      .catch((e) => { if (!cancelled) setHistoryError(errorText(e)) })
      .finally(() => { if (!cancelled) setHistoryLoading(false) })
    return () => { cancelled = true }
  }, [selectedId, historyVersion])

  // A row purged in the background disappears from the next poll; do not keep showing a detail
  // for a device that is no longer in the trash.
  useEffect(() => {
    if (selectedId && !loading && !devices.some((device) => device.id === selectedId))
      setSelectedId(null)
  }, [devices, loading, selectedId])

  const restore = async () => {
    if (!selected || !canRestoreFromTrash(selected.status)) return
    setRestoring(true)
    setError(null)
    try {
      await restoreDevice(selected.id)
      setSelectedId(null)
      await reload()
      onRestored?.()
    } catch (e) {
      setError(errorText(e))
    } finally {
      setRestoring(false)
    }
  }

  const purge = async () => {
    if (!selected || !canPurgeFromTrash(selected.status)) return
    const confirmed = await confirm({
      title: t('devices.trash.purgeConfirmTitle', { name: selected.name || selected.id }),
      message: t('devices.trash.purgeConfirmBody'),
      confirmLabel: t('devices.trash.purge'),
      danger: true,
    })
    if (!confirmed) return
    setPurging(true)
    setError(null)
    try {
      await purgeDevice(selected.id)
      await reload()
    } catch (e) {
      setError(errorText(e))
    } finally {
      setPurging(false)
    }
  }

  const confirmCarrier = async (serverId: string) => {
    if (!selected) return
    setConfirmingCarrier(true)
    setError(null)
    try {
      await confirmDevicePurgeCarrier(
        selected.id, serverId, carrierDispositions[serverId] ?? 'archive_retained',
      )
      await reload()
    } catch (e) {
      setError(errorText(e))
    } finally {
      setConfirmingCarrier(false)
    }
  }

  const carrierDispositionsList = ['archive_deleted', 'archive_retained', 'archive_transferred']

  const statusLabel = (status: string) => t(trashStatusKey(status))

  const formatTime = (value?: string | null) => value ? new Date(value).toLocaleString() : '—'

  const list = (
    <List dense disablePadding>
      {devices.map((device) => (
        <SettingsListItem
          key={device.id}
          selected={selectedId === device.id}
          onClick={() => setSelectedId(device.id)}
          primary={device.name || device.id}
          secondary={`${statusLabel(device.status)} · ${formatTime(device.trashedAt)}`}
        />
      ))}
      {loadingMore && (
        <Stack alignItems="center" sx={{ py: 1 }}>
          <CircularProgress size={18} />
        </Stack>
      )}
      {nextToken && !loadingMore && (
        <Box sx={{ p: 1 }}>
          <Button size="small" fullWidth onClick={() => void loadMore()}>
            {t('devices.trash.loadMore')}
          </Button>
        </Box>
      )}
    </List>
  )

  const events = history?.events ?? []
  const alarms = history?.closedAlarms ?? []

  const detail = selected
    ? (
      <Box sx={{ flex: 1, minHeight: 0, display: 'flex', flexDirection: 'column' }}>
        <Box sx={{ flexShrink: 0, borderBottom: 1, borderColor: 'divider', px: 2, py: 1 }}>
          <Stack direction="row" spacing={1} alignItems="center" flexWrap="wrap" useFlexGap>
            <Box sx={{ minWidth: 0, mr: 1 }}>
              <Typography variant="subtitle1" fontWeight={600} noWrap>
                {selected.name || selected.id}
              </Typography>
              <Typography variant="caption" color="text.disabled" noWrap display="block">
                {selected.id}
              </Typography>
            </Box>
            <Chip
              size="small"
              color={selected.status === 'deleting' ? 'warning' : 'default'}
              label={statusLabel(selected.status)}
            />
            <Typography variant="caption" color="text.secondary">
              {t('devices.trash.trashedAt', { at: formatTime(selected.trashedAt) })}
            </Typography>
            <Stack direction="row" spacing={1} sx={{ ml: 'auto' }}>
              {canRestoreFromTrash(selected.status) && (
                <Button
                  size="small"
                  variant="outlined"
                  startIcon={<RestoreIcon fontSize="small" />}
                  disabled={restoring || purging}
                  onClick={() => void restore()}
                >
                  {t('devices.trash.restore')}
                </Button>
              )}
              {canPurgeFromTrash(selected.status) && (
                <Button
                  size="small"
                  variant="outlined"
                  color="error"
                  startIcon={<DeleteForeverIcon fontSize="small" />}
                  disabled={purging || restoring}
                  onClick={() => void purge()}
                >
                  {t('devices.trash.purge')}
                </Button>
              )}
            </Stack>
          </Stack>
        </Box>

        <Box sx={{ flex: 1, minHeight: 0, overflowY: 'auto', p: 2 }}>
          <Stack spacing={2}>
            {error && <Alert severity="error" onClose={() => setError(null)}>{error}</Alert>}
            {historyError && <Alert severity="error">{historyError}</Alert>}
            {selected.status === 'deleting' && !selected.purgeReady && (
              <Alert severity="info">
                <Typography variant="subtitle2" gutterBottom>
                  {t('devices.trash.purgeBarrier.title')}
                </Typography>
                <Stack spacing={0.5} sx={{ mb: 1 }}>
                  {selected.purgeOwners.map((owner) => (
                    <Typography
                      key={`${owner.serverId}/${owner.executorId}`}
                      variant="body2"
                      color="text.secondary"
                    >
                      {`${owner.serverId} / ${owner.executorId} — ${
                        owner.retired
                          ? (owner.disposition
                            ? t('devices.trash.purgeBarrier.confirmedBy', { user: owner.confirmedBy })
                            : t('devices.trash.purgeBarrier.retired'))
                          : (owner.confirmed
                            ? t('devices.trash.purgeBarrier.confirmed')
                            : t('devices.trash.purgeBarrier.waiting'))
                      }`}
                    </Typography>
                  ))}
                </Stack>
                {Array.from(new Set(
                  selected.purgeOwners
                    .filter((owner) => owner.retired && !owner.disposition)
                    .map((owner) => owner.serverId),
                )).map((serverId) => (
                  <Stack key={serverId} direction="row" spacing={1} alignItems="center" sx={{ mt: 1 }}>
                    <Select
                      size="small"
                      value={carrierDispositions[serverId] ?? 'archive_retained'}
                      onChange={(event) => setCarrierDispositions((previous) => ({
                        ...previous,
                        [serverId]: event.target.value,
                      }))}
                      inputProps={{ 'aria-label': t('devices.trash.purgeBarrier.disposition') }}
                    >
                      {carrierDispositionsList.map((value) => (
                        <MenuItem key={value} value={value}>
                          {t(`devices.trash.purgeBarrier.options.${value}`)}
                        </MenuItem>
                      ))}
                    </Select>
                    <Button
                      size="small"
                      variant="outlined"
                      disabled={confirmingCarrier}
                      onClick={() => void confirmCarrier(serverId)}
                    >
                      {t('devices.trash.purgeBarrier.confirm')}
                    </Button>
                  </Stack>
                ))}
              </Alert>
            )}
            {historyLoading && <CircularProgress size={22} />}

            <Box>
              <Typography variant="subtitle2" gutterBottom>
                {t('devices.trash.events')}
              </Typography>
              {!historyLoading && events.length === 0 && (
                <Typography variant="body2" color="text.secondary">
                  {t('devices.trash.noEvents')}
                </Typography>
              )}
              <Stack spacing={1}>
                {events.map((event, index) => (
                  <Box key={event.id ?? `${event.timestamp}-${index}`} sx={{ border: 1, borderColor: 'divider', borderRadius: 1, p: 1 }}>
                    <Stack direction="row" spacing={1} alignItems="baseline" flexWrap="wrap" useFlexGap>
                      <Typography variant="caption" color="text.secondary">
                        {formatTime(event.timestamp)}
                      </Typography>
                      <Typography variant="body2" fontWeight={600}>
                        {event.eventName || '—'}
                      </Typography>
                      {event.param0 && <Typography variant="body2">{event.param0}</Typography>}
                      {event.param1 && <Typography variant="body2" color="text.secondary">{event.param1}</Typography>}
                    </Stack>
                    {event.extraProps && event.extraProps.length > 0 && (
                      <Typography variant="caption" color="text.secondary" component="div" sx={{ mt: 0.5 }}>
                        {event.extraProps
                          .filter((property) => property.propName)
                          .map((property) => `${property.propName}=${property.strVal ?? ''}`)
                          .join(' · ')}
                      </Typography>
                    )}
                  </Box>
                ))}
              </Stack>
              {history?.eventsHasMore && (
                <Typography variant="caption" color="text.secondary">
                  {t('devices.trash.moreEvents')}
                </Typography>
              )}
            </Box>

            <Divider />

            <Box>
              <Typography variant="subtitle2" gutterBottom>
                {t('devices.trash.closedAlarms')}
              </Typography>
              {!historyLoading && alarms.length === 0 && (
                <Typography variant="body2" color="text.secondary">
                  {t('devices.trash.noAlarms')}
                </Typography>
              )}
              <Stack spacing={1}>
                {alarms.map((alarm, index) => (
                  <Box key={alarm.id ?? `${alarm.raisedAt}-${index}`} sx={{ border: 1, borderColor: 'divider', borderRadius: 1, p: 1 }}>
                    <Stack direction="row" spacing={1} alignItems="baseline" flexWrap="wrap" useFlexGap>
                      <Typography variant="body2" fontWeight={600}>{alarm.source || '—'}</Typography>
                      <Typography variant="caption" color="text.secondary">{alarm.severity || ''}</Typography>
                      <Typography variant="caption" color="text.secondary">
                        {formatTime(alarm.raisedAt)} → {formatTime(alarm.closedAt)}
                      </Typography>
                    </Stack>
                    <Typography variant="caption" color="text.secondary" component="div">
                      {[alarm.dedupKey, alarm.closeReason, alarm.closeComment, alarm.closedBy]
                        .filter(Boolean)
                        .join(' · ')}
                    </Typography>
                  </Box>
                ))}
              </Stack>
              {history?.alarmsHasMore && (
                <Typography variant="caption" color="text.secondary">
                  {t('devices.trash.moreAlarms')}
                </Typography>
              )}
            </Box>
          </Stack>
        </Box>
      </Box>
    )
    : (
      <Box sx={{ flex: 1, minHeight: 0, overflowY: 'auto', p: 2 }}>
        <Stack spacing={1.5}>
          {error && <Alert severity="error" onClose={() => setError(null)}>{error}</Alert>}
          <Typography variant="body2" color="text.secondary">
            {devices.length === 0 && !loading ? t('devices.trash.empty') : t('devices.trash.select')}
          </Typography>
        </Stack>
      </Box>
    )

  return (
    <MasterDetailLayout
      listTitle={t('devices.trash.title')}
      listActions={(
        <Button
          size="small"
          color="inherit"
          aria-label={t('devices.refresh')}
          onClick={() => void reload()}
          disabled={loading}
          sx={{ minWidth: 0, p: 0.75 }}
        >
          <RefreshIcon fontSize="small" />
        </Button>
      )}
      list={(
        <>
          {error && <Alert severity="error" sx={{ m: 1 }} onClose={() => setError(null)}>{error}</Alert>}
          {loading ? (
            <Stack alignItems="center" sx={{ py: 2 }}>
              <CircularProgress size={20} />
            </Stack>
          ) : list}
        </>
      )}
    >
      {detail}
    </MasterDetailLayout>
  )
}
