import { useCallback, useEffect, useMemo, useState } from 'react'
import {
  Accordion, AccordionDetails, AccordionSummary, Alert, Box, Checkbox, CircularProgress,
  FormControlLabel, MenuItem, Stack, Switch, TextField, Typography,
} from '@mui/material'
import ExpandMoreIcon from '@mui/icons-material/ExpandMore'
import { useTranslation } from 'react-i18next'
import {
  createDevice, deleteDevice, getDevice, setDeviceEnabled, updateDevice,
} from '../../api/devicesApi'
import { listIntegrationInstances } from '../../api/integrationsApi'
import { errorText } from '../../api/requestJson'
import type {
  DeviceDetailDto, DeviceDto, IntegrationInstanceDto, IntegrationKindDto,
} from '../../dto/dtos'
import type { MapAlarmState, MapObjectState, MapStateDescription } from '../../dto/mapDtos'
import {
  fieldsToConfig, initialFieldValues, isReadOnlyField, validateFields, type DeviceFormValues,
} from '../../devices/deviceForm'
import DeviceFieldRow from '../../devices/DeviceFieldRow'
import DeviceCommands from './DeviceCommands'
import NodeStateChips from '../objects/NodeStateChips'
import { useConfirm } from '../settings/confirmContext'
import DetailToolbar from '../settings/DetailToolbar'
import { useDirtyGuard, type ApplyIfDirtyHandle } from '../settings/useDirtyGuard'
import { usePanelAction } from '../settings/usePanelAction'

type Props = {
  ref?: React.Ref<ApplyIfDirtyHandle>
  /** The kind descriptor, or null when it is no longer registered (edit only). */
  descriptor: IntegrationKindDto | null
  /** Absent for a create. */
  deviceId?: string | null
  /** Create under this instance, chosen in the tree; the form then offers no instance choice. */
  fixedInstanceAppId?: string
  /** The map's live view of this device, when it has a node the caller may see. */
  nodeId?: string
  state?: MapObjectState
  alarm?: MapAlarmState
  descriptions?: Record<string, MapStateDescription>
  onCreated?: (device: DeviceDetailDto) => void
  onChanged?: (device: DeviceDto) => void
  onRemoved?: (id: string) => void
}

/**
 * The universal device form: every manifest-driven kind is created and edited here from its
 * descriptor. The camera has a specialized panel instead; everything else — a panel, a synthetic
 * sensor — is this form. Identity fields are read-only on edit because the server refuses to
 * change them; any other field is editable and validated by the declared type.
 */
export default function GenericDeviceForm({
  ref, descriptor, deviceId, fixedInstanceAppId, nodeId, state, alarm, descriptions,
  onCreated, onChanged, onRemoved,
}: Props) {
  const { t } = useTranslation()
  const confirm = useConfirm()
  const { busy, error, clearError, run } = usePanelAction()

  const isCreate = !deviceId
  const fields = useMemo(() => descriptor?.fields ?? [], [descriptor])
  const identityFields = useMemo(() => descriptor?.identity?.fields ?? [], [descriptor])

  const [name, setName] = useState('')
  const [values, setValues] = useState<DeviceFormValues>(() => initialFieldValues(fields))
  const [enabled, setEnabled] = useState(true)
  const [revision, setRevision] = useState(0)
  const [loaded, setLoaded] = useState(isCreate)
  const [loadError, setLoadError] = useState<string | null>(null)
  const [dirty, setDirty] = useState(false)

  const [instances, setInstances] = useState<IntegrationInstanceDto[]>([])
  const [instanceAppId, setInstanceAppId] = useState(fixedInstanceAppId ?? '')
  const [staleConfirmed, setStaleConfirmed] = useState(false)
  const [restoreId, setRestoreId] = useState('')

  // Create: the instances this integration has registered, so >1 can be chosen explicitly. The
  // tree has already chosen one when `fixedInstanceAppId` is set, and then there is nothing to ask.
  useEffect(() => {
    if (!isCreate || !descriptor || fixedInstanceAppId) return
    let cancelled = false
    void listIntegrationInstances(descriptor.integration)
      .then((list) => { if (!cancelled) setInstances(list) })
      .catch(() => { if (!cancelled) setInstances([]) })
    return () => { cancelled = true }
  }, [isCreate, descriptor, fixedInstanceAppId])

  // Edit: the full configuration and the revision the update must carry.
  useEffect(() => {
    if (!deviceId) return
    let cancelled = false
    setLoaded(false)
    setLoadError(null)
    void getDevice(deviceId)
      .then((detail) => {
        if (cancelled) return
        setName(detail.name)
        setEnabled(detail.enabled)
        setRevision(detail.configRevision)
        setValues(initialFieldValues(fields, detail.config))
        setDirty(false)
        setLoaded(true)
      })
      .catch((e) => {
        if (cancelled) return
        setLoadError(errorText(e))
        setLoaded(true)
      })
    return () => { cancelled = true }
  }, [deviceId, fields])

  const fieldErrors = useMemo(() => validateFields(fields, values), [fields, values])
  const selectedInstance = instances.find((instance) => instance.appId === instanceAppId) ?? null
  const selectedStale = !!selectedInstance && !selectedInstance.available

  const patch = (fieldName: string, value: string | boolean) => {
    setValues((previous) => ({ ...previous, [fieldName]: value }))
    setDirty(true)
  }

  const apply = useCallback(async (): Promise<boolean> => {
    if (!descriptor) return false
    if (!name.trim()) return false
    if (Object.keys(fieldErrors).length > 0) return false

    return run(async () => {
      try {
        if (deviceId) {
          const saved = await updateDevice(deviceId, {
            name: name.trim(),
            fields: fieldsToConfig(fields, values),
            expectedRevision: revision,
          })
          setName(saved.name)
          setEnabled(saved.enabled)
          setRevision(saved.configRevision)
          setValues(initialFieldValues(fields, saved.config))
          setDirty(false)
          onChanged?.(saved)
          return
        }

        if (instances.length > 1 && !instanceAppId)
          throw new Error(t('devices.instance.required'))
        if (selectedStale && !staleConfirmed)
          throw new Error(t('devices.instance.confirmStale'))

        const created = await createDevice({
          kind: descriptor.kind,
          integration: descriptor.integration,
          name: name.trim(),
          config: fieldsToConfig(fields, values),
          instanceAppId: fixedInstanceAppId
            || (instances.length > 1 ? instanceAppId : undefined),
          restoreDeviceId: restoreId.trim() || undefined,
        })
        setDirty(false)
        onCreated?.(created)
      } catch (e) {
        // The registry's optimistic-concurrency refusal has one meaning for the operator: the
        // configuration moved under the form, so read it again.
        if (/re-read|configuration changed/i.test(errorText(e)))
          throw new Error(t('devices.conflict'))
        throw e
      }
    })
  }, [
    descriptor, name, fieldErrors, run, deviceId, fields, values, revision, instances,
    instanceAppId, selectedStale, staleConfirmed, restoreId, t, onChanged, onCreated,
    fixedInstanceAppId,
  ])

  const toggleEnabled = useCallback(async (next: boolean) => {
    if (!deviceId) return
    setEnabled(next)
    const ok = await run(async () => {
      await setDeviceEnabled(deviceId, next)
      onChanged?.(await getDevice(deviceId))
    })
    if (!ok) setEnabled(!next)
  }, [deviceId, run, onChanged])

  const remove = useCallback(async () => {
    if (!deviceId) return
    const confirmed = await confirm({
      title: t('devices.delete.title', { name: name || deviceId }),
      message: (
        <Stack spacing={0.5}>
          <Typography variant="body2">{t('devices.delete.body')}</Typography>
          <Typography variant="caption" component="div">
            {t('devices.delete.id', { id: deviceId })}
          </Typography>
          <Typography variant="caption" component="div" color="text.secondary">
            {t('devices.delete.history')}
          </Typography>
        </Stack>
      ),
      danger: true,
    })
    if (!confirmed) return
    await run(async () => {
      await deleteDevice(deviceId)
      onRemoved?.(deviceId)
    })
  }, [confirm, deviceId, name, run, onRemoved, t])

  useDirtyGuard(ref, dirty, apply)

  if (!loaded) {
    return (
      <Box sx={{ flex: 1, display: 'grid', placeItems: 'center' }}>
        <CircularProgress size={24} />
      </Box>
    )
  }

  const readOnlyKind = !isCreate && descriptor === null

  return (
    <Box
      component="form"
      onSubmit={(event) => { event.preventDefault(); void apply() }}
      sx={{ flex: 1, minHeight: 0, display: 'flex', flexDirection: 'column' }}
    >
      <DetailToolbar
        title={isCreate ? t('devices.newDevice') : (name || deviceId || '')}
        subtitle={descriptor ? `${descriptor.kind} · ${descriptor.integration}` : deviceId ?? ''}
        dirty={dirty && !readOnlyKind}
        busy={busy}
        hideApply={readOnlyKind}
        onDelete={isCreate ? undefined : () => void remove()}
        extra={!isCreate ? (
          <FormControlLabel
            control={(
              <Switch
                checked={enabled}
                onChange={(event) => void toggleEnabled(event.target.checked)}
                disabled={busy}
              />
            )}
            label={t('devices.enabled')}
          />
        ) : undefined}
        error={error ?? loadError}
        onDismissError={() => { clearError(); setLoadError(null) }}
      />

      <Box sx={{ flex: 1, minHeight: 0, overflowY: 'auto', p: 2 }}>
        <Stack spacing={1.5} sx={{ maxWidth: 640 }}>
          {readOnlyKind && (
            <Alert severity="warning">{t('devices.kindGone')}</Alert>
          )}

          <TextField
            required
            size="small"
            label={t('devices.name')}
            value={name}
            onChange={(event) => { setName(event.target.value); setDirty(true) }}
            disabled={busy || readOnlyKind}
            error={dirty && !name.trim()}
            helperText={dirty && !name.trim() ? t('devices.nameRequired') : undefined}
          />

          {!isCreate && descriptor !== null && (
            <Typography variant="caption" color="text.secondary">
              {t('devices.id')}: {deviceId}
            </Typography>
          )}

          {!isCreate && (state || alarm) && (
            <NodeStateChips
              state={state}
              alarm={alarm}
              descriptions={descriptions ?? {}}
            />
          )}

          {isCreate && !fixedInstanceAppId && (
            <InstanceChoice
              instances={instances}
              value={instanceAppId}
              onChange={(appId) => {
                setInstanceAppId(appId)
                setStaleConfirmed(false)
                setDirty(true)
              }}
              selectedStale={selectedStale}
              selected={selectedInstance}
              staleConfirmed={staleConfirmed}
              onStaleConfirmed={(checked) => { setStaleConfirmed(checked); setDirty(true) }}
              busy={busy}
              showRequired={dirty && instances.length > 1 && !instanceAppId}
            />
          )}

          {isCreate && (
            <Accordion disableGutters>
              <AccordionSummary expandIcon={<ExpandMoreIcon />}>
                <Typography variant="body2">{t('devices.restore.title')}</Typography>
              </AccordionSummary>
              <AccordionDetails>
                <Stack spacing={1}>
                  <Typography variant="caption" color="text.secondary">
                    {t('devices.restore.hint')}
                  </Typography>
                  <TextField
                    size="small"
                    label={t('devices.restore.id')}
                    value={restoreId}
                    onChange={(event) => { setRestoreId(event.target.value); setDirty(true) }}
                    disabled={busy}
                  />
                </Stack>
              </AccordionDetails>
            </Accordion>
          )}

          {fields.length === 0 ? (
            <Typography variant="body2" color="text.secondary">{t('devices.noFields')}</Typography>
          ) : fields.map((field) => (
            <DeviceFieldRow
              key={field.name}
              field={field}
              value={values[field.name]}
              onChange={(value) => patch(field.name, value)}
              readOnly={readOnlyKind || (!isCreate && isReadOnlyField(field, identityFields))}
              error={fieldErrors[field.name]}
              disabled={busy}
            />
          ))}

          {!isCreate && descriptor !== null && (
            <DeviceCommands
              deviceId={deviceId ?? ''}
              enabled={enabled}
              descriptor={descriptor}
              nodeId={nodeId}
            />
          )}
        </Stack>
      </Box>
    </Box>
  )
}

type InstanceChoiceProps = {
  instances: IntegrationInstanceDto[]
  value: string
  onChange: (appId: string) => void
  selected: IntegrationInstanceDto | null
  selectedStale: boolean
  staleConfirmed: boolean
  onStaleConfirmed: (checked: boolean) => void
  busy: boolean
  showRequired: boolean
}

function InstanceChoice({
  instances, value, onChange, selected, selectedStale, staleConfirmed, onStaleConfirmed,
  busy, showRequired,
}: InstanceChoiceProps) {
  const { t } = useTranslation()

  if (instances.length === 0) {
    return (
      <Typography variant="caption" color="text.secondary">
        {t('devices.instance.none')}
      </Typography>
    )
  }

  if (instances.length === 1) {
    return (
      <Typography variant="caption" color="text.secondary">
        {t('devices.instance.single')}
      </Typography>
    )
  }

  return (
    <Stack spacing={1}>
      <TextField
        select
        required
        size="small"
        label={t('devices.instance.label')}
        value={value}
        onChange={(event) => onChange(event.target.value)}
        disabled={busy}
        error={showRequired}
        helperText={showRequired ? t('devices.instance.required') : undefined}
      >
        {instances.map((instance) => (
          <MenuItem key={instance.appId} value={instance.appId}>
            {instance.appId} · {instance.version} ·{' '}
            {instance.lastSeenAt ? new Date(instance.lastSeenAt).toLocaleString() : '—'} ·{' '}
            {instance.available ? t('integrations.available') : t('devices.instance.stale')}
          </MenuItem>
        ))}
      </TextField>

      {selectedStale && (
        <Alert severity="warning">
          <Stack spacing={0.5}>
            <Typography variant="body2">
              {t('devices.instance.staleWarning', {
                at: selected?.lastSeenAt
                  ? new Date(selected.lastSeenAt).toLocaleString()
                  : '—',
              })}
            </Typography>
            <FormControlLabel
              control={(
                <Checkbox
                  checked={staleConfirmed}
                  onChange={(event) => onStaleConfirmed(event.target.checked)}
                  disabled={busy}
                />
              )}
              label={t('devices.instance.confirmStale')}
            />
          </Stack>
        </Alert>
      )}
    </Stack>
  )
}
