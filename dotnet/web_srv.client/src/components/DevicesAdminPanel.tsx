import {
  useCallback, useEffect, useImperativeHandle, useMemo, useReducer, useRef, useState,
} from 'react'
import {
  Alert, Box, CircularProgress, IconButton, InputAdornment, List, Menu, MenuItem, Stack,
  TextField, Tooltip, Typography,
} from '@mui/material'
import AddIcon from '@mui/icons-material/Add'
import RadarIcon from '@mui/icons-material/Radar'
import RefreshIcon from '@mui/icons-material/Refresh'
import SearchIcon from '@mui/icons-material/Search'
import { useNavigate } from 'react-router-dom'
import { useTranslation } from 'react-i18next'
import { getDevice, type DeviceListQuery } from '../api/devicesApi'
import { errorText } from '../api/requestJson'
import type {
  DeviceDto, IntegrationDto, IntegrationInstanceDto, IntegrationKindDto,
} from '../dto/dtos'
import DeviceKindIcon from '../devices/DeviceKindIcon'
import { detailKind } from '../devices/deviceRegistry'
import { DEVICE_STATUS_COLOR, deviceStatus } from '../devices/deviceStatus'
import {
  instanceName, instanceStatus, initialTreeState, selectionVersion, serverForInstance,
  sortInstances, treeActionsForDevice, treeQuery, treeReducer, unknownIntegrations,
  type InstanceKey, type TreeAction,
} from '../devices/deviceTree'
import { useDeviceInstances } from '../devices/useDeviceInstances'
import { useDeviceList } from '../devices/useDeviceList'
import { useDeviceStates } from '../devices/useDeviceStates'
import { translateKey } from '../i18n/translateKey'
import { useAppDispatch, useAppSelector } from '../store'
import { loadNodes } from '../store/deploymentSlice'
import { fetchCameraState, loadCameras, loadServers } from '../store/liveSlice'
import CameraSetupPanel from './CameraSetupPanel'
import CameraDeviceDetail from './devices/CameraDeviceDetail'
import CreateInstanceDialog from './devices/CreateInstanceDialog'
import GenericDeviceForm from './devices/GenericDeviceForm'
import InstanceDetail from './devices/InstanceDetail'
import MasterDetailLayout from './settings/MasterDetailLayout'
import SettingsListItem from './settings/SettingsListItem'
import { useCameraDeepLink } from './settings/useCameraDeepLink'
import type { ApplyIfDirtyHandle } from './settings/useDirtyGuard'
import OnvifDiscoveryDialog from './OnvifDiscoveryDialog'

const PageSize = 50
/** A name is searched after typing stops, not on every key. */
const SearchDebounceMs = 300

type Editor =
  | { kind: 'camera'; instance: InstanceKey }
  | { kind: 'device'; descriptor: IntegrationKindDto; instance: InstanceKey }

type SwitchTarget = {
  editor?: Editor | null
  tree?: TreeAction[]
  /** Runs only when the switch actually happens, after the open detail's dirty guard allowed it. */
  after?: () => void
}
type DeviceMenu = { anchor: HTMLElement; integration: IntegrationDto; instance: InstanceKey }

/**
 * Admin → Devices: the integration → instance → device tree, and the registry's own page.
 *
 * The tree opens one level at a time — a group lists its instances, an instance lists its devices
 * a page at a time — so the page does not size itself by the number of devices in the installation.
 * "All devices" is the global search; "Unassigned" is the one root whose rows have no instance.
 */
export default function DevicesAdminPanel(
  { ref }: { ref?: React.Ref<ApplyIfDirtyHandle> },
) {
  const { t } = useTranslation()
  const navigate = useNavigate()
  const dispatch = useAppDispatch()
  const servers = useAppSelector((state) => state.live.servers)
  const deploymentNodes = useAppSelector((state) => state.deployment.nodes)
  const deepLink = useCameraDeepLink()
  const deepLinkApplied = useRef(false)

  const [tree, dispatchTree] = useReducer(treeReducer, initialTreeState)
  const [needle, setNeedle] = useState('')
  const [nameFilter, setNameFilter] = useState('')
  const [editor, setEditor] = useState<Editor | null>(null)
  const [pinned, setPinned] = useState<DeviceDto | null>(null)
  const [createFor, setCreateFor] = useState<IntegrationDto | null>(null)
  const [deviceMenu, setDeviceMenu] = useState<DeviceMenu | null>(null)
  const [discoveryOpen, setDiscoveryOpen] = useState(false)

  const detailRef = useRef<ApplyIfDirtyHandle>(null)
  const sentinelRef = useRef<HTMLDivElement | null>(null)
  const [versions] = useState(selectionVersion)

  const {
    integrations, instancesByIntegration, loading: treeLoading, error: treeError,
    reload: reloadTree, putInstance, dropInstance,
  } = useDeviceInstances()

  const knownIds = useMemo(
    () => new Set(integrations.map((integration) => integration.id)),
    [integrations],
  )
  const unknownGroup = tree.group.kind === 'integration' && !knownIds.has(tree.group.integration)
  const devicesVisible =
    tree.group.kind === 'all'
    || tree.group.kind === 'unassigned'
    || unknownGroup
    || tree.instance !== null

  const listQuery = useMemo<DeviceListQuery>(() => treeQuery(
    { group: tree.group, instance: tree.instance },
    tree.group.kind === 'all' ? nameFilter : '',
    PageSize,
  ), [tree.group, tree.instance, nameFilter])

  const {
    devices, putDevice: mergeDevice, dropDevice, loading, loadingMore, error: listError,
    setError: setListError, nextToken, loadMore, reload,
  } = useDeviceList(listQuery, devicesVisible)

  // A row that was created or opened by a deep link stays visible even when a later page no longer
  // contains it: the detail must not describe a row the list does not show.
  const rows = useMemo(
    () => (tree.deviceId && pinned && !devices.some((device) => device.id === pinned.id)
      ? [pinned, ...devices]
      : devices),
    [devices, pinned, tree.deviceId],
  )

  useEffect(() => {
    void dispatch(loadNodes())
  }, [dispatch])

  useImperativeHandle(ref, () => ({
    applyIfDirty: () => detailRef.current?.applyIfDirty() ?? Promise.resolve(true),
  }), [])

  const applyTarget = useCallback((target: SwitchTarget) => {
    versions.begin()
    if (target.editor !== undefined) setEditor(target.editor)
    for (const action of target.tree ?? []) dispatchTree(action)
    target.after?.()
  }, [versions])

  // Every way off the open detail — the tree, a refresh, another tab — saves or drops the edit.
  // A click that arrives while the save is running bumps the version, so the stale continuation
  // does not overwrite the selection the reader has already asked for.
  const switchTo = useCallback(async (target: SwitchTarget) => {
    const version = versions.begin()
    if (!(await detailRef.current?.applyIfDirty() ?? true)) return
    if (!versions.isCurrent(version)) return
    if (target.editor !== undefined) setEditor(target.editor)
    for (const action of target.tree ?? []) dispatchTree(action)
    target.after?.()
  }, [versions])

  // A search changes which rows the page shows, so the selected one is no longer there. It is
  // dropped only after the open detail's guard has had its say, and the filter is applied in the
  // same continuation so a refused save leaves the query as it was.
  useEffect(() => {
    const timer = setTimeout(() => {
      const next = needle.trim()
      if (next === nameFilter) return
      void switchTo({
        tree: [{ type: 'selectDevice', deviceId: null }],
        after: () => setNameFilter(next),
      })
    }, SearchDebounceMs)
    return () => clearTimeout(timer)
  }, [needle, nameFilter, switchTo])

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

  // Integrations named by the rows in view but absent from the registry: the tree groups them as
  // unsupported. They follow the page: "All devices" is where they are discovered.
  const unknownIds = useMemo(
    () => unknownIntegrations(integrations, rows),
    [integrations, rows],
  )

  const status = useDeviceStates(rows)

  const allKinds = useMemo(
    () => integrations.flatMap((integration) => integration.kinds),
    [integrations],
  )
  const descriptorOf = useCallback(
    (device: DeviceDto) =>
      allKinds.find((kind) =>
        kind.kind === device.kind && kind.integration === device.integration) ?? null,
    [allKinds],
  )
  const kindLabel = (kind: IntegrationKindDto | null, fallback: string) =>
    kind ? translateKey(t, kind.titleKey, kind.kind) : fallback

  const instancesOf = useCallback(
    (integration: string) => sortInstances(instancesByIntegration[integration] ?? []),
    [instancesByIntegration],
  )

  const instanceLabel = useCallback((integration: string, appId: string) => {
    if (!appId) return t('devices.tree.unassigned')
    const instance = (instancesByIntegration[integration] ?? [])
      .find((row) => row.appId === appId)
    return instance ? instanceName(instance) : appId
  }, [instancesByIntegration, t])

  const selectDeviceRow = useCallback((device: DeviceDto) => {
    applyTarget({ editor: null, tree: treeActionsForDevice(device) })
    setPinned(device)
    mergeDevice(device)
    // A created or deep-linked row must be visible even if the page's search no longer matches it.
    setNeedle('')
    setNameFilter('')
  }, [applyTarget, mergeDevice])

  // A camera opened from elsewhere arrives as a device id: find its instance, open that part of
  // the tree and select its row. The id is read once, and the query parameter is dropped.
  //
  // No cancellation on unmount: StrictMode mounts this effect twice, and a cleanup that cancels
  // the first run while the ref already claims the link would throw the deep link away.
  useEffect(() => {
    if (deepLinkApplied.current || !deepLink.cameraId) return
    deepLinkApplied.current = true
    void getDevice(deepLink.cameraId)
      .then((device) => {
        selectDeviceRow(device)
        // A camera's panel reads the camera's own state, which may not have been loaded yet.
        if (detailKind(device.kind, device.integration) === 'camera')
          void dispatch(fetchCameraState(device.id)).unwrap().catch(() => undefined)
      })
      .catch((e) => setListError(errorText(e)))
  }, [deepLink.cameraId, selectDeviceRow, dispatch, setListError])

  const refreshDevice = useCallback(async (id: string) => {
    try {
      mergeDevice(await getDevice(id))
    } catch {
      // The row stays as it was; the detail already shows why it could not be read.
    }
  }, [mergeDevice])

  const removeFromList = useCallback((id: string) => {
    dropDevice(id)
    setPinned(null)
    applyTarget({ editor: null, tree: [{ type: 'selectDevice', deviceId: null }] })
  }, [dropDevice, applyTarget])

  const refreshAll = async () => {
    await Promise.all([
      reload(),
      reloadTree(),
      dispatch(loadServers()),
      dispatch(loadNodes()),
      dispatch(loadCameras()),
    ])
  }

  const selectedDevice = tree.deviceId
    ? rows.find((device) => device.id === tree.deviceId) ?? null
    : null
  const selectedNodeId = selectedDevice
    ? status.nodeIdOf(selectedDevice.kind, selectedDevice.id)
    : undefined
  const selectedState = selectedNodeId ? status.states[selectedNodeId] : undefined
  const selectedAlarm = selectedNodeId ? status.alarms[selectedNodeId] : undefined

  const selectedInstance = tree.instance
    ? (instancesByIntegration[tree.instance.integration] ?? [])
        .find((row) => row.appId === tree.instance!.appId) ?? null
    : null
  const selectedIntegration = tree.instance
    ? integrations.find((integration) => integration.id === tree.instance!.integration) ?? null
    : null

  const radarServerId = tree.instance
    ? serverForInstance(servers, tree.instance.appId)?.serverId
    : undefined

  const openDeviceMenu = (event: React.MouseEvent<HTMLElement>, integration: IntegrationDto,
    instance: InstanceKey) => {
    setDeviceMenu({ anchor: event.currentTarget, integration, instance })
  }

  // Nodes are created in Deployment, not here, but leaving the page is still a way off the open
  // detail: the dirty guard gets the same say a tab switch would give it.
  const goToDeployment = async () => {
    if (await detailRef.current?.applyIfDirty() ?? true) navigate('/admin/deployment')
  }

  const createDevice = (kind: IntegrationKindDto) => {
    if (!deviceMenu) return
    const { instance } = deviceMenu
    setDeviceMenu(null)
    void switchTo({
      editor: kind.kind === 'camera'
        ? { kind: 'camera', instance }
        : { kind: 'device', descriptor: kind, instance },
    })
  }

  const deviceRow = (device: DeviceDto, depth: number) => {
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
    const secondary = `${kindLabel(descriptor, device.kind)} · ${
      instanceLabel(device.integration, device.instanceAppId)}`

    return (
      <SettingsListItem
        key={device.id}
        depth={depth}
        selected={tree.deviceId === device.id}
        onClick={() => void switchTo({ tree: [{ type: 'selectDevice', deviceId: device.id }] })}
        primary={device.name || device.id}
        secondary={secondary}
        trailing={(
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
        )}
      />
    )
  }

  const deviceRows = (depth: number) => (
    <>
      {rows.map((device) => deviceRow(device, depth))}
      {loadingMore && (
        <Stack alignItems="center" sx={{ py: 1 }}>
          <CircularProgress size={18} />
        </Stack>
      )}
      <Box ref={sentinelRef} sx={{ height: 1 }} />
    </>
  )

  const groupRow = (integration: IntegrationDto) => {
    const selected = tree.group.kind === 'integration'
      && tree.group.integration === integration.id
    const title = translateKey(t, integration.titleKey, integration.id)
    const instances = instancesOf(integration.id)

    return (
      <Box key={integration.id}>
        <SettingsListItem
          selected={selected}
          onClick={() => void switchTo({
            editor: null,
            tree: [{ type: 'selectGroup', group: { kind: 'integration', integration: integration.id } }],
          })}
          primary={title}
          secondary={t('devices.tree.instanceCount', { count: instances.length })}
          trailing={(
            <Tooltip title={integration.builtin
              ? t('devices.tree.addNode')
              : t('devices.tree.addInstance')}
            >
              <IconButton
                size="small"
                aria-label={integration.builtin
                  ? t('devices.tree.addNode')
                  : t('devices.tree.addInstance')}
                onClick={() => {
                  if (integration.builtin) void goToDeployment()
                  else setCreateFor(integration)
                }}
              >
                <AddIcon fontSize="small" />
              </IconButton>
            </Tooltip>
          )}
        />

        {selected && instances.map((instance) => (
          <Box key={instance.appId}>
            <SettingsListItem
              depth={1}
              selected={tree.instance?.appId === instance.appId}
              onClick={() => void switchTo({
                editor: null,
                tree: [{
                  type: 'selectInstance',
                  instance: { integration: integration.id, appId: instance.appId },
                }],
              })}
              primary={instanceName(instance)}
              secondary={`${instance.appId} · ${
                t(`devices.instance.status.${instanceStatus(instance)}`)}`}
              trailing={(
                <Tooltip title={t('devices.tree.addDevice')}>
                  <IconButton
                    size="small"
                    aria-label={t('devices.tree.addDevice')}
                    onClick={(event) => openDeviceMenu(event, integration, {
                      integration: integration.id,
                      appId: instance.appId,
                    })}
                  >
                    <AddIcon fontSize="small" />
                  </IconButton>
                </Tooltip>
              )}
            />

            {tree.instance?.appId === instance.appId && deviceRows(2)}
          </Box>
        ))}

        {selected && instances.length === 0 && (
          <SettingsListItem
            depth={1}
            selected={false}
            onClick={() => undefined}
            dimmed
            primary={t('devices.tree.noInstances')}
          />
        )}
      </Box>
    )
  }

  const unknownGroupRow = (integration: string) => {
    const selected = tree.group.kind === 'integration' && tree.group.integration === integration
    return (
      <Box key={`unknown:${integration}`}>
        <SettingsListItem
          selected={selected}
          onClick={() => void switchTo({
            editor: null,
            tree: [{ type: 'selectGroup', group: { kind: 'integration', integration } }],
          })}
          primary={t('devices.tree.other')}
          secondary={integration}
        />
        {selected && deviceRows(1)}
      </Box>
    )
  }

  const list = (
    <List dense disablePadding>
      <SettingsListItem
        selected={tree.group.kind === 'all'}
        onClick={() => void switchTo({
          editor: null,
          tree: [{ type: 'selectGroup', group: { kind: 'all' } }],
        })}
        primary={t('devices.tree.all')}
      />

      {tree.group.kind === 'all' && (
        <Box sx={{ px: 1.5, py: 1 }}>
          <TextField
            size="small"
            fullWidth
            value={needle}
            onChange={(event) => setNeedle(event.target.value)}
            placeholder={t('devices.search')}
            InputProps={{
              startAdornment: (
                <InputAdornment position="start">
                  <SearchIcon fontSize="small" />
                </InputAdornment>
              ),
            }}
          />
        </Box>
      )}

      {tree.group.kind === 'all' && deviceRows(1)}

      {integrations.map(groupRow)}
      {unknownIds.map(unknownGroupRow)}

      <SettingsListItem
        selected={tree.group.kind === 'unassigned'}
        onClick={() => void switchTo({
          editor: null,
          tree: [{ type: 'selectGroup', group: { kind: 'unassigned' } }],
        })}
        primary={t('devices.tree.unassigned')}
      />
      {tree.group.kind === 'unassigned' && deviceRows(1)}
    </List>
  )

  const cameraServerFor = (instance: InstanceKey) =>
    serverForInstance(servers, instance.appId)

  const detail = editor?.kind === 'camera'
    ? (() => {
        const server = cameraServerFor(editor.instance)
        return server
          ? (
            <CameraSetupPanel
              key={`new-camera:${editor.instance.appId}`}
              ref={detailRef}
              cameraId=""
              serverId={server.serverId}
              onSaved={async (createdId) => {
                if (!createdId) return
                void dispatch(fetchCameraState(createdId)).unwrap().catch(() => undefined)
                try {
                  selectDeviceRow(await getDevice(createdId))
                } catch {
                  await refreshDevice(createdId)
                }
              }}
              onRemoved={async () => undefined}
            />
          )
          : (
            <Box sx={{ p: 2 }}>
              <Alert severity="warning">{t('devices.tree.noCameraServer')}</Alert>
            </Box>
          )
      })()
    : editor?.kind === 'device'
      ? (
        <GenericDeviceForm
          key={`new:${editor.descriptor.kind}:${editor.descriptor.integration}:${editor.instance.appId}`}
          ref={detailRef}
          descriptor={editor.descriptor}
          fixedInstanceAppId={editor.instance.appId}
          onCreated={selectDeviceRow}
        />
      )
      : selectedDevice
        ? detailKind(selectedDevice.kind, selectedDevice.integration) === 'camera'
          ? (
            <CameraDeviceDetail
              key={`camera:${selectedDevice.id}`}
              ref={detailRef}
              cameraId={selectedDevice.id}
              serverId={selectedDevice.containerId
                || (selectedDevice.instanceAppId
                  ? cameraServerFor({
                      integration: selectedDevice.integration,
                      appId: selectedDevice.instanceAppId,
                    })?.serverId ?? ''
                  : '')}
              onSaved={async () => {
                await Promise.all([
                  refreshDevice(selectedDevice.id),
                  dispatch(fetchCameraState(selectedDevice.id)).unwrap().catch(() => undefined),
                ])
              }}
              onRemoved={async () => { removeFromList(selectedDevice.id) }}
            />
          )
          : (
            <GenericDeviceForm
              key={`device:${selectedDevice.kind}:${selectedDevice.id}`}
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
        : tree.instance
          ? selectedInstance && selectedIntegration
            ? (
              <InstanceDetail
                key={`instance:${selectedInstance.appId}`}
                ref={detailRef}
                integration={selectedIntegration}
                instance={selectedInstance}
                deploymentNodes={deploymentNodes}
                onChanged={(next) => putInstance(selectedIntegration.id, next)}
                onDeleted={() => {
                  dropInstance(selectedIntegration.id, selectedInstance.appId)
                  applyTarget({ editor: null, tree: [{ type: 'selectInstance', instance: null }] })
                }}
              />
            )
            : (
              <Hint text={t('devices.instance.missing')} />
            )
          : tree.group.kind === 'integration'
            ? <Hint text={t('devices.tree.groupHint')} />
            : (
              <Box sx={{ flex: 1, minHeight: 0, overflowY: 'auto', p: 2 }}>
                <Stack spacing={1.5}>
                  {(loading || treeLoading) && <CircularProgress size={24} />}
                  {treeError && <Alert severity="error">{treeError}</Alert>}
                  {listError && <Alert severity="error" onClose={() => setListError(null)}>{listError}</Alert>}
                  {!loading && !treeLoading && !treeError && !listError && !tree.deviceId && (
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
          <Tooltip title={t('devices.refresh')}>
            <span>
              <IconButton
                size="small"
                aria-label={t('devices.refresh')}
                onClick={() => void refreshAll()}
                disabled={loading || treeLoading}
              >
                <RefreshIcon fontSize="small" />
              </IconButton>
            </span>
          </Tooltip>
          <Tooltip title={t('cameraControl.discoverDevices')}>
            <span>
              <IconButton
                size="small"
                aria-label={t('cameraControl.discoverDevices')}
                onClick={() => setDiscoveryOpen(true)}
              >
                <RadarIcon fontSize="small" />
              </IconButton>
            </span>
          </Tooltip>
        </>
      )}
      list={(
        <>
          {treeError && <Alert severity="error" sx={{ m: 1 }}>{treeError}</Alert>}
          {list}
        </>
      )}
    >
      {detail}

      {createFor && (
        <CreateInstanceDialog
          key={createFor.id}
          open
          integration={createFor}
          instances={instancesByIntegration[createFor.id] ?? []}
          deploymentNodes={deploymentNodes}
          onClose={() => setCreateFor(null)}
          onCreated={(created: IntegrationInstanceDto) => {
            putInstance(createFor.id, created)
            void switchTo({
              editor: null,
              tree: [
                { type: 'selectGroup', group: { kind: 'integration', integration: createFor.id } },
                {
                  type: 'selectInstance',
                  instance: { integration: createFor.id, appId: created.appId },
                },
              ],
            })
            setCreateFor(null)
          }}
        />
      )}

      <Menu
        anchorEl={deviceMenu?.anchor}
        open={!!deviceMenu}
        onClose={() => setDeviceMenu(null)}
      >
        {(deviceMenu?.integration.kinds ?? []).map((kind) => (
          <MenuItem
            key={`${kind.kind}:${kind.integration}`}
            onClick={() => createDevice(kind)}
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
        onAdded={refreshAll}
        defaultServerId={radarServerId}
      />
    </MasterDetailLayout>
  )
}

function Hint({ text }: { text: string }) {
  return (
    <Box sx={{ flex: 1, minHeight: 0, overflowY: 'auto', p: 2 }}>
      <Typography variant="body2" color="text.secondary">{text}</Typography>
    </Box>
  )
}
