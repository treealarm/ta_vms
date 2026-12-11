import { useRef, useState } from 'react'
import { Alert, Box, Button, Chip, CircularProgress, Stack, Typography } from '@mui/material'
import { useTranslation } from 'react-i18next'
import { executeDeviceCommand } from '../../api/devicesApi'
import { errorText } from '../../api/requestJson'
import type { IntegrationCommandDto, IntegrationKindDto } from '../../dto/dtos'
import {
  fieldsToConfig, initialFieldValues, validateFields, type DeviceFormValues,
} from '../../devices/deviceForm'
import {
  nextAttempt, requiresRepeatConfirmation,
  type CommandAttempt, type CommandAttemptOutcome,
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

type AttemptState = {
  attempt: CommandAttempt | null
  outcome: CommandAttemptOutcome | null
}

/**
 * The commands a manifest-driven kind declares, as one card each. The parameters are the same
 * field renderer the configuration form uses. An unresolved attempt — a timeout, a 503, a lost
 * response — is repeated with the same request_id, so the adapter returns what it already did
 * instead of doing it twice; a definite result starts a new attempt, and a non-idempotent command
 * asks before repeating the action.
 */
export default function DeviceCommands({ deviceId, enabled, descriptor, nodeId }: Props) {
  const { t } = useTranslation()
  const confirm = useConfirm()
  const commands = descriptor?.commands ?? []

  const [values, setValues] = useState<Record<string, DeviceFormValues>>({})
  const [running, setRunning] = useState<string | null>(null)
  const [seconds, setSeconds] = useState(0)
  const [outcomes, setOutcomes] = useState<Record<string, Outcome>>({})
  const attempts = useRef<Record<string, AttemptState>>({})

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

    const state = attempts.current[command.id] ?? { attempt: null, outcome: null }
    if (requiresRepeatConfirmation(command.idempotent, state.outcome)) {
      const confirmed = await confirm({
        title: translateKey(t, command.titleKey, command.id),
        message: t('devices.commands.repeat'),
        danger: true,
      })
      if (!confirmed) return
    }

    const params = fieldsToConfig(command.params, current)
    const attempt = nextAttempt(
      state.attempt, command.id, params, state.outcome, crypto.randomUUID(),
    )
    attempts.current[command.id] = { attempt, outcome: null }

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
      attempts.current[command.id] = { attempt, outcome }
      setOutcomes((previous) => ({
        ...previous,
        [command.id]: {
          accepted: response.accepted,
          error: response.error,
          result: response.result,
        },
      }))
    } catch (e) {
      // The adapter may or may not have run it: the next click keeps this request_id.
      attempts.current[command.id] = { attempt, outcome: 'error' }
      setOutcomes((previous) => ({
        ...previous,
        [command.id]: { accepted: false, error: errorText(e) },
      }))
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
