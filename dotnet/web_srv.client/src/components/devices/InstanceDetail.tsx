import { useCallback, useMemo, useState } from 'react'
import {
  Alert, Box, Button, Chip, MenuItem, Stack, TextField, Typography,
} from '@mui/material'
import { useTranslation } from 'react-i18next'
import {
  deleteIntegrationInstance, setIntegrationInstanceDesiredState, updateIntegrationInstance,
} from '../../api/integrationsApi'
import type {
  DeploymentNodeDto, IntegrationDto, IntegrationInstanceDto,
} from '../../dto/dtos'
import {
  fieldsToConfig, initialFieldValues, validateFields, type DeviceFormValues,
} from '../../devices/deviceForm'
import { instanceName, instanceStatus, type InstanceStatus } from '../../devices/deviceTree'
import DetailToolbar from '../settings/DetailToolbar'
import { useConfirm } from '../settings/confirmContext'
import { useDirtyGuard, type ApplyIfDirtyHandle } from '../settings/useDirtyGuard'
import { usePanelAction } from '../settings/usePanelAction'
import InstanceFields from './InstanceFields'

type Props = {
  ref?: React.Ref<ApplyIfDirtyHandle>
  integration: IntegrationDto
  instance: IntegrationInstanceDto
  deploymentNodes: readonly DeploymentNodeDto[]
  onChanged: (instance: IntegrationInstanceDto) => void
  onDeleted: () => void
}

const StatusColor: Record<InstanceStatus, 'success' | 'warning' | 'default' | 'info'> = {
  online: 'success',
  running: 'success',
  pending: 'warning',
  stopped: 'default',
  offline: 'default',
  external: 'info',
}

/**
 * The definition behind an instance: what it is, where it is applied, how it is configured and
 * what the administrator may do with it. Editing is a definition write like any other — it takes
 * effect only when deployment applies it, so the panel says so next to the buttons.
 */
export default function InstanceDetail({
  ref, integration, instance, deploymentNodes, onChanged, onDeleted,
}: Props) {
  const { t } = useTranslation()
  const confirm = useConfirm()
  const { busy, error, clearError, run } = usePanelAction()
  const fields = integration.instanceFields
  const editable = instance.managedBy === 'defined'
  const status = instanceStatus(instance)

  const [name, setName] = useState(instance.displayName || instance.appId)
  const [placement, setPlacement] = useState(instance.placementNode)
  const [values, setValues] = useState<DeviceFormValues>(
    () => initialFieldValues(fields, instance.config))
  const [snap, setSnap] = useState(() => ({
    name: instance.displayName || instance.appId,
    placement: instance.placementNode,
    config: fieldsToConfig(fields, initialFieldValues(fields, instance.config)),
  }))

  const fieldErrors = useMemo(() => validateFields(fields, values), [fields, values])
  const currentConfig = useMemo(() => fieldsToConfig(fields, values), [fields, values])
  const dirty = editable && (
    name !== snap.name
    || placement !== snap.placement
    || JSON.stringify(currentConfig) !== JSON.stringify(snap.config)
  )

  const applyInternal = useCallback(async (): Promise<boolean> => {
    if (!editable || !dirty) return true
    if (Object.keys(fieldErrors).length > 0) return false
    return run(async () => {
      const saved = await updateIntegrationInstance(integration.id, instance.appId, {
        displayName: name.trim() || instance.appId,
        placementNode: placement,
        config: currentConfig,
      })
      setName(saved.displayName || saved.appId)
      setPlacement(saved.placementNode)
      setSnap({
        name: saved.displayName || saved.appId,
        placement: saved.placementNode,
        config: fieldsToConfig(fields, initialFieldValues(fields, saved.config)),
      })
      onChanged(saved)
    })
  }, [
    editable, dirty, fieldErrors, run, integration.id, instance.appId, name, placement,
    currentConfig, fields, onChanged,
  ])

  useDirtyGuard(ref, dirty, applyInternal)

  const cancel = () => {
    setName(snap.name)
    setPlacement(snap.placement)
    setValues(initialFieldValues(fields, instance.config))
  }

  const changeDesiredState = async (desiredState: 'running' | 'stopped') => {
    await run(async () => {
      const saved = await setIntegrationInstanceDesiredState(
        integration.id, instance.appId, desiredState)
      onChanged(saved)
    })
  }

  const remove = async () => {
    const confirmed = await confirm({
      title: t('devices.instance.deleteTitle', { name: instanceName(instance) }),
      message: t('devices.instance.deleteBody'),
      danger: true,
    })
    if (!confirmed) return
    await run(async () => {
      await deleteIntegrationInstance(integration.id, instance.appId)
      onDeleted()
    })
  }

  const desiredRunning = instance.desiredState !== 'stopped'

  return (
    <Box sx={{ flex: 1, minHeight: 0, display: 'flex', flexDirection: 'column' }}>
      <DetailToolbar
        title={instanceName(instance)}
        subtitle={`${instance.appId} · ${t(`devices.instance.managedBy.${instance.managedBy}`)}`}
        dirty={dirty}
        busy={busy}
        hideApply={!editable}
        onApply={() => void applyInternal()}
        onCancel={editable ? cancel : undefined}
        onDelete={editable && !desiredRunning ? () => void remove() : undefined}
        deleteLabel={t('devices.instance.delete')}
        extra={(
          <Stack direction="row" spacing={1} alignItems="center">
            <Chip
              size="small"
              color={StatusColor[status]}
              label={t(`devices.instance.status.${status}`)}
            />
            {editable && (
              <Button
                size="small"
                variant="outlined"
                disabled={busy}
                onClick={() => void changeDesiredState(desiredRunning ? 'stopped' : 'running')}
              >
                {desiredRunning ? t('devices.instance.stop') : t('devices.instance.start')}
              </Button>
            )}
          </Stack>
        )}
        error={error}
        onDismissError={clearError}
      />

      <Box sx={{ flex: 1, minHeight: 0, overflowY: 'auto', p: 2 }}>
        <Stack spacing={2} sx={{ maxWidth: 640 }}>
          {editable && desiredRunning && (
            <Alert severity="info">{t('devices.instance.stopBeforeDelete')}</Alert>
          )}

          {editable ? (
            <>
              <TextField
                size="small"
                label={t('devices.instance.displayName')}
                value={name}
                onChange={(event) => { setName(event.target.value); clearError() }}
                disabled={busy}
                helperText={t('devices.instance.displayNameHint')}
              />
              <TextField
                select
                size="small"
                label={t('devices.instance.placement')}
                value={placement}
                onChange={(event) => { setPlacement(event.target.value); clearError() }}
                disabled={busy}
                helperText={t('devices.instance.placementHint')}
              >
                <MenuItem value="">{t('devices.instance.noPlacement')}</MenuItem>
                {deploymentNodes.map((node) => (
                  <MenuItem key={node.serverId} value={node.serverId}>{node.serverId}</MenuItem>
                ))}
              </TextField>
            </>
          ) : (
            <>
              <Row label={t('devices.instance.displayName')} value={instanceName(instance)} />
              <Row
                label={t('devices.instance.placement')}
                value={instance.placementNode || t('devices.instance.noPlacement')}
              />
            </>
          )}

          <Row label={t('devices.instance.appId')} value={instance.appId} />
          <Row
            label={t('integrations.lastSeen')}
            value={instance.lastSeenAt
              ? new Date(instance.lastSeenAt).toLocaleString()
              : '—'}
          />

          <Typography variant="subtitle2">{t('devices.instance.config')}</Typography>
          <InstanceFields
            fields={fields}
            values={values}
            errors={fieldErrors}
            onChange={(fieldName, value) => {
              setValues((previous) => ({ ...previous, [fieldName]: value }))
              clearError()
            }}
            readOnly={!editable}
            disabled={busy}
          />

          {editable && (
            <Alert severity="info">
              {t('devices.instance.applyHint', {
                node: placement || t('devices.instance.noPlacement'),
              })}
            </Alert>
          )}
        </Stack>
      </Box>
    </Box>
  )
}

function Row({ label, value }: { label: string; value: string }) {
  return (
    <Stack direction="row" spacing={1}>
      <Typography variant="body2" color="text.secondary" sx={{ minWidth: 160 }}>{label}</Typography>
      <Typography variant="body2" sx={{ wordBreak: 'break-all' }}>{value}</Typography>
    </Stack>
  )
}
