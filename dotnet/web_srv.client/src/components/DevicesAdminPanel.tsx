import { useCallback, useEffect, useImperativeHandle, useMemo, useRef, useState } from 'react'
import {
  Alert, Box, CircularProgress, IconButton, InputAdornment, List, ListItemButton, ListItemText,
  Menu, MenuItem, Stack, TextField, Tooltip, Typography,
} from '@mui/material'
import FilterListIcon from '@mui/icons-material/FilterList'
import RefreshIcon from '@mui/icons-material/Refresh'
import SearchIcon from '@mui/icons-material/Search'
import { useTranslation } from 'react-i18next'
import { getDevice, listDeviceKinds, listDevices } from '../api/devicesApi'
import { errorText } from '../api/requestJson'
import type { DeviceDetailDto, DeviceDto, IntegrationKindDto } from '../dto/dtos'
import DeviceKindIcon from '../devices/DeviceKindIcon'
import { detailKind } from '../devices/deviceRegistry'
import { DEVICE_STATUS_COLOR, deviceStatus } from '../devices/deviceStatus'
import { useDeviceStates } from '../devices/useDeviceStates'
import { translateKey } from '../i18n/translateKey'
import CameraDeviceDetail from './devices/CameraDeviceDetail'
import GenericDeviceForm from './devices/GenericDeviceForm'
import MasterDetailLayout from './settings/MasterDetailLayout'
import type { ApplyIfDirtyHandle } from './settings/useDirtyGuard'
import OnvifDiscoveryDialog from './OnvifDiscoveryDialog'

const PageSize = 50
/** A name is searched after typing stops, not on every key. */
const SearchDebounceMs = 300

type Selection =
  | { kind: 'none' }
  | { kind: 'device'; id: string }
  | { kind: 'new'; descriptor: IntegrationKindDto }

/**
 * Admin → Devices: the registry's own page and the administration's default one. A camera keeps
 * its specialized editor; every manifest-driven kind gets the universal form. The list is paged,
 * filtered on the server and followed by the map's live states, so a hundred thousand devices do
 * not mean a hundred thousand rows.
 */
export default function DevicesAdminPanel(
  { ref }: { ref?: React.Ref<ApplyIfDirtyHandle> },
) {
  const { t } = useTranslation()

  const [devices, setDevices] = useState<DeviceDto[]>([])
  const [kinds, setKinds] = useState<IntegrationKindDto[]>([])
  const [nextToken, setNextToken] = useState('')
  const [loading, setLoading] = useState(true)
  const [loadingMore, setLoadingMore] = useState(false)
  const [error, setError] = useState<string | null>(null)
  const [kindFilter, setKindFilter] = useState('')
  const [needle, setNeedle] = useState('')
  const [nameFilter, setNameFilter] = useState('')
  const [filterAnchor, setFilterAnchor] = useState<HTMLElement | null>(null)
  const [addAnchor, setAddAnchor] = useState<HTMLElement | null>(null)
  const [discoveryOpen, setDiscoveryOpen] = useState(false)
  const [selection, setSelection] = useState<Selection>({ kind: 'none' })

  const detailRef = useRef<ApplyIfDirtyHandle>(null)
  const sentinelRef = useRef<HTMLDivElement | null>(null)

  useImperativeHandle(ref, () => ({
    applyIfDirty: () => detailRef.current?.applyIfDirty() ?? Promise.resolve(true),
  }), [])

  // Every way off the open detail — the list, a refresh, another tab — saves or drops the edit.
  const switchTo = useCallback(async (next: Selection) => {
    if (!(await detailRef.current?.applyIfDirty() ?? true)) return
    setSelection(next)
  }, [])

  useEffect(() => {
    let cancelled = false
    void listDeviceKinds()
      .then((next) => { if (!cancelled) setKinds(next) })
      .catch((e) => { if (!cancelled) setError(errorText(e)) })
    return () => { cancelled = true }
  }, [])

  const load = useCallback(async () => {
    setLoading(true)
    setError(null)
    try {
      const page = await listDevices({
        kind: kindFilter || undefined,
        name: nameFilter || undefined,
        pageSize: PageSize,
      })
      setDevices(page.devices)
      setNextToken(page.nextPageToken ?? '')
    } catch (e) {
      setError(errorText(e))
    } finally {
      setLoading(false)
    }
  }, [kindFilter, nameFilter])

  useEffect(() => {
    const timer = setTimeout(() => setNameFilter(needle.trim()), SearchDebounceMs)
    return () => clearTimeout(timer)
  }, [needle])

  useEffect(() => {
    void load()
  }, [load])

  const loadMore = useCallback(async () => {
    if (!nextToken || loadingMore) return
    setLoadingMore(true)
    try {
      const page = await listDevices({
        kind: kindFilter || undefined,
        name: nameFilter || undefined,
        pageSize: PageSize,
        pageToken: nextToken,
      })
      setDevices((previous) => [...previous, ...page.devices])
      setNextToken(page.nextPageToken ?? '')
    } catch (e) {
      setError(errorText(e))
    } finally {
      setLoadingMore(false)
    }
  }, [nextToken, loadingMore, kindFilter, nameFilter])

  // The last row coming into view is the request for the next page; there is no "load more" button
  // to explain. The observer is re-armed whenever the token changes.
  useEffect(() => {
    const element = sentinelRef.current
    if (!element || !nextToken) return
    const observer = new IntersectionObserver((entries) => {
      if (entries.some((entry) => entry.isIntersecting)) void loadMore()
    }, { rootMargin: '120px' })
    observer.observe(element)
    return () => observer.disconnect()
  }, [nextToken, loadMore])

  const status = useDeviceStates(devices)

  const descriptorOf = useCallback(
    (device: DeviceDto) =>
      kinds.find((kind) =>
        kind.kind === device.kind && kind.integration === device.integration) ?? null,
    [kinds],
  )

  const kindLabel = (kind: IntegrationKindDto | null, fallback: string) =>
    kind ? translateKey(t, kind.titleKey, kind.kind) : fallback

  const mergeDevice = useCallback((device: DeviceDto) => {
    setDevices((previous) => {
      const index = previous.findIndex((known) => known.id === device.id)
      if (index < 0) return [device, ...previous]
      const next = [...previous]
      next[index] = device
      return next
    })
  }, [])

  const refreshDevice = useCallback(async (id: string) => {
    try {
      mergeDevice(await getDevice(id))
    } catch {
      // The row stays as it was; the detail already shows why it could not be read.
    }
  }, [mergeDevice])

  const removeFromList = useCallback((id: string) => {
    setDevices((previous) => previous.filter((device) => device.id !== id))
    setSelection((previous) =>
      previous.kind === 'device' && previous.id === id ? { kind: 'none' } : previous)
  }, [])

  const kindOptions = useMemo(() => {
    const byKey = new Map<string, IntegrationKindDto>()
    for (const kind of kinds) byKey.set(`${kind.kind}:${kind.integration}`, kind)
    return [...byKey.values()].sort((a, b) =>
      translateKey(t, a.titleKey, a.kind).localeCompare(translateKey(t, b.titleKey, b.kind)))
  }, [kinds, t])

  // Typed kinds other than the camera are not created through the registry API; the create menu
  // offers only what this page can actually create.
  const addableKinds = useMemo(
    () => kindOptions.filter((kind) =>
      kind.kind === 'camera' || kind.configStorage === 'generic'),
    [kindOptions],
  )

  const selectedDevice = selection.kind === 'device'
    ? devices.find((device) => device.id === selection.id) ?? null
    : null
  const selectedNodeId = selectedDevice
    ? status.nodeIdOf(selectedDevice.kind, selectedDevice.id)
    : undefined
  const selectedState = selectedNodeId ? status.states[selectedNodeId] : undefined
  const selectedAlarm = selectedNodeId ? status.alarms[selectedNodeId] : undefined

  const list = (
    <>
      <TextField
        size="small"
        fullWidth
        value={needle}
        onChange={(event) => setNeedle(event.target.value)}
        placeholder={t('devices.search')}
        sx={{ px: 1.5, py: 1 }}
        InputProps={{
          startAdornment: (
            <InputAdornment position="start">
              <SearchIcon fontSize="small" />
            </InputAdornment>
          ),
        }}
      />
      <List dense disablePadding>
      {devices.map((device) => {
        const descriptor = descriptorOf(device)
        const nodeId = status.nodeIdOf(device.kind, device.id)
        const state = nodeId ? status.states[nodeId] : undefined
        const alarm = nodeId ? status.alarms[nodeId] : undefined
        const value = deviceStatus({
          enabled: device.enabled,
          nodeFound: !!nodeId,
          alarm: !!alarm?.alarm,
          connectionLossState: descriptor?.connectionLossState ?? '',
          states: state?.states ?? [],
          hasStateRow: !!state,
        })

        return (
          <ListItemButton
            key={device.id}
            selected={selection.kind === 'device' && selection.id === device.id}
            onClick={() => void switchTo({ kind: 'device', id: device.id })}
          >
            <Box sx={{ mr: 1, display: 'flex', color: 'text.secondary' }}>
              <DeviceKindIcon icon={descriptor?.icon} />
            </Box>
            <ListItemText
              primary={device.name || device.id}
              secondary={kindLabel(descriptor, device.kind)}
              slotProps={{ primary: { noWrap: true }, secondary: { noWrap: true } }}
            />
            <Tooltip title={t(`devices.status.${value}`)}>
              <Box
                sx={{
                  width: 10,
                  height: 10,
                  borderRadius: '50%',
                  bgcolor: DEVICE_STATUS_COLOR[value],
                  flexShrink: 0,
                }}
              />
            </Tooltip>
          </ListItemButton>
        )
      })}
      {loadingMore && (
        <Stack alignItems="center" sx={{ py: 1 }}>
          <CircularProgress size={18} />
        </Stack>
      )}
      <Box ref={sentinelRef} sx={{ height: 1 }} />
      </List>
    </>
  )

  const detail = selection.kind === 'new'
    ? (
      <GenericDeviceForm
        key={`new:${selection.descriptor.kind}:${selection.descriptor.integration}`}
        ref={detailRef}
        descriptor={selection.descriptor}
        onCreated={(created: DeviceDetailDto) => {
          mergeDevice(created)
          setSelection({ kind: 'device', id: created.id })
        }}
      />
    )
    : selectedDevice
      ? detailKind(selectedDevice.kind, selectedDevice.integration) === 'camera'
        ? (
          <CameraDeviceDetail
            ref={detailRef}
            cameraId={selectedDevice.id}
            serverId={selectedDevice.containerId}
            onSaved={async () => { await refreshDevice(selectedDevice.id) }}
            onRemoved={async () => { removeFromList(selectedDevice.id) }}
          />
        )
        : (
          <GenericDeviceForm
            key={`device:${selectedDevice.id}`}
            ref={detailRef}
            descriptor={descriptorOf(selectedDevice)}
            deviceId={selectedDevice.id}
            nodeId={selectedNodeId}
            state={selectedState}
            alarm={selectedAlarm}
            descriptions={status.descriptions}
            onChanged={mergeDevice}
            onRemoved={removeFromList}
          />
        )
      : (
        <Box sx={{ flex: 1, minHeight: 0, overflowY: 'auto', p: 2 }}>
          <Stack spacing={1.5}>
            {loading && <CircularProgress size={24} />}
            {error && <Alert severity="error" onClose={() => setError(null)}>{error}</Alert>}
            {!loading && !error && (
              <Typography variant="body2" color="text.secondary">{t('devices.empty')}</Typography>
            )}
          </Stack>
        </Box>
      )

  return (
    <MasterDetailLayout
      listTitle={t('devices.title')}
      listActions={(
        <>
          <Tooltip title={t('devices.filter')}>
            <span>
              <IconButton
                size="small"
                aria-label={t('devices.filter')}
                onClick={(event) => setFilterAnchor(event.currentTarget)}
              >
                <FilterListIcon fontSize="small" />
              </IconButton>
            </span>
          </Tooltip>
          <Tooltip title={t('devices.refresh')}>
            <span>
              <IconButton
                size="small"
                aria-label={t('devices.refresh')}
                onClick={() => void load()}
                disabled={loading}
              >
                <RefreshIcon fontSize="small" />
              </IconButton>
            </span>
          </Tooltip>
        </>
      )}
      onAdd={(event) => setAddAnchor(event.currentTarget)}
      addTooltip={t('devices.add')}
      list={list}
    >
      {detail}

      <Menu
        anchorEl={filterAnchor}
        open={!!filterAnchor}
        onClose={() => setFilterAnchor(null)}
      >
        <MenuItem
          selected={!kindFilter}
          onClick={() => { setKindFilter(''); setFilterAnchor(null) }}
        >
          {t('devices.filterAll')}
        </MenuItem>
        {kindOptions.map((kind) => (
          <MenuItem
            key={`${kind.kind}:${kind.integration}`}
            selected={kindFilter === kind.kind}
            onClick={() => { setKindFilter(kind.kind); setFilterAnchor(null) }}
          >
            {kindLabel(kind, kind.kind)}
          </MenuItem>
        ))}
      </Menu>

      <Menu
        anchorEl={addAnchor}
        open={!!addAnchor}
        onClose={() => setAddAnchor(null)}
      >
        {addableKinds.map((kind) => (
          <MenuItem
            key={`${kind.kind}:${kind.integration}`}
            onClick={() => {
              setAddAnchor(null)
              if (kind.kind === 'camera') setDiscoveryOpen(true)
              else void switchTo({ kind: 'new', descriptor: kind })
            }}
          >
            <Box sx={{ mr: 1, display: 'flex', color: 'text.secondary' }}>
              <DeviceKindIcon icon={kind.icon} />
            </Box>
            {kindLabel(kind, kind.kind)}
          </MenuItem>
        ))}
      </Menu>

      <OnvifDiscoveryDialog
        open={discoveryOpen}
        onClose={() => setDiscoveryOpen(false)}
        onAdded={load}
      />
    </MasterDetailLayout>
  )
}
