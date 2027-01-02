import { useEffect, useRef, useState } from 'react'
import {
  Alert, Box, Button, Chip, Dialog, DialogActions, DialogContent, DialogContentText, DialogTitle,
  FormControlLabel, List, MenuItem, Stack, Switch, TextField, Typography,
} from '@mui/material'
import { useTranslation } from 'react-i18next'
import { useAppDispatch, useAppSelector } from '../store'
import {
  backupExecutorKey, backupTargetKey, deploymentView, downloadNodePackage, loadBackup, loadDeployment,
  loadNodeBackup, loadNodes, removeNode, saveBackup, saveNodeBackup, setEnrollmentOpen,
  setNodeMediaMtxServer,
} from '../store/deploymentSlice'
import { loadMediaMtxServers } from '../store/mediaMtxSlice'
import type { DeploymentNodeDto } from '../dto/dtos'
import { nodeConfigExecutionErrors, nodeConfigLag } from '../utils/nodeConfigState'
import DemoControl from './DemoControl'
import DetailToolbar from './settings/DetailToolbar'
import MasterDetailLayout from './settings/MasterDetailLayout'
import SettingsListItem from './settings/SettingsListItem'
import type { ApplyIfDirtyHandle } from './settings/useDirtyGuard'
import { useMasterDetailSelection } from './settings/useMasterDetailSelection'

function StatusAlert() {
  const status = useAppSelector((s) => s.deployment.status)
  if (status === 'Ready') return null
  return <Alert severity={status.startsWith('Error') ? 'error' : 'success'}>{status}</Alert>
}

function NodeDetail({ node, onRemoved }: { node: DeploymentNodeDto; onRemoved: () => void }) {
  const dispatch = useAppDispatch()
  const { t } = useTranslation()
  const isBusy = useAppSelector((s) => s.deployment.isBusy)
  const mtxServers = useAppSelector((s) => s.mediaMtx.servers)
  const initialDefault = node.mediaMtxServerId ?? ''
  const [defaultMediaMtxId, setDefaultMediaMtxId] = useState(initialDefault)
  const [savedDefaultMtxId, setSavedDefaultMtxId] = useState(initialDefault)
  const nodeBackup = useAppSelector((s) => s.deployment.nodeBackups[node.serverId])
  const nodeBackupStatus = useAppSelector((s) => s.deployment.nodeBackupStatus[node.serverId])
  const nodeBackupError = useAppSelector((s) => s.deployment.nodeBackupError[node.serverId])
  const [backupEnabled, setBackupEnabled] = useState(false)
  const [backupPeriod, setBackupPeriod] = useState('7')
  const [backupTarget, setBackupTarget] = useState('')
  const [savedBackup, setSavedBackup] = useState({ enabled: false, periodDays: 7, targetPath: '' })

  useEffect(() => {
    const next = node.mediaMtxServerId ?? ''
    setDefaultMediaMtxId(next)
    setSavedDefaultMtxId(next)
  }, [node.serverId, node.mediaMtxServerId])

  useEffect(() => {
    void dispatch(loadNodeBackup(node.serverId))
  }, [dispatch, node.serverId])

  const backupInitialized = useRef<string | null>(null)
  useEffect(() => {
    if (!nodeBackup || backupInitialized.current === node.serverId) return
    backupInitialized.current = node.serverId
    const snapshot = {
      enabled: nodeBackup.enabled,
      periodDays: nodeBackup.periodDays,
      targetPath: nodeBackup.targetPath,
    }
    setSavedBackup(snapshot)
    setBackupEnabled(snapshot.enabled)
    setBackupPeriod(String(snapshot.periodDays))
    setBackupTarget(snapshot.targetPath)
  }, [nodeBackup, node.serverId])

  const allowedMtx = mtxServers.filter((s) =>
    !s.serverId || s.serverId === node.serverId
    || s.id === savedDefaultMtxId || s.id === defaultMediaMtxId)
  const selectedMtx = mtxServers.find((s) => s.id === defaultMediaMtxId)
  const backupPeriodNumber = Number(backupPeriod)
  const backupPeriodValid = Number.isInteger(backupPeriodNumber)
    && backupPeriodNumber >= 1 && backupPeriodNumber <= 365
  const backupDirty = backupEnabled !== savedBackup.enabled
    || backupPeriod.trim() !== String(savedBackup.periodDays)
    || backupTarget.trim() !== savedBackup.targetPath
  const dirty = defaultMediaMtxId !== savedDefaultMtxId || (backupDirty && backupPeriodValid)

  const lag = nodeConfigLag(node)
  const configLag = lag.kind === 'unknown'
    ? t('deployment.configLagUnknown')
    : lag.kind === 'behind'
      ? t('deployment.configLagBehind', { applied: lag.applied, authority: lag.authority })
      : lag.kind === 'unconfirmed'
        ? t('deployment.configLagUnconfirmed', { applied: lag.applied })
        : lag.kind === 'consumersBehind'
          ? t('deployment.configLagConsumers', { confirmed: lag.confirmed, applied: lag.applied })
          : t('deployment.configLagSynced', { generation: lag.generation })
  const executionErrors = nodeConfigExecutionErrors(node)

  const handleSaveDefault = async () => {
    if (defaultMediaMtxId !== savedDefaultMtxId) {
      const result = await dispatch(setNodeMediaMtxServer({
        serverId: node.serverId,
        mediaMtxServerId: defaultMediaMtxId,
      }))
      if (setNodeMediaMtxServer.rejected.match(result)) return
      setSavedDefaultMtxId(defaultMediaMtxId)
    }
    if (backupDirty && backupPeriodValid) {
      const result = await dispatch(saveNodeBackup({
        serverId: node.serverId,
        enabled: backupEnabled,
        periodDays: backupPeriodNumber,
        targetPath: backupTarget.trim(),
      }))
      if (saveNodeBackup.rejected.match(result)) return
      setSavedBackup({
        enabled: backupEnabled,
        periodDays: backupPeriodNumber,
        targetPath: backupTarget.trim(),
      })
    }
    await dispatch(loadNodes())
    await dispatch(loadNodeBackup(node.serverId))
  }

  const handleCancel = () => {
    setDefaultMediaMtxId(savedDefaultMtxId)
    setBackupEnabled(savedBackup.enabled)
    setBackupPeriod(String(savedBackup.periodDays))
    setBackupTarget(savedBackup.targetPath)
  }

  const handleRemove = async () => {
    const result = await dispatch(removeNode(node.serverId))
    // A refusal keeps the node on screen, with VmsCfg's reason above it.
    if (removeNode.rejected.match(result)) return
    await dispatch(loadNodes())
    onRemoved()
  }

  const row = (label: string, value: React.ReactNode) => (
    <Stack direction="row" spacing={2}>
      <Typography variant="body2" color="text.secondary" sx={{ width: 140, flexShrink: 0 }}>{label}</Typography>
      <Typography variant="body2" component="div">{value}</Typography>
    </Stack>
  )

  return (
    <Box sx={{ flex: 1, minHeight: 0, display: 'flex', flexDirection: 'column' }}>
      <DetailToolbar
        title={node.name}
        subtitle={node.serverId}
        dirty={dirty}
        busy={isBusy}
        onApply={() => void handleSaveDefault()}
        onCancel={handleCancel}
        onDelete={node.configured ? undefined : () => void handleRemove()}
        deleteLabel={t('deployment.removeNode')}
        extra={<Chip size="small" label={node.status} color={node.status === 'online' ? 'success' : 'default'} />}
      />
      <Box sx={{ flex: 1, minHeight: 0, overflowY: 'auto', p: 2 }}>
        <Stack spacing={1.5} sx={{ maxWidth: 520 }}>
          <StatusAlert />
          {row(t('deployment.serverId'), node.serverId)}
          {row(t('deployment.address'), node.address || '—')}
          {row(t('deployment.state'), node.status)}
          {/* Status is not freshness: a status of online/offline says nothing about when the
              heartbeat was last seen. Until heartbeats carry a timestamp (plan 47g) freshness is
              honestly unknown, never a copy of the status. */}
          {row(t('deployment.freshness'), t('deployment.freshnessUnknown'))}
          {row(t('deployment.configState'), node.configStatus || '—')}
          {row(t('deployment.configLag'), configLag)}
          {row(
            t('deployment.configAppliedAt'),
            node.configAppliedAt ? new Date(node.configAppliedAt).toLocaleString() : '—',
          )}
          {row(
            t('deployment.runtimeActivation'),
            node.runtimeActivatedAt
              ? t('deployment.runtimeActivationValue', {
                time: new Date(node.runtimeActivatedAt).toLocaleString(),
                reason: node.runtimeActivationReason || '—',
                mode: node.runtimeEffectiveMode || '—',
              })
              : t('deployment.runtimeActivationNone'),
          )}
          {row(
            t('deployment.executionErrors'),
            executionErrors.length === 0 ? t('deployment.executionErrorsNone') : '',
          )}
          {executionErrors.length > 0 && (
            <Alert severity="error">
              <Typography variant="body2" sx={{ fontWeight: 500 }}>{t('deployment.executionErrors')}</Typography>
              {executionErrors.map((consumer) => (
                <Typography key={consumer.consumerId} variant="body2">
                  {consumer.consumerId}: {consumer.error}
                </Typography>
              ))}
            </Alert>
          )}
          {node.configDetail && (
            <Alert severity={node.configStatus === 'corrupt' ? 'error' : 'warning'}>
              {node.configDetail}
            </Alert>
          )}
          {row(t('deployment.active'), node.active ? t('deployment.yes') : t('deployment.no'))}
          {row(t('deployment.mediaMtx'), node.mediaMtx ? t('deployment.yes') : t('deployment.no'))}
          <TextField
            select
            label={t('deployment.nodeDefaultMediaMtx')}
            value={defaultMediaMtxId}
            onChange={(e) => setDefaultMediaMtxId(e.target.value)}
            size="small"
            helperText={selectedMtx
              ? t('deployment.nodeDefaultMediaMtxResult', { name: selectedMtx.name, host: selectedMtx.host })
              : t('deployment.nodeDefaultMediaMtxNoneHelper')}
          >
            <MenuItem value="">{t('deployment.nodeDefaultMediaMtxNone')}</MenuItem>
            {allowedMtx.map((s) => (
              <MenuItem key={s.id} value={s.id}>
                {s.name} ({s.host}){s.serverId ? ` · ${s.serverId}` : ` · ${t('deployment.nodeDefaultMediaMtxShared')}`}
              </MenuItem>
            ))}
          </TextField>
          <Typography variant="caption" color="text.secondary">
            {t('deployment.nodeDefaultMediaMtxNetwork')}
          </Typography>
          <Typography variant="subtitle2" sx={{ pt: 1.5 }}>{t('deployment.nodeBackup.title')}</Typography>
          <Typography variant="caption" color="text.secondary">
            {t('deployment.nodeBackup.helper')}
          </Typography>
          {nodeBackupStatus === 'loading' && (
            <Alert severity="info">{t('deployment.loading')}</Alert>
          )}
          {nodeBackupError && (
            <Alert severity="error">{nodeBackupError}</Alert>
          )}
          {nodeBackup && (
            <Stack direction="row" spacing={1} alignItems="center" flexWrap="wrap" useFlexGap>
              <Typography variant="body2">{t('deployment.backup.executor')}:</Typography>
              <Chip
                size="small"
                label={t(`deployment.backup.executorStates.${backupExecutorKey(nodeBackup.executorState)}`)}
                color={nodeBackup.executorState === 'ready' ? 'success'
                  : nodeBackup.executorState === 'error' ? 'error' : 'default'}
              />
              <Typography variant="body2">{t('deployment.backup.targetPath')}:</Typography>
              <Chip
                size="small"
                label={t(`deployment.backup.targetStates.${backupTargetKey(nodeBackup.targetState)}`)}
                color={nodeBackup.targetState === 'verified' ? 'success'
                  : nodeBackup.targetState === 'error' ? 'error' : 'default'}
              />
            </Stack>
          )}
          {nodeBackup?.targetVerifiedPath && (
            <Typography variant="caption" color="text.secondary">
              {t('deployment.nodeBackup.verifiedPath', { path: nodeBackup.targetVerifiedPath })}
            </Typography>
          )}
          {nodeBackup?.targetDetail && (
            <Typography variant="caption" color="error.main">{nodeBackup.targetDetail}</Typography>
          )}
          {nodeBackup?.executorDetail && (
            <Typography variant="caption" color="text.secondary">{nodeBackup.executorDetail}</Typography>
          )}
          <FormControlLabel
            control={<Switch checked={backupEnabled} onChange={(e) => setBackupEnabled(e.target.checked)} />}
            label={t('deployment.backup.enable')}
          />
          <TextField
            label={t('deployment.backup.periodDays')}
            value={backupPeriod}
            size="small"
            type="number"
            inputProps={{ min: 1, max: 365 }}
            error={!backupPeriodValid}
            helperText={t('deployment.backup.periodDaysHelper')}
            onChange={(e) => setBackupPeriod(e.target.value)}
          />
          <TextField
            label={t('deployment.backup.targetPath')}
            value={backupTarget}
            size="small"
            helperText={t('deployment.nodeBackup.targetPathHelper')}
            onChange={(e) => setBackupTarget(e.target.value)}
          />
          {nodeBackup && (
            <Stack spacing={0.25}>
              <Typography variant="caption" color="text.secondary">
                {t('deployment.backup.lastAttempt')}:{' '}
                {nodeBackup.lastPeriodKey
                  ? `${nodeBackup.lastPeriodKey} · ${nodeBackup.lastRunState} · ${
                    nodeBackup.lastRunAt ? new Date(nodeBackup.lastRunAt).toLocaleString() : '—'}`
                  : t('deployment.backup.noAttempt')}
              </Typography>
              {nodeBackup.lastBundlePath && (
                <Typography variant="caption" color="text.secondary">
                  {t('deployment.nodeBackup.bundlePath', { path: nodeBackup.lastBundlePath })}
                </Typography>
              )}
              {nodeBackup.lastError && (
                <Typography variant="caption" color="error.main">
                  {t('deployment.backup.error')}: {nodeBackup.lastError}
                </Typography>
              )}
              {nodeBackup.observedAt && (
                <Typography variant="caption" color="text.secondary">
                  {t('deployment.nodeBackup.observedAt')}: {new Date(nodeBackup.observedAt).toLocaleString()}
                </Typography>
              )}
            </Stack>
          )}
          {!node.configured && row(t('deployment.enrolledAt'), new Date(node.enrolledAt).toLocaleString())}
          {node.configured && <Alert severity="info">{t('deployment.configuredHelper')}</Alert>}
          {!node.configured && (
            <Typography variant="caption" color="text.secondary">{t('deployment.removeHelper')}</Typography>
          )}
        </Stack>
      </Box>
    </Box>
  )
}

function BackupSettingsPanel() {
  const dispatch = useAppDispatch()
  const { t } = useTranslation()
  const backup = useAppSelector((s) => s.deployment.backup)
  const backupStatus = useAppSelector((s) => s.deployment.backupStatus)
  const backupError = useAppSelector((s) => s.deployment.backupError)
  const backupSaveError = useAppSelector((s) => s.deployment.backupSaveError)
  const isBusy = useAppSelector((s) => s.deployment.isBusy)
  const [enabled, setEnabled] = useState(false)
  const [periodDays, setPeriodDays] = useState('7')
  const [targetPath, setTargetPath] = useState('')
  const initialized = useRef(false)

  // The form is initialised once from the loaded settings. A reload after a refused save must
  // not overwrite what the administrator typed (plan 47abc R3).
  useEffect(() => {
    if (!backup || initialized.current) return
    initialized.current = true
    setEnabled(backup.enabled)
    setPeriodDays(String(backup.periodDays))
    setTargetPath(backup.targetPath)
  }, [backup])

  const period = Number(periodDays)
  const valid = Number.isInteger(period) && period >= 1 && period <= 365
  const dirty = backup === null || enabled !== backup.enabled
    || periodDays.trim() !== String(backup.periodDays) || targetPath.trim() !== backup.targetPath

  const handleSave = async () => {
    if (!valid) return
    await dispatch(saveBackup({ enabled, periodDays: period, targetPath: targetPath.trim() }))
    // Reload the status (executor, target verification, last attempt) in either outcome; the form
    // keeps its typed input because it is initialised only once.
    await dispatch(loadBackup())
  }

  const formatTime = (value: string | null | undefined) =>
    value ? new Date(value).toLocaleString() : t('deployment.backup.never')

  const executorKey = backupExecutorKey
  const targetKey = backupTargetKey

  return (
    <Box key="::backup" sx={{ flex: 1, minHeight: 0, display: 'flex', flexDirection: 'column' }}>
      <DetailToolbar
        title={t('deployment.backup.title')}
        subtitle={backup?.targetPath || undefined}
        dirty={dirty && valid}
        busy={isBusy}
        applyLabel={t('deployment.backup.save')}
        onApply={() => void handleSave()}
        error={backupSaveError}
        extra={backup && (
          <Chip
            size="small"
            label={backup.targetVerified ? t('deployment.backup.verified') : t('deployment.backup.notVerified')}
            color={backup.targetVerified ? 'success' : 'default'}
          />
        )}
      />
      <Box sx={{ flex: 1, minHeight: 0, overflowY: 'auto', p: 2 }}>
        <Stack spacing={1.5} sx={{ maxWidth: 520 }}>
          {backupStatus === 'loading' && (
            <Alert severity="info">{t('deployment.loading')}</Alert>
          )}
          {backupStatus === 'error' && (
            <Alert severity="error">{t('deployment.loadError', { error: backupError ?? 'Unknown error' })}</Alert>
          )}
          {backup && (
            <>
              <Typography variant="caption" color="text.secondary">
                {t('deployment.backup.executorHelper')}
              </Typography>
              <Stack direction="row" spacing={1} alignItems="center" flexWrap="wrap" useFlexGap>
                <Typography variant="body2">{t('deployment.backup.executor')}:</Typography>
                <Chip
                  size="small"
                  label={t(`deployment.backup.executorStates.${executorKey(backup.executorState)}`)}
                  color={backup.executorState === 'ready' ? 'success'
                    : backup.executorState === 'error' ? 'error' : 'default'}
                />
                {backup.executorCheckedAt && (
                  <Typography variant="caption" color="text.secondary">
                    {t('deployment.backup.lastChecked')}: {formatTime(backup.executorCheckedAt)}
                  </Typography>
                )}
              </Stack>
              {backup.executorDetail && (
                <Typography variant="caption" color="text.secondary">{backup.executorDetail}</Typography>
              )}
              <Stack direction="row" spacing={1} alignItems="center" flexWrap="wrap" useFlexGap>
                <Typography variant="body2">{t('deployment.backup.targetPath')}:</Typography>
                <Chip
                  size="small"
                  label={t(`deployment.backup.targetStates.${targetKey(backup.targetState)}`)}
                  color={backup.targetState === 'verified' ? 'success'
                    : backup.targetState === 'error' ? 'error' : 'default'}
                />
                {backup.targetCheckedAt && (
                  <Typography variant="caption" color="text.secondary">
                    {t('deployment.backup.lastChecked')}: {formatTime(backup.targetCheckedAt)}
                  </Typography>
                )}
              </Stack>
              {backup.targetDetail && (
                <Typography variant="caption" color="error.main">{backup.targetDetail}</Typography>
              )}
            </>
          )}
          <FormControlLabel
            control={<Switch checked={enabled} onChange={(e) => setEnabled(e.target.checked)} />}
            label={t('deployment.backup.enable')}
          />
          <TextField
            label={t('deployment.backup.periodDays')}
            value={periodDays}
            size="small"
            type="number"
            inputProps={{ min: 1, max: 365 }}
            error={!valid}
            helperText={t('deployment.backup.periodDaysHelper')}
            onChange={(e) => setPeriodDays(e.target.value)}
          />
          <TextField
            label={t('deployment.backup.targetPath')}
            value={targetPath}
            size="small"
            helperText={t('deployment.backup.targetPathHelper')}
            onChange={(e) => setTargetPath(e.target.value)}
          />
          {backup && (
            <Stack spacing={0.25}>
              <Typography variant="caption" color="text.secondary">
                {t('deployment.backup.currentPeriod')}: {backup.currentPeriodKey || '—'}
              </Typography>
              <Typography variant="caption" color="text.secondary">
                {t('deployment.backup.lastSuccess')}:{' '}
                {backup.lastSuccessPeriodKey
                  ? `${backup.lastSuccessPeriodKey} · ${formatTime(backup.lastSuccessAt)} · ${backup.lastSuccessBundlePath ?? ''}`
                  : t('deployment.backup.never')}
              </Typography>
              <Typography variant="caption" color="text.secondary">
                {t('deployment.backup.lastAttempt')}:{' '}
                {backup.lastAttemptPeriodKey
                  ? `${backup.lastAttemptPeriodKey} · ${backup.lastAttemptState ?? ''} · ${formatTime(backup.lastAttemptStartedAt)}`
                  : t('deployment.backup.noAttempt')}
              </Typography>
              {backup.lastAttemptError && (
                <Typography variant="caption" color="error.main">
                  {t('deployment.backup.error')}: {backup.lastAttemptError}
                </Typography>
              )}
            </Stack>
          )}
        </Stack>
      </Box>
    </Box>
  )
}

// "+": a node that cannot reach this web by itself, or is installed with nobody at it, joins with a
// package made here instead.
function NewNodeForm() {
  const dispatch = useAppDispatch()
  const { t } = useTranslation()
  const isBusy = useAppSelector((s) => s.deployment.isBusy)
  const [name, setName] = useState('')
  const [address, setAddress] = useState('')
  const [mediaMtx, setMediaMtx] = useState(true)

  const valid = /^[a-z0-9]([a-z0-9-]*[a-z0-9])?$/.test(name) && name !== 'core'
    && /^\d{1,3}(\.\d{1,3}){3}$/.test(address)

  const handleDownload = async () => {
    const result = await dispatch(downloadNodePackage({ name, address, mediaMtx }))
    if (!downloadNodePackage.rejected.match(result)) await dispatch(loadNodes())
  }

  return (
    <Box sx={{ flex: 1, minHeight: 0, display: 'flex', flexDirection: 'column' }}>
      <DetailToolbar
        title={t('deployment.newNode')}
        dirty={valid}
        busy={isBusy}
        applyLabel={t('deployment.downloadPackage')}
        onApply={() => void handleDownload()}
      />
      <Box sx={{ flex: 1, minHeight: 0, overflowY: 'auto', p: 2 }}>
        <Stack spacing={2} sx={{ maxWidth: 420 }}>
          <StatusAlert />
          <Typography variant="body2" color="text.secondary">{t('deployment.newNodeHelper')}</Typography>
          <TextField label={t('common.name')} value={name} size="small" required
            onChange={(e) => setName(e.target.value.toLowerCase())} helperText={t('deployment.nameHelper')} />
          <TextField label={t('deployment.address')} value={address} size="small" required placeholder="192.168.1.20"
            onChange={(e) => setAddress(e.target.value.trim())} helperText={t('deployment.addressHelper')} />
          <FormControlLabel
            control={<Switch checked={mediaMtx} onChange={(e) => setMediaMtx(e.target.checked)} />}
            label={t('deployment.nodeMediaMtx')}
          />
          <Alert severity="warning">{t('deployment.packageWarning')}</Alert>
        </Stack>
      </Box>
    </Box>
  )
}

// Changes what joining means for every machine, so it belongs to the page, not to a node.
function EnrollmentSwitch() {
  const dispatch = useAppDispatch()
  const { t } = useTranslation()
  const open = useAppSelector((s) => s.deployment.deployment?.enrollmentOpen ?? false)
  const [confirming, setConfirming] = useState(false)

  const apply = async (next: boolean) => {
    const result = await dispatch(setEnrollmentOpen(next))
    if (!setEnrollmentOpen.rejected.match(result)) await dispatch(loadDeployment())
  }

  return (
    <Box sx={{ px: 1 }}>
      <FormControlLabel
        control={(
          <Switch
            checked={open}
            // Opening lets any machine on the network in, so it asks first; closing only narrows.
            onChange={(e) => (e.target.checked ? setConfirming(true) : void apply(false))}
          />
        )}
        label={t('deployment.enrollmentOpen')}
      />
      <Typography variant="caption" color="text.secondary" display="block">
        {open ? t('deployment.enrollmentOpenHelper') : t('deployment.enrollmentClosedHelper')}
      </Typography>

      <Dialog open={confirming} onClose={() => setConfirming(false)}>
        <DialogTitle>{t('deployment.enrollmentConfirm')}</DialogTitle>
        <DialogContent>
          <DialogContentText>{t('deployment.enrollmentOpenWarning')}</DialogContentText>
        </DialogContent>
        <DialogActions>
          <Button onClick={() => setConfirming(false)}>{t('common.cancel')}</Button>
          <Button color="warning" variant="contained" onClick={() => { setConfirming(false); void apply(true) }}>
            {t('common.apply')}
          </Button>
        </DialogActions>
      </Dialog>
    </Box>
  )
}

// What a machine joining checks the core against, and the authority itself for a browser elsewhere to
// trust: the deployment's, not a node's, so it sits with the enrollment switch.
function CertificateAuthority({ fingerprint }: { fingerprint: string }) {
  const { t } = useTranslation()
  return (
    <Box sx={{ px: 1, pt: 1 }}>
      <Typography variant="caption" color="text.secondary" display="block">{t('deployment.caFingerprint')}</Typography>
      <Typography variant="body2" sx={{ fontFamily: 'monospace', wordBreak: 'break-all' }}>{fingerprint}</Typography>
      <Typography variant="caption" color="text.secondary" display="block">{t('deployment.caFingerprintHelper')}</Typography>
      <Button size="small" href="/api/deployment/ca.crt" download>{t('deployment.downloadCa')}</Button>
    </Box>
  )
}

export default function DeploymentPanel({ ref }: { ref?: React.Ref<ApplyIfDirtyHandle> }) {
  const dispatch = useAppDispatch()
  const { t } = useTranslation()
  const state = useAppSelector((s) => s.deployment)
  const { deployment, nodes } = state
  const view = deploymentView(state)
  const [backupOpen, setBackupOpen] = useState(false)
  const backup = state.backup

  // Nothing here is edited in place, so there is no form to apply before switching.
  const { isNew, selected, detailKey, select, selectNew, reset } =
    useMasterDetailSelection(ref, nodes, (n) => n.serverId)

  useEffect(() => {
    void dispatch(loadDeployment())
    void dispatch(loadNodes())
    void dispatch(loadBackup())
    void dispatch(loadMediaMtxServers())
  }, [dispatch])

  const legacyJoin = deployment?.legacyJoin ?? false

  const list = (
    <List dense disablePadding>
      {nodes.map((n) => (
        <SettingsListItem
          key={n.serverId}
          selected={selected?.serverId === n.serverId}
          onClick={() => { setBackupOpen(false); select(n.serverId) }}
          primary={n.name}
          secondary={`${n.address || n.serverId} · ${n.status}${n.active ? '' : ` · ${t('deployment.inactive')}`}`}
        />
      ))}
      {!legacyJoin && deployment && (
        <SettingsListItem
          selected={backupOpen}
          onClick={() => { setBackupOpen(true); reset() }}
          primary={t('deployment.backup.title')}
          secondary={backup?.enabled ? t('deployment.backup.enable') : undefined}
        />
      )}
    </List>
  )

  return (
    <Box sx={{ flex: 1, minHeight: 0, display: 'flex', flexDirection: 'column', gap: 1 }}>
      {deployment && (
        <Stack direction="row" spacing={2} sx={{ px: 1, flexWrap: 'wrap' }}>
          <Typography variant="caption" color="text.secondary">
            {t('deployment.storeId')}: <Box component="span" sx={{ fontFamily: 'monospace' }}>{deployment.siteId || '—'}</Box>
          </Typography>
          <Typography variant="caption" color="text.secondary">
            {t('deployment.roles')}: {deployment.roles?.join(', ') || '—'}
          </Typography>
        </Stack>
      )}
      <MasterDetailLayout
        listTitle={t('deployment.title')}
        onAdd={legacyJoin && deployment?.distributed ? selectNew : undefined}
        addTooltip={t('deployment.addNode')}
        list={list}
        // The demo is content of this installation, not of a node, so it is here on every install;
        // joining and the authority that lets a machine join exist only in the legacy layout.
        footer={(
          <>
            {legacyJoin && (
              <Box sx={{ px: 1 }}>
                <DemoControl />
              </Box>
            )}
            {legacyJoin && deployment?.distributed && <EnrollmentSwitch />}
            {legacyJoin && deployment?.distributed && deployment.caFingerprint && (
              <CertificateAuthority fingerprint={deployment.caFingerprint} />
            )}
          </>
        )}
      >
        <Box key={detailKey} sx={{ flex: 1, minHeight: 0, display: 'flex', flexDirection: 'column' }}>
          {backupOpen ? (
            <BackupSettingsPanel />
          ) : isNew ? (
            <NewNodeForm />
          ) : selected ? (
            <NodeDetail node={selected} onRemoved={reset} />
          ) : (
            <Stack spacing={1} sx={{ p: 2 }}>
              {view.loading && (
                <Alert severity="info">{t('deployment.loading')}</Alert>
              )}
              {!view.loading && view.error && (
                <Alert severity="error">{t('deployment.loadError', { error: view.error })}</Alert>
              )}
              {!view.loading && !view.error && view.emptyStore && (
                <Alert severity="info">{t('deployment.emptyStoreHint')}</Alert>
              )}
              {!view.loading && !view.error && (
                <Typography color="text.secondary">
                  {deployment && !legacyJoin && deployment.distributed
                    ? t('deployment.selectHint')
                    : deployment && !deployment.distributed && !view.emptyStore
                      ? t('deployment.notDistributed')
                      : t('deployment.selectHint')}
                </Typography>
              )}
            </Stack>
          )}
        </Box>
      </MasterDetailLayout>
    </Box>
  )
}
