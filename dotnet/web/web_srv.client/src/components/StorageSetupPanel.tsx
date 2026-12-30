import { useEffect, useState } from 'react'
import { Box, Button, FormControlLabel, List, MenuItem, Stack, Switch, TextField, Typography } from '@mui/material'
import { useTranslation } from 'react-i18next'
import { useAppDispatch, useAppSelector } from '../store'
import { addStorage, loadStorages, removeStorage, updateStorage } from '../store/storageSlice'
import { loadServers } from '../store/liveSlice'
import type { StorageDto } from '../dto/dtos'
import { isAbsoluteHostPath, normalizeDisplayPath } from '../utils/hostPath'
import { useConfirm } from './settings/confirmContext'
import DetailToolbar from './settings/DetailToolbar'
import MasterDetailLayout from './settings/MasterDetailLayout'
import SettingsListItem from './settings/SettingsListItem'
import StoragePathBrowserDialog from './StoragePathBrowserDialog'
import { useDirtyGuard } from './settings/useDirtyGuard'
import type { ApplyIfDirtyHandle } from './settings/useDirtyGuard'
import { useMasterDetailSelection } from './settings/useMasterDetailSelection'

const GIB = 1024 ** 3
// What a new storage reserves unless told otherwise. Zero means recording is free to fill the
// volume to the last byte, and a disk with no room left takes down more than the archive — the
// database and the logs live there too on a single-box install.
const DEFAULT_RESERVED_GB = 5

const toGbString = (bytes: number) => bytes > 0 ? (bytes / GIB).toFixed(1) : '0'

type FormProps = {
  ref?: React.Ref<ApplyIfDirtyHandle>
  storage: StorageDto | null  // null = new
  onSaved: (storageId: string) => void
  onRemoved: () => void
}

function StorageForm({ ref, storage, onSaved, onRemoved }: FormProps) {
  const dispatch = useAppDispatch()
  const { t } = useTranslation()
  const confirm = useConfirm()
  const isNew = storage === null
  const servers = useAppSelector((state) => state.live.servers)

  // The id is internal now — a UUID the server accepts as the row's key — so a new storage gets
  // one here and the operator never types it. rootPath is what identifies a storage to a person.
  const [storageId] = useState(() => storage?.storageId ?? crypto.randomUUID())
  const [ownerServerId, setOwnerServerId] = useState(storage?.ownerServerId ?? '')
  const [rootPath, setRootPath] = useState(storage?.rootPath ?? '')
  const [reservedGb, setReservedGb] =
    useState(toGbString(storage?.reservedBytes ?? DEFAULT_RESERVED_GB * GIB))
  const [disabled, setDisabled] = useState(storage?.disabled === true)
  const [saving, setSaving] = useState(false)
  const [error, setError] = useState('')
  const [browsing, setBrowsing] = useState(false)

  // Snapshot for dirty detection and Cancel — only reservedGb is editable on existing storages
  const [snap, setSnap] = useState(toGbString(storage?.reservedBytes ?? DEFAULT_RESERVED_GB * GIB))
  const [disabledSnap, setDisabledSnap] = useState(storage?.disabled === true)
  const dirty = !isNew && (reservedGb !== snap || disabled !== disabledSnap)

  // A cleared/invalid field must block the save — Number('') is 0 and would
  // silently wipe the reservation on the auto-apply navigation path
  const parseReservedBytes = (): number | null => {
    if (reservedGb.trim() === '') return null
    const gb = Number(reservedGb)
    if (Number.isNaN(gb) || gb < 0) return null
    return Math.round(gb * GIB)
  }

  const applyInternal = async (): Promise<boolean> => {
    if (!isNew && !dirty) return true
    setError('')
    const reservedBytes = parseReservedBytes()
    if (reservedBytes === null) {
      setError(t('storage.invalidReserved'))
      return false
    }
    if (isNew) {
      if (!ownerServerId.trim()) {
        setError(t('storage.ownerRequired'))
        return false
      }
      if (!rootPath.trim()) {
        setError(t('storage.required'))
        return false
      }
      // Both path styles are accepted: the value belongs to the recording node, not to whichever
      // OS this browser or the config service happens to run on.
      if (!isAbsoluteHostPath(rootPath)) {
        setError(t('storage.pathNotAbsolute'))
        return false
      }
      setSaving(true)
      const result = await dispatch(addStorage({
        storageId: storageId.trim(),
        rootPath: rootPath.trim(),
        reservedBytes,
        disabled,
        ownerServerId: ownerServerId.trim(),
      }))
      setSaving(false)
      if (addStorage.rejected.match(result)) {
        setError(String(result.error?.message ?? t('storage.saveFailed')))
        return false
      }
      await dispatch(loadStorages())
      onSaved(storageId.trim())
      return true
    }
    setSaving(true)
    const result = await dispatch(updateStorage({
      storageId: storage.storageId,
      rootPath: storage.rootPath,
      reservedBytes,
      disabled,
      ownerServerId: storage.ownerServerId,
      localStorageId: storage.localStorageId,
    }))
    setSaving(false)
    if (updateStorage.rejected.match(result)) {
      setError(String(result.error?.message ?? t('storage.saveFailed')))
      return false
    }
    setSnap(reservedGb)
    setDisabledSnap(disabled)
    await dispatch(loadStorages())
    return true
  }

  const handleApply = async (e: React.FormEvent) => {
    e.preventDefault()
    await applyInternal()
  }

  const handleCancel = () => {
    setError('')
    setReservedGb(snap)
    setDisabled(disabledSnap)
  }

  const handleRemove = async () => {
    // Deleting takes every camera's assignment with it — the foreign key cascades and there is
    // no undo. The storage is always confirmed, not only when cameras use it: the consequence for
    // an unused one is still a deleted configuration. Say how many cameras, because "3" and "none"
    // are different decisions.
    const used = storage?.cameraCount ?? 0
    if (!await confirm({
      title: t('storage.confirmDelete', {
        path: normalizeDisplayPath(storage?.rootPath ?? rootPath),
      }),
      message: used > 0
        ? t('storage.deleteMessageUsed', { count: used })
        : t('storage.deleteMessageUnused'),
    })) return
    setError('')
    const result = await dispatch(removeStorage(storage!.storageId))
    if (removeStorage.rejected.match(result)) {
      setError(String(result.error?.message ?? t('storage.saveFailed')))
      return
    }
    await dispatch(loadStorages())
    onRemoved()
  }

  // For a new form "dirty" means "complete enough to save" — navigation then
  // auto-creates it instead of silently discarding the entered data
  useDirtyGuard(ref, isNew ? Boolean(rootPath.trim()) : dirty, applyInternal)

  return (
    <Box component="form" onSubmit={(e) => void handleApply(e)} sx={{ flex: 1, minHeight: 0, display: 'flex', flexDirection: 'column' }}>
      <DetailToolbar
        title={isNew ? t('storage.newStorage') : normalizeDisplayPath(storage.rootPath)}
        dirty={isNew ? Boolean(rootPath.trim()) : dirty}
        busy={saving}
        applyLabel={isNew ? t('common.add') : undefined}
        onCancel={isNew ? undefined : handleCancel}
        onDelete={isNew ? undefined : () => void handleRemove()}
        deleteLabel={t('storage.deleteStorage')}
      />

      <Box sx={{ flex: 1, minHeight: 0, overflowY: 'auto', p: 2 }}>
        <Stack spacing={2} sx={{ maxWidth: 420 }}>
          <TextField
            select
            label={t('storage.ownerServer')}
            value={ownerServerId}
            onChange={(e) => {
              setOwnerServerId(e.target.value)
              // A path belongs to the node whose disk it is.
              setRootPath('')
            }}
            size="small"
            disabled={!isNew}
            required
            helperText={isNew ? t('storage.ownerServerHint') : undefined}
          >
            {servers.map((s) => (
              <MenuItem key={s.serverId} value={s.serverId}>{s.serverId}</MenuItem>
            ))}
          </TextField>
          <Stack direction="row" spacing={1} alignItems="flex-start">
            <TextField
              label={t('storage.rootPath')}
              value={rootPath}
              onChange={(e) => setRootPath(e.target.value)}
              size="small"
              disabled={!isNew}
              required
              fullWidth
              helperText={isNew ? t('storage.rootPathHint') : undefined}
            />
            {/* Browsing only makes sense while the root is still editable — an existing storage's
                path is fixed, moving it would orphan every clip already recorded under it. */}
            {isNew && (
              <Button
                variant="outlined"
                size="small"
                sx={{ mt: 0.5 }}
                disabled={!ownerServerId}
                onClick={() => setBrowsing(true)}
              >
                {t('storage.browse')}
              </Button>
            )}
          </Stack>

          {isNew && (
            <StoragePathBrowserDialog
              open={browsing}
              onClose={() => setBrowsing(false)}
              onPick={(picked) => setRootPath(picked)}
              serverId={ownerServerId || undefined}
              storageBaseOnly
            />
          )}
          <TextField
            label={t('storage.reservedGb')}
            type="number"
            value={reservedGb}
            onChange={(e) => setReservedGb(e.target.value)}
            size="small"
            sx={{ width: 140 }}
            inputProps={{ min: 0, step: 0.5 }}
          />

          {/* The label says what it does, so it needs no caption under it: writing stops, reading
              does not. Deleting is the destructive way to say the same thing -- it cascades through
              camera_storage and every camera assigned here loses its assignment. */}
          <Box>
            <FormControlLabel
              control={<Switch checked={disabled} onChange={(e) => setDisabled(e.target.checked)} color="warning" />}
              label={t('storage.disabled')}
            />
            {!isNew && (storage?.cameraCount ?? 0) > 0 && (
              <Typography variant="caption" color="text.secondary" display="block">
                {t('storage.camerasUsing', { count: storage!.cameraCount ?? 0 })}
              </Typography>
            )}
          </Box>

          {error && <Typography variant="caption" color="error">{error}</Typography>}
        </Stack>
      </Box>
    </Box>
  )
}

export default function StorageSetupPanel({ ref }: { ref?: React.Ref<ApplyIfDirtyHandle> }) {
  const dispatch = useAppDispatch()
  const { t } = useTranslation()
  const storages = useAppSelector((state) => state.storage.storages)
  const storeError = useAppSelector((state) => state.storage.status)

  const { isNew, selected, detailRef, detailKey, select, selectNew, reset, setId } =
    useMasterDetailSelection(ref, storages, (s) => s.storageId)

  useEffect(() => {
    dispatch(loadStorages())
    // The browse dialog picks the node whose disk to walk; refreshed here so it is populated even
    // when this panel is the first admin surface opened.
    dispatch(loadServers())
  }, [dispatch])

  const list = (
    <List dense disablePadding>
      {storages.map((s) => (
        <SettingsListItem
          key={s.storageId}
          selected={selected?.storageId === s.storageId}
          onClick={() => select(s.storageId)}
          primary={normalizeDisplayPath(s.rootPath)}
          secondary={s.disabled ? t('storage.disabled') : undefined}
        />
      ))}
      {storages.length === 0 && (
        <Typography variant="body2" color="text.secondary" sx={{ p: 1.5 }}>
          {t('storage.noStorages')}
        </Typography>
      )}
    </List>
  )

  return (
    <MasterDetailLayout
      listTitle={t('storage.title')}
      onAdd={selectNew}
      addTooltip={t('storage.newStorage')}
      list={list}
    >
      {isNew || selected ? (
        <StorageForm
          ref={detailRef}
          key={detailKey}
          storage={isNew ? null : selected}
          onSaved={setId}
          onRemoved={reset}
        />
      ) : (
        <Box sx={{ p: 2 }}>
          <Typography color="text.secondary">{t('storage.selectHint')}</Typography>
          {storeError && <Typography color="error" variant="body2" sx={{ mt: 1 }}>{storeError}</Typography>}
        </Box>
      )}
    </MasterDetailLayout>
  )
}
