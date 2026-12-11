import { useState } from 'react'
import { Alert, Box, Button, Chip, CircularProgress, Stack, Typography } from '@mui/material'
import { useTranslation } from 'react-i18next'
import { executeDeviceCommand } from '../../api/devicesApi'
import { errorText } from '../../api/requestJson'
import type { IntegrationCommandDto, IntegrationKindDto } from '../../dto/dtos'
import {
  fieldsToConfig, initialFieldValues, validateFields, type DeviceFormValues,
} from '../../devices/deviceForm'
import { loadCommandRecord, saveCommandRecord } from '../../devices/commandAttempts'
import {
  isDeduplicationWindowExpired, isUnresolved, nextAttempt, requiresRepeatConfirmation,
  type CommandAttemptOutcome,
} from '../../devices/commandRetry'
import DeviceFieldRow from '../../devices/DeviceFieldRow'
import { translateKey } from '../../i18n/translateKey'
import { useConfirm } from '../settings/confirmContext'

type Props = {
  deviceId: string
  enabled: boolean
  descriptor: IntegrationKindDto | null
  /** The canonical map node; rights and the journal live on it. */
  nodeId?: string
}

type Outcome = {
  accepted: boolean
  error: string
  result?: Record<string, unknown> | null
}

/**
 * The commands a manifest-driven kind declares, as one card each. The parameters are the same
 * field renderer the configuration form uses. An unresolved attempt — a timeout, a 503, a lost
 * response — is repeated with the same request_id while the adapter still remembers it, so it
 * returns what it already did instead of doing it twice; once that window has expired, or after a
 * definite result, the repeat is a new command, and a non-idempotent command asks first.
 *
 * Attempt state lives outside the component, keyed by (device, command): switching devices or
 * closing the card must not turn an unresolved attempt into a fresh request_id.
 */
export default function DeviceCommands({ deviceId, enabled, descriptor, nodeId }: Props) {
  const { t } = useTranslation()
  const confirm = useConfirm()
  const commands = descriptor?.commands ?? []

  const [values, setValues] = useState<Record<string, DeviceFormValues>>({})
  const [running, setRunning] = useState<string | null>(null)
  const [seconds, setSeconds] = useState(0)
  const [outcomes, setOutcomes] = useState<Record<string, Outcome>>(() => {
    const stored: Record<string, Outcome> = {}
    for (const command of descriptor?.commands ?? []) {
      const record = loadCommandRecord(deviceId, command.id)
      if (record?.display) stored[command.id] = record.display
    }
    return stored
  })

  if (!deviceId || !descriptor || commands.length === 0) return null
  if (!enabled) return <Alert severity="info">{t('devices.commands.disabled')}</Alert>
  if (!nodeId) return <Alert severity="info">{t('devices.commands.noNode')}</Alert>

  const paramsOf = (command: IntegrationCommandDto): DeviceFormValues =>
    values[command.id] ?? initialFieldValues(command.params)

  const patch = (command: IntegrationCommandDto, field: string, value: string | boolean) => {
    setValues((previous) => ({
      ...previous,
      [command.id]: { ...paramsOf(command), [field]: value },
    }))
  }

  const run = async (command: IntegrationCommandDto) => {
    const current = paramsOf(command)
    const errors = validateFields(command.params, current)
    if (Object.keys(errors).length > 0) {
      setOutcomes((previous) => ({
        ...previous,
        [command.id]: { accepted: false, error: t('devices.commands.invalid') },
      }))
      return
    }

    const params = fieldsToConfig(command.params, current)
    const stored = loadCommandRecord(deviceId, command.id)
    const previous = stored?.attempt ?? null
    const previousOutcome = stored?.outcome ?? null
    const attempt = nextAttempt(
      previous, command.id, params, previousOutcome, crypto.randomUUID(),
    )

    if (requiresRepeatConfirmation(command.idempotent, previous, attempt)) {
      const message = previous !== null && isUnresolved(previousOutcome)
        ? isDeduplicationWindowExpired(previous)
          ? t('devices.commands.repeatExpired')
          : t('devices.commands.repeatChanged')
        : t('devices.commands.repeat')
      const confirmed = await confirm({
        title: translateKey(t, command.titleKey, command.id),
        message,
        danger: true,
      })
      if (!confirmed) return
    }

    saveCommandRecord(deviceId, command.id, { attempt, outcome: null })

    setRunning(command.id)
    setSeconds(0)
    const started = performance.now()
    const timer = window.setInterval(
      () => setSeconds(Math.floor((performance.now() - started) / 1000)), 1000)

    try {
      const response = await executeDeviceCommand(deviceId, command.id, {
        params,
        requestId: attempt.requestId,
      })
      const outcome: CommandAttemptOutcome = response.accepted ? 'accepted' : 'rejected'
      const display: Outcome = {
        accepted: response.accepted,
        error: response.error,
        result: response.result,
      }
      saveCommandRecord(deviceId, command.id, { attempt, outcome, display })
      setOutcomes((previous) => ({ ...previous, [command.id]: display }))
    } catch (e) {
      // The adapter may or may not have run it: the next click keeps this request_id while the
      // adapter's deduplication window is open.
      const display: Outcome = { accepted: false, error: errorText(e) }
      saveCommandRecord(deviceId, command.id, { attempt, outcome: 'error', display })
      setOutcomes((previous) => ({ ...previous, [command.id]: display }))
    } finally {
      window.clearInterval(timer)
      setRunning(null)
    }
  }

  return (
    <Stack spacing={1.5}>
      <Typography variant="subtitle2">{t('devices.commands.title')}</Typography>
      {commands.map((command) => {
        const current = paramsOf(command)
        const errors = validateFields(command.params, current)
        const outcome = outcomes[command.id]

        return (
          <Box
            key={command.id}
            sx={{ border: 1, borderColor: 'divider', borderRadius: 1, p: 1.5 }}
          >
            <Stack spacing={1}>
              <Stack direction="row" spacing={1} alignItems="center">
                <Typography variant="body2" sx={{ fontWeight: 600 }}>
                  {translateKey(t, command.titleKey, command.id)}
                </Typography>
                {!command.idempotent && (
                  <Chip size="small" variant="outlined" label={t('integrations.idempotent')} />
                )}
              </Stack>

              {command.params.map((field) => (
                <DeviceFieldRow
                  key={field.name}
                  field={field}
                  value={current[field.name]}
                  onChange={(value) => patch(command, field.name, value)}
                  error={errors[field.name]}
                  disabled={running !== null}
                />
              ))}

              <Box>
                <Button
                  variant="outlined"
                  size="small"
                  disabled={running !== null}
                  onClick={() => void run(command)}
                  startIcon={running === command.id ? <CircularProgress size={16} /> : undefined}
                >
                  {running === command.id
                    ? t('devices.commands.running', { seconds })
                    : t('devices.commands.run')}
                </Button>
              </Box>

              {outcome && (
                <Alert severity={outcome.accepted ? 'success' : 'error'}>
                  {outcome.accepted
                    ? t('devices.commands.accepted')
                    : outcome.error || t('devices.commands.rejected')}
                  {outcome.accepted && outcome.result
                    && Object.keys(outcome.result).length > 0 && (
                      <Typography
                        variant="caption"
                        component="pre"
                        sx={{ m: 0, mt: 0.5, whiteSpace: 'pre-wrap' }}
                      >
                        {JSON.stringify(outcome.result, null, 2)}
                      </Typography>
                    )}
                </Alert>
              )}
            </Stack>
          </Box>
        )
      })}
    </Stack>
  )
}
