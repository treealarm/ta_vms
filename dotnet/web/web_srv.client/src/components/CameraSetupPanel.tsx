import { useEffect, useState } from 'react'
import { Alert, Box, Button, Divider, FormControlLabel, MenuItem, Stack, Switch, Tab, Tabs, TextField, Typography } from '@mui/material'
import { useTranslation } from 'react-i18next'
import { useAppDispatch, useAppSelector } from '../store'
import { addCamera, changeCameraParent, fetchCameraState, removeCamera } from '../store/liveSlice'
import { setCameraStorages } from '../store/storageSlice'
import { setCameraSchedules } from '../store/scheduleSlice'
import type { CameraSetupDto, CameraStorageAssignmentDto } from '../dto/dtos'
import CameraStoragesControl from './CameraStoragesControl'
import CameraSchedulesControl from './CameraSchedulesControl'
import CameraDetectionsSection from './CameraDetectionsSection'
import CameraCalibrationSection from './CameraCalibrationSection'
import CameraTrackingSection from './CameraTrackingSection'
import CameraSlaveBindingSection from './CameraSlaveBindingSection'
import DeviceIoSection from './DeviceIoSection'
import PasswordField from './PasswordField'
import CameraStream from './CameraStream'
import CameraStreamsSection from './cameras/CameraStreamsSection'
import DetailToolbar from './settings/DetailToolbar'
import FieldHint from './settings/FieldHint'
import { useConfirm } from './settings/confirmContext'
import { usePanelAction } from './settings/usePanelAction'
import { useDirtyGuard } from './settings/useDirtyGuard'
import type { ApplyIfDirtyHandle } from './settings/useDirtyGuard'
import { errorText, responseErrorText } from '../api/requestJson'

type Props = {
  ref?: React.Ref<ApplyIfDirtyHandle>
  cameraId: string  // '' = new camera
  serverId: string  // pre-selected server
  onSaved: (createdCameraId?: string) => Promise<void>
  onRemoved: () => Promise<void>
}

export default function CameraSetupPanel({ ref, cameraId: initialCameraId, serverId: initialServerId, onSaved, onRemoved }: Props) {
  const dispatch = useAppDispatch()
  const { t } = useTranslation()
  const confirm = useConfirm()
  const { busy, error, clearError, run } = usePanelAction()
  const servers = useAppSelector((state) => state.live.servers)
  const mtxServers = useAppSelector((state) => state.mediaMtx.servers)
  const allStorages = useAppSelector((state) => state.storage.storages)
  const camerasMap = useAppSelector((state) => state.live.cameraStatesById)
  const existing = camerasMap[initialCameraId]
  const isNew = initialCameraId === ''

  // The registry can open a camera whose live state has not loaded yet (a deep link, or a row
  // created on this page); the panel reads that state for its streams and previews.
  useEffect(() => {
    if (!isNew && !existing) {
      void dispatch(fetchCameraState(initialCameraId)).unwrap().catch(() => undefined)
    }
  }, [dispatch, initialCameraId, isNew, existing])

  const [cameraId] = useState(() => isNew ? crypto.randomUUID() : initialCameraId)
  const [name, setName] = useState(existing?.name ?? '')
  const [serverId, setServerId] = useState(initialServerId)
  // A new camera is left to VmsCfg, which picks its node's own MediaMTX when there is one.
  const [mediaMtxServerId, setMediaMtxServerId] = useState(isNew ? '' : (existing?.mediaMtxServerId ?? ''))
  const [user, setUser] = useState(existing?.cred?.user ?? '')
  const [pass, setPass] = useState(existing?.cred?.pass ?? '')
  const [ip, setIp] = useState(existing?.onvifConn?.ip ?? '')
  const [port, setPort] = useState(isNew ? 80 : (existing?.onvifConn?.port ?? 0))
  const [disabled, setDisabled] = useState(existing?.enabled === false)
  const [edgeBackfillStream, setEdgeBackfillStream] = useState(existing?.edgeBackfillStream ?? '')
  const [roiTranscode, setRoiTranscode] = useState(existing?.roiTranscode === true)
  const [onvifMetadataDisabled, setOnvifMetadataDisabled] = useState(existing?.onvifMetadataDisabled === true)
  const [hasTelemetry, setHasTelemetry] = useState(existing?.hasTelemetry === true)
  const [geoFromDevice, setGeoFromDevice] = useState(existing?.geoFromDevice === true)
  // On for a new camera, and on unless the administrator turned it off: a camera without a ground
  // calibration produces no track, so the default is silent until it can contribute something.
  const [storeTracks, setStoreTracks] = useState(isNew || (existing?.storeTracks ?? true))
  // Percent in the field, fraction on the wire: the API speaks 0..1, operators do not.
  const pctOf = (v: number | undefined, fallback: number) =>
    String(Math.round((v ?? fallback) * 1000) / 10)
  const [roiDelayHours, setRoiDelayHours] = useState(String(existing?.roiDelayHours ?? 0))
  const [roiMinCoverage, setRoiMinCoverage] = useState(pctOf(existing?.roiMinCoverage, 0))
  const [roiMaxCoverage, setRoiMaxCoverage] = useState(pctOf(existing?.roiMaxCoverage, 1))
  type Tab = 'main' | 'advanced' | 'devices' | 'detections' | 'tracking' | 'calibration' | 'binding' | 'streams'
  const [tab, setTab] = useState<Tab>('main')
  // The settings column always fills whatever the camera list and the preview leave; what varies
  // is how each tab uses that space. The survey takes all of it — it lays two live pictures side
  // by side. The main and advanced forms flow into as many columns as fit. Tracking and calibration
  // are a priority list and a button wizard, where a row stretched across the whole panel puts its
  // controls a mouse-journey away from its label, so they stop at a comfortable reading width.
  const readingWidth = 640

  // A camera without telemetry has no tracking, calibration or binding tab: it shows the main one
  // instead, rather than an empty panel. Derived, so no effect writes the selection back.
  const shownTab: Tab = !hasTelemetry && (tab === 'tracking' || tab === 'calibration' || tab === 'binding')
    ? 'main'
    : tab
  const [pendingStorages, setPendingStorages] = useState<CameraStorageAssignmentDto[]>([])
  const [pendingSchedules, setPendingSchedules] = useState<string[]>([])
  type MoveNotice = {
    moveId: string
    fromServerId: string
    toServerId: string
    phase: string
    detail: string
  }
  const [move, setMove] = useState<MoveNotice | null>(null)

  const refreshMove = async (): Promise<MoveNotice | null> => {
    if (isNew) return null
    try {
      const response = await fetch(`/api/live/cameras/${encodeURIComponent(initialCameraId)}/move`)
      if (!response.ok) {
        setMove(null)
        return null
      }
      const m = await response.json() as MoveNotice
      if (m.phase === 'preparing' || m.phase === 'stopping_old' || m.phase === 'failed') {
        setMove(m)
        return m
      }
      setMove(null)
      if (m.phase === 'completed' || m.phase === 'cancelled') {
        const server = m.phase === 'completed' ? m.toServerId : m.fromServerId
        setServerId(server)
        setSnap((s) => ({ ...s, serverId: server }))
        await dispatch(fetchCameraState(initialCameraId)).unwrap().catch(() => undefined)
      }
      return m
    } catch {
      return null
    }
  }

  useEffect(() => {
    void refreshMove()
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [initialCameraId])

  useEffect(() => {
    if (!move || move.phase === 'failed') return
    const timer = window.setInterval(() => { void refreshMove() }, 5000)
    return () => window.clearInterval(timer)
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [move?.moveId, move?.phase])

  const setNonNegativeNumber = (raw: string, setter: (n: number) => void) => {
    const value = Number(raw)
    if (!Number.isNaN(value)) setter(Math.max(0, value))
  }

  // Pre-populate pending storage with the first available storage, once it has loaded — while
  // rendering, so the first paint of a new camera already shows it.
  const firstStorageId = allStorages[0]?.storageId ?? ''
  const [prefilledStorage, setPrefilledStorage] = useState('')
  if (isNew && firstStorageId && firstStorageId !== prefilledStorage) {
    setPrefilledStorage(firstStorageId)
    if (pendingStorages.length === 0)
      setPendingStorages([{ cameraId: '', storageId: firstStorageId, priority: 0 }])
  }

  // Snapshot of the saved state — used for dirty detection and Cancel
  const [snap, setSnap] = useState({
    name: existing?.name ?? '',
    serverId: initialServerId,
    mediaMtxServerId: existing?.mediaMtxServerId ?? '',
    user: existing?.cred?.user ?? '',
    pass: existing?.cred?.pass ?? '',
    ip: existing?.onvifConn?.ip ?? '',
    port: existing?.onvifConn?.port ?? 0,
    disabled: existing?.enabled === false,
    edgeBackfillStream: existing?.edgeBackfillStream ?? '',
    roiTranscode: existing?.roiTranscode === true,
    onvifMetadataDisabled: existing?.onvifMetadataDisabled === true,
    hasTelemetry: existing?.hasTelemetry === true,
    geoFromDevice: existing?.geoFromDevice === true,
    storeTracks: isNew || (existing?.storeTracks ?? true),
    roiDelayHours: String(existing?.roiDelayHours ?? 0),
    roiMinCoverage: pctOf(existing?.roiMinCoverage, 0),
    roiMaxCoverage: pctOf(existing?.roiMaxCoverage, 1),
  })

  const selectedNode = servers.find((s) => s.serverId === serverId)
  const nodeDefaultMediaMtxId = selectedNode?.mediaMtxServerId ?? ''
  const allowedMtxServers = mtxServers.filter((s) =>
    !s.serverId || s.serverId === serverId || s.id === mediaMtxServerId)
  const explicitMtxServer = mtxServers.find((s) => s.id === mediaMtxServerId)
  const nodeDefaultMtxServer = allowedMtxServers.find((s) => s.id === nodeDefaultMediaMtxId)
  const savedEffectiveMtxServer = !isNew && serverId === existing?.serverId
    ? mtxServers.find((s) => s.id === existing?.effectiveMediaMtxServerId)
    : undefined
  const effectiveMtxServer = mediaMtxServerId
    ? explicitMtxServer
    : (nodeDefaultMtxServer ?? savedEffectiveMtxServer)
  const mediaMtxResultText = mediaMtxServerId
    ? (explicitMtxServer
        ? t('cameras.mediaMtxResultOverride', { name: explicitMtxServer.name, host: explicitMtxServer.host })
        : t('cameras.mediaMtxResultUnknown'))
    : (effectiveMtxServer
        ? t('cameras.mediaMtxResultInherited', { node: serverId, name: effectiveMtxServer.name, host: effectiveMtxServer.host })
        : t('cameras.mediaMtxResultNone', { node: serverId }))
  const mediaMtxHint = `${mediaMtxResultText} ${t('cameras.mediaMtxNetworkNote')}`

  const dirty = !isNew && (
    name !== snap.name
    || serverId !== snap.serverId
    || mediaMtxServerId !== snap.mediaMtxServerId
    || user !== snap.user
    || pass !== snap.pass
    || ip !== snap.ip
    || port !== snap.port
    || disabled !== snap.disabled
    || edgeBackfillStream !== snap.edgeBackfillStream
    || roiTranscode !== snap.roiTranscode
    || onvifMetadataDisabled !== snap.onvifMetadataDisabled
    || hasTelemetry !== snap.hasTelemetry
    || geoFromDevice !== snap.geoFromDevice
    || storeTracks !== snap.storeTracks
    || roiDelayHours !== snap.roiDelayHours
    || roiMinCoverage !== snap.roiMinCoverage
    || roiMaxCoverage !== snap.roiMaxCoverage
  )

  // Which of this camera's streams the camera itself records onto its storage. Empty = the feature
  // is off. Camera-level and single-valued because the card holds one archive, and which stream
  // goes into it is chosen in the camera, not here.
  const cameraStreams = existing?.streams ?? []

  // WebRTC streams available for preview
  const webRtcStreams = (existing?.streams ?? []).filter((s) => s.webRtc)

  const buildPayload = (): CameraSetupDto => ({
    cameraId: isNew ? cameraId : initialCameraId,
    name,
    serverId,
    recordingMode: existing?.recordingMode ?? 'off',
    webRtc: existing?.webRtc ?? false,
    path: existing?.path ?? '',
    streams: existing?.streams ?? [],
    cred: user || pass ? { user, pass } : undefined,
    onvifConn: ip ? { ip, port } : undefined,
    mediaMtxServerId: mediaMtxServerId || undefined,
    enabled: !disabled,
    edgeBackfillStream,
    roiTranscode,
    onvifMetadataDisabled,
    hasTelemetry,
    geoFromDevice,
    storeTracks,
    // Kept as text while editing so a half-typed "0." is not thrown away.
    roiDelayHours: Number(roiDelayHours) || 0,
    roiMinCoverage: (Number(roiMinCoverage) || 0) / 100,
    roiMaxCoverage: (Number(roiMaxCoverage) || 0) / 100,
  })

  const applyInternal = async (): Promise<boolean> => {
    if (isNew) {
      // A camera without a node has nowhere to run; the tree's create path always supplies one.
      if (!name.trim() || !serverId) return true
      return run(async () => {
        const payload = buildPayload()
        await dispatch(addCamera(payload)).unwrap()
        // Creating a camera is a chain, and every step that writes configuration is checked: a
        // camera saved without its storages or schedules is a stated partial state, not a success.
        // There is no rollback — deleting the camera would throw away what the operator typed,
        // and VmsCfg has no transaction across these calls. Re-applying is safe: the form's
        // cameraId is stable, so addCamera upserts the same camera and the assignments overwrite.
        if (pendingStorages.length > 0) {
          const withId = pendingStorages.map((a, i) => ({ ...a, cameraId: payload.cameraId, priority: i }))
          try {
            await dispatch(setCameraStorages({ cameraId: payload.cameraId, assignments: withId })).unwrap()
          } catch (e) {
            throw new Error(t('cameras.storageAssignFailed', { error: errorText(e) }))
          }
        }
        if (pendingSchedules.length > 0) {
          try {
            await dispatch(setCameraSchedules({ cameraId: payload.cameraId, scheduleIds: pendingSchedules })).unwrap()
          } catch (e) {
            throw new Error(t('cameras.schedulesAssignFailed', { error: errorText(e) }))
          }
        }
        // The list refresh is not part of the save: its refusal must not read as one.
        await onSaved(payload.cameraId).catch(() => undefined)
      })
    }
    if (!dirty) return true
    return run(async () => {
      const payload = buildPayload()
      const serverChanged = existing && serverId !== existing.serverId
      const action = serverChanged ? changeCameraParent : addCamera
      const response = await dispatch(action(payload)).unwrap()
      setSnap({ name, serverId, mediaMtxServerId, user, pass, ip, port, disabled, edgeBackfillStream, roiTranscode, onvifMetadataDisabled, hasTelemetry, geoFromDevice, storeTracks, roiDelayHours, roiMinCoverage, roiMaxCoverage })
      if (serverChanged) {
        const [moveId, phase] = (response?.message ?? '').trim().split(/\s+/)
        if (moveId) {
          setMove({
            moveId,
            fromServerId: existing?.serverId ?? '',
            toServerId: serverId,
            phase: phase || 'stopping_old',
            detail: '',
          })
        }
      }
      // Same: refreshing the saved state is an update, not part of the save.
      await dispatch(fetchCameraState(initialCameraId)).unwrap().catch(() => undefined)
    })
  }

  const handleApply = async (e: React.FormEvent) => {
    e.preventDefault()
    const ok = await applyInternal()
    if (ok && !isNew) await onSaved()
  }

  const cancelMove = async () => {
    if (!move) return
    await run(async () => {
      const response = await fetch(
        `/api/live/camera-moves/${encodeURIComponent(move.moveId)}/cancel`,
        { method: 'POST' })
      if (!response.ok) {
        throw new Error(await responseErrorText(response))
      }
      const from = move.fromServerId
      setMove(null)
      setServerId(from)
      setSnap((s) => ({ ...s, serverId: from }))
      await dispatch(fetchCameraState(initialCameraId)).unwrap().catch(() => undefined)
    })
  }

  const handleCancel = () => {
    setName(snap.name)
    setServerId(snap.serverId)
    setMediaMtxServerId(snap.mediaMtxServerId)
    setUser(snap.user)
    setPass(snap.pass)
    setIp(snap.ip)
    setPort(snap.port)
    setDisabled(snap.disabled)
    // These two were missing, so Cancel used to leave the form dirty.
    setEdgeBackfillStream(snap.edgeBackfillStream)
    setRoiTranscode(snap.roiTranscode)
    setOnvifMetadataDisabled(snap.onvifMetadataDisabled)
    setHasTelemetry(snap.hasTelemetry)
    setGeoFromDevice(snap.geoFromDevice)
    setStoreTracks(snap.storeTracks)
    setRoiDelayHours(snap.roiDelayHours)
    setRoiMinCoverage(snap.roiMinCoverage)
    setRoiMaxCoverage(snap.roiMaxCoverage)
  }

  const handleRemove = async () => {
    const confirmed = await confirm({
      title: t('cameras.trashConfirmTitle', { name: existing?.name || initialCameraId }),
      message: t('cameras.trashConfirmBody'),
    })
    if (!confirmed) return
    await run(async () => {
      await dispatch(removeCamera({ cameraId: initialCameraId })).unwrap()
      await onRemoved()
    })
  }

  // applyIfDirty for the parent (selection/tab switch) + beforeunload warning.
  // For a new form "dirty" means "complete enough to save" — navigation then
  // auto-creates it instead of silently discarding the entered data. A camera needs
  // both a name and a node: without the node there is nowhere to put it.
  useDirtyGuard(ref, isNew ? Boolean(name.trim() && serverId) : dirty, applyInternal)

  return (
    <Box component="form" onSubmit={(e) => void handleApply(e)} sx={{ flex: 1, minHeight: 0, display: 'flex', flexDirection: 'column' }}>
      <DetailToolbar
        title={isNew ? t('cameras.newCamera') : (existing?.name || initialCameraId)}
        subtitle={isNew ? undefined : initialCameraId}
        dirty={isNew ? Boolean(name.trim() && serverId) : dirty}
        applyLabel={isNew ? t('cameras.addCamera') : undefined}
        onCancel={isNew ? undefined : handleCancel}
        onDelete={isNew ? undefined : () => void handleRemove()}
        deleteLabel={t('cameras.trashCamera')}
        busy={busy}
        error={error}
        onDismissError={clearError}
      />

      {move && (
        <Alert
          severity={move.phase === 'failed' ? 'error' : 'info'}
          sx={{ mx: 2, mt: 1 }}
          action={
            <Button color="inherit" size="small" onClick={() => void cancelMove()}>
              {t('cameras.moveCancel')}
            </Button>
          }
        >
          {move.phase === 'failed'
            ? t('cameras.moveFailed', {
                from: move.fromServerId,
                to: move.toServerId,
                phase: move.phase,
                id: move.moveId,
                detail: move.detail,
              })
            : t('cameras.movePending', {
                from: move.fromServerId,
                to: move.toServerId,
                phase: move.phase,
                id: move.moveId,
              })}
        </Alert>
      )}
      <Box sx={{ flex: 1, minHeight: 0, overflowY: 'auto', p: 2 }}>
        <Stack direction="row" spacing={3} alignItems="flex-start">
          {/* Left: the settings themselves, filling whatever the list and the preview leave */}
          <Stack spacing={2} sx={{ flex: 1, minWidth: 0 }}>
            <Tabs
              value={shownTab}
              onChange={(_, v: Tab) => setTab(v)}
              variant="scrollable"
              scrollButtons="auto"
              sx={{ borderBottom: 1, borderColor: 'divider' }}
            >
              <Tab value="main" label={t('cameras.tabMain')} />
              {/* The hardware: the parts this device declares and how each is armed. ONVIF
                  settings keeps the camera's own device configuration (idle state, relay mode);
                  this tab is where the deployment decides what an input means. */}
              {!isNew && <Tab value="devices" label={t('cameras.tabDevices')} />}
              {!isNew && <Tab value="detections" label={t('cameras.tabDetections')} />}
              {/* Three tabs rather than three folds. They were accordions stacked in one tab, which
                  made a single sheet taller than the panel: opening the survey pushed it off the
                  bottom, and its two live pictures had nowhere to be. They are also three separate
                  jobs — what to follow, which way the motor turns, and where a master's ground maps
                  to — done at different times and rarely together. */}
              {!isNew && hasTelemetry && <Tab value="tracking" label={t('cameras.tabTracking')} />}
              {!isNew && hasTelemetry && <Tab value="calibration" label={t('cameras.calibration')} />}
              {!isNew && hasTelemetry && <Tab value="binding" label={t('cameras.tabMaster')} />}
              <Tab value="advanced" label={t('cameras.tabAdvanced')} />
              {!isNew && <Tab value="streams" label={t('cameras.tabStreams')} />}
            </Tabs>

            {shownTab === 'main' && (
            <Box
              sx={{
                display: 'grid',
                // Fields flow into as many columns as the panel is wide enough for, and fall back
                // to one when it is narrow. A single stacked column left most of the panel empty
                // and pushed the rest of the form below the fold — the same complaint the tracking
                // tab had, for the same reason.
                gridTemplateColumns: 'repeat(auto-fill, minmax(300px, 1fr))',
                gap: 2,
                alignItems: 'start',
              }}
            >
            <TextField
              label={t('cameras.cameraName')}
              value={name}
              onChange={(e) => setName(e.target.value)}
              required
              size="small"
            />

            <TextField
              select
              label={t('cameras.server')}
              value={serverId}
              onChange={(e) => {
                const nextNode = e.target.value
                setServerId(nextNode)
                // An explicit server restricted to the previous node must not silently travel to
                // the new node; clear it to inheritance and let the operator choose again.
                const chosen = mtxServers.find((s) => s.id === mediaMtxServerId)
                if (chosen && chosen.serverId && chosen.serverId !== nextNode)
                  setMediaMtxServerId('')
              }}
              size="small"
              required
              error={isNew && Boolean(name.trim()) && !serverId}
              helperText={isNew && Boolean(name.trim()) && !serverId
                ? t('cameras.serverRequired')
                : undefined}
            >
              {servers.map((s) => (
                <MenuItem key={s.serverId} value={s.serverId}>{s.serverId}</MenuItem>
              ))}
            </TextField>

            <TextField
              select
              fullWidth
              label={t('cameras.mediaMtxServer')}
              value={mediaMtxServerId}
              onChange={(e) => setMediaMtxServerId(e.target.value)}
              size="small"
              helperText={mediaMtxHint}
            >
              <MenuItem value="">{t('cameras.mediaMtxInherit')}</MenuItem>
              {/* Its node's own and shared servers; another node's would carry the video across
                  the link between them. The one already assigned stays listed so an operator can
                  see and clear it. */}
              {allowedMtxServers.map((s) => (
                <MenuItem key={s.id} value={s.id}>
                  {s.name} ({s.host}){s.serverId ? '' : ` · ${t('cameras.mediaMtxShared')}`}
                </MenuItem>
              ))}
            </TextField>

            <Stack direction="row" spacing={1}>
              <TextField label={t('cameras.ip')} value={ip} onChange={(e) => setIp(e.target.value)} size="small" sx={{ flex: 1 }} />
              <TextField
                label={t('cameras.port')}
                value={port}
                onChange={(e) => setNonNegativeNumber(e.target.value, setPort)}
                size="small"
                sx={{ width: 100 }}
              />
            </Stack>

            <Stack direction="row" spacing={1} alignItems="center">
              <TextField label={t('common.user')} value={user} onChange={(e) => setUser(e.target.value)} size="small" fullWidth />
              <PasswordField pass={pass} setPass={setPass} />
            </Stack>

            <FormControlLabel
              control={<Switch checked={disabled} onChange={(e) => setDisabled(e.target.checked)} color="warning" />}
              label={t('cameras.disabled')}
            />

            {/* Arming is the object's setting, not the camera's: it is edited where the object is
                selected. The camera's page stays about the hardware. */}
            {!isNew && (
              <>
                <Divider />
                <Typography variant="caption" color="text.secondary">
                  {t('objectSettings.armingElsewhere')}
                </Typography>
              </>
            )}

            <FieldHint hint={t('cameras.hasTelemetryHelper')}>
              <FormControlLabel
                control={<Switch checked={hasTelemetry} onChange={(e) => setHasTelemetry(e.target.checked)} />}
                label={t('cameras.hasTelemetry')}
              />
            </FieldHint>

            <FieldHint hint={t('cameras.geoFromDeviceHelper')}>
              <FormControlLabel
                control={<Switch checked={geoFromDevice} onChange={(e) => setGeoFromDevice(e.target.checked)} />}
                label={t('cameras.geoFromDevice')}
              />
            </FieldHint>

            <FieldHint hint={t('cameras.storeTracksHelper')}>
              <FormControlLabel
                control={<Switch checked={storeTracks} onChange={(e) => setStoreTracks(e.target.checked)} />}
                label={t('cameras.storeTracks')}
              />
            </FieldHint>
            {isNew
              ? <CameraStoragesControl value={pendingStorages} onChange={setPendingStorages} />
              : <CameraStoragesControl cameraId={initialCameraId} />
            }

            {isNew
              ? <CameraSchedulesControl value={pendingSchedules} onChange={setPendingSchedules} />
              : <CameraSchedulesControl cameraId={initialCameraId} />
            }
            </Box>
            )}

            {shownTab === 'devices' && !isNew && (
              <DeviceIoSection cameraId={initialCameraId} />
            )}

            {shownTab === 'detections' && !isNew && (
            <CameraDetectionsSection
              cameraId={initialCameraId}
              onvifMetadataDisabled={onvifMetadataDisabled}
              setOnvifMetadataDisabled={setOnvifMetadataDisabled}
            />
            )}

            {shownTab === 'tracking' && !isNew && hasTelemetry && (
              <Box sx={{ maxWidth: readingWidth }}>
                <CameraTrackingSection cameraId={initialCameraId} />
              </Box>
            )}

            {shownTab === 'calibration' && !isNew && hasTelemetry && (
              <Box sx={{ maxWidth: readingWidth }}>
                <CameraCalibrationSection
                  cameraId={initialCameraId}
                  hasTelemetry={hasTelemetry}
                />
              </Box>
            )}

            {/* Uncapped: this one lays two live pictures out side by side and wants the room. */}
            {shownTab === 'binding' && !isNew && hasTelemetry && (
              <CameraSlaveBindingSection
                cameraId={initialCameraId}
                profileToken={existing?.streams?.[0]?.profileToken ?? ''}
                slaveWhepUrl={webRtcStreams.find((st) => st.whepUrl)?.whepUrl}
                slaveStunUrl={existing?.effectiveWebrtcStunUrl}
              />
            )}

            {shownTab === 'advanced' && (
            <Box
              sx={{
                display: 'grid',
                // Fields flow into as many columns as the panel is wide enough for, and fall back
                // to one when it is narrow. A single stacked column left most of the panel empty
                // and pushed the rest of the form below the fold — the same complaint the tracking
                // tab had, for the same reason.
                gridTemplateColumns: 'repeat(auto-fill, minmax(320px, 1fr))',
                gap: 2,
                alignItems: 'start',
              }}
            >
              <FieldHint hint={t('cameras.roiTranscodeHint')}>
                <FormControlLabel
                  control={<Switch checked={roiTranscode} onChange={(e) => setRoiTranscode(e.target.checked)} />}
                  label={t('cameras.roiTranscode')}
                />
              </FieldHint>
              {roiTranscode && (
                <FieldHint hint={t('cameras.roiDelayHoursHint')}>
                  <TextField
                    label={t('cameras.roiDelayHours')}
                    type="number"
                    size="small"
                    fullWidth
                    value={roiDelayHours}
                    onChange={(e) => setRoiDelayHours(e.target.value)}
                    slotProps={{ htmlInput: { min: 0, step: 0.5 } }}
                  />
                </FieldHint>
              )}
              {roiTranscode && (
                <FieldHint hint={t('cameras.roiCoverageHint')}>
                  <Stack direction="row" spacing={1}>
                    <TextField
                      label={t('cameras.roiMinCoverage')}
                      type="number"
                      size="small"
                      fullWidth
                      value={roiMinCoverage}
                      onChange={(e) => setRoiMinCoverage(e.target.value)}
                      slotProps={{ htmlInput: { min: 0, max: 100, step: 1 } }}
                    />
                    <TextField
                      label={t('cameras.roiMaxCoverage')}
                      type="number"
                      size="small"
                      fullWidth
                      value={roiMaxCoverage}
                      onChange={(e) => setRoiMaxCoverage(e.target.value)}
                      slotProps={{ htmlInput: { min: 0, max: 100, step: 1 } }}
                    />
                  </Stack>
                </FieldHint>
              )}

              {/* One stream, chosen here, because the camera's storage holds a single archive and
                  ONVIF does not report which stream went into it. */}
              {cameraStreams.length > 0 && (
                <FieldHint hint={t('cameras.edgeBackfillHint')}>
                  <TextField
                    select
                    size="small"
                    fullWidth
                    label={t('cameras.edgeBackfill')}
                    value={cameraStreams.some((s) => s.streamName === edgeBackfillStream) ? edgeBackfillStream : ''}
                    onChange={(e) => setEdgeBackfillStream(e.target.value)}
                  >
                    <MenuItem value="">{t('cameras.edgeBackfillOff')}</MenuItem>
                    {cameraStreams.map((s) => (
                      <MenuItem key={s.streamName} value={s.streamName}>{s.streamName}</MenuItem>
                    ))}
                  </TextField>
                </FieldHint>
              )}
            </Box>
            )}

            {shownTab === 'streams' && !isNew && existing && (
              <CameraStreamsSection
                cameraId={initialCameraId}
                camera={existing}
                onSaved={onSaved}
              />
            )}
          </Stack>

          {/* Right: live previews column. Hidden on the survey tab, which shows this camera's
              picture itself, beside its master's — a third copy of the same stream would only take
              room away from the two that are being worked with. */}
          {!isNew && shownTab !== 'binding' && webRtcStreams.length > 0 && (
            <Stack spacing={1.5} sx={{ width: 280, flexShrink: 0 }}>
              {webRtcStreams.filter((s) => s.whepUrl).map((s) => (
                <Box key={s.streamName}>
                  <Typography variant="caption" color="text.secondary" display="block" gutterBottom>
                    {t('cameras.livePreview', { stream: s.streamName })}
                  </Typography>
                  <CameraStream whepUrl={s.whepUrl!} stunUrl={existing?.effectiveWebrtcStunUrl} />
                </Box>
              ))}
            </Stack>
          )}
        </Stack>
      </Box>
    </Box>
  )
}
