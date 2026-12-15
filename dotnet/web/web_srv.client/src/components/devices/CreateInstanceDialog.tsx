import { useMemo, useState } from 'react'
import {
  Alert, Button, Dialog, DialogActions, DialogContent, DialogTitle, MenuItem, Stack,
  TextField,
} from '@mui/material'
import { useTranslation } from 'react-i18next'
import { createIntegrationInstance } from '../../api/integrationsApi'
import type {
  DeploymentNodeDto, IntegrationDto, IntegrationInstanceDto,
} from '../../dto/dtos'
import {
  fieldsToConfig, initialFieldValues, validateFields, type DeviceFormValues,
} from '../../devices/deviceForm'
import { suggestAppId } from '../../devices/deviceTree'
import { usePanelAction } from '../settings/usePanelAction'
import InstanceFields from './InstanceFields'

type Props = {
  open: boolean
  integration: IntegrationDto | null
  instances: readonly IntegrationInstanceDto[]
  deploymentNodes: readonly DeploymentNodeDto[]
  onClose: () => void
  onCreated: (instance: IntegrationInstanceDto) => void
}

const AppIdPattern = /^[a-z][a-z0-9._-]*$/

/**
 * Defines one instance: an identity (app id), a label, the machine that applies it and the
 * adapter's own configuration. Nothing starts here — the dialog says so and names `instances
 * apply`, which is what turns the definition into a process on the placement node.
 */
export default function CreateInstanceDialog({
  open, integration, instances, deploymentNodes, onClose, onCreated,
}: Props) {
  const { t } = useTranslation()
  const { busy, error, clearError, run } = usePanelAction()
  const fields = useMemo(() => integration?.instanceFields ?? [], [integration])

  const [appId, setAppId] = useState(() =>
    integration ? suggestAppId(integration.id, instances.map((row) => row.appId)) : '')
  const [displayName, setDisplayName] = useState('')
  const [placement, setPlacement] = useState(deploymentNodes[0]?.serverId ?? '')
  const [values, setValues] = useState<DeviceFormValues>(() => initialFieldValues(fields))

  const fieldErrors = useMemo(() => validateFields(fields, values), [fields, values])
  const appIdValid = AppIdPattern.test(appId.trim())
  const configValid = Object.keys(fieldErrors).length === 0
  const canSubmit = !!integration && appIdValid && !!placement && configValid

  const submit = async () => {
    if (!integration) return
    await run(async () => {
      const created = await createIntegrationInstance(integration.id, {
        appId: appId.trim(),
        displayName: displayName.trim() || undefined,
        placementNode: placement,
        config: fieldsToConfig(fields, values),
      })
      onCreated(created)
      onClose()
    })
  }

  return (
    <Dialog open={open} onClose={busy ? undefined : onClose} maxWidth="sm" fullWidth>
      <DialogTitle>{t('devices.instance.create.title', { integration: integration?.id ?? '' })}</DialogTitle>
      <DialogContent>
        <Stack spacing={2} sx={{ pt: 1 }}>
          <TextField
            size="small"
            label={t('devices.instance.appId')}
            value={appId}
            onChange={(event) => { setAppId(event.target.value); clearError() }}
            required
            disabled={busy}
            helperText={t('devices.instance.appIdHint')}
            error={appId.trim() !== '' && !appIdValid}
            slotProps={{ htmlInput: { pattern: AppIdPattern.source } }}
          />
          <TextField
            size="small"
            label={t('devices.instance.displayName')}
            value={displayName}
            onChange={(event) => { setDisplayName(event.target.value); clearError() }}
            disabled={busy}
            helperText={t('devices.instance.displayNameHint')}
          />
          <TextField
            select
            size="small"
            label={t('devices.instance.placement')}
            value={placement}
            onChange={(event) => { setPlacement(event.target.value); clearError() }}
            required
            disabled={busy}
            helperText={deploymentNodes.length === 0
              ? t('devices.instance.noNodes')
              : t('devices.instance.placementHint')}
          >
            {deploymentNodes.map((node) => (
              <MenuItem key={node.serverId} value={node.serverId}>{node.serverId}</MenuItem>
            ))}
          </TextField>

          <InstanceFields
            fields={fields}
            values={values}
            errors={fieldErrors}
            onChange={(name, value) => {
              setValues((previous) => ({ ...previous, [name]: value }))
              clearError()
            }}
            disabled={busy}
          />

          <Alert severity="info">{t('devices.instance.applyHint', { node: placement || '—' })}</Alert>
          {error && <Alert severity="error" onClose={clearError}>{error}</Alert>}
        </Stack>
      </DialogContent>
      <DialogActions>
        <Button onClick={onClose} disabled={busy}>{t('common.cancel')}</Button>
        <Button onClick={() => void submit()} disabled={busy || !canSubmit} variant="contained">
          {t('devices.instance.create.submit')}
        </Button>
      </DialogActions>
    </Dialog>
  )
}
