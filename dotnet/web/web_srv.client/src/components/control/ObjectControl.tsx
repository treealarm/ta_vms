import { useEffect, useState } from 'react'
import { Alert, Box, Chip, Stack, Typography } from '@mui/material'
import { useTranslation } from 'react-i18next'

import { errorText } from '../../api/requestJson'
import type { ControlObjectDto, NodeArmingDto } from '../../dto/dtos'
import {
  operationsFor,
  type GroupOperation,
  type GroupOperationId,
} from '../operator/groupControl'
import { formatUntil } from './bypassTime'
import { guardState } from './guardState'
import OperationButtons from './OperationButtons'

type Props = {
  row: ControlObjectDto
  /** Re-read the list after an action lands, so the row and its neighbours tell the truth. */
  onChanged: () => void
  /** Show what the object is: the panel's detail pane does, the map's inspector already has. */
  heading?: boolean
}

/**
 * What an operator can do with one object, and what it currently says. One component for the
 * Control panel, the object overview and the map's inspector, so every surface acts through the
 * same commands:
 *
 *  - the guard actions of a camera or a sensor (`SetNodeArming`, the one facade — a camera
 *    delegates to VmsCfg's flag and an input to its arm_mode),
 *  - a relay's state (VmsOnvif), which is never "arming": a relay is switched, not guarded.
 *
 * The buttons are the same operation table a group card renders, and the current mode is the one
 * marked: one row, one way of being driven. A click is not painted optimistically — the effective
 * arming is a property of the whole ancestor chain, so only the server's answer says what
 * happened. The row is re-read after it lands.
 */
export default function ObjectControl({ row, onChanged, heading = false }: Props) {
  const { t, i18n } = useTranslation()
  const [applied, setApplied] = useState<NodeArmingDto | null>(null)
  const [pending, setPending] = useState(false)
  const [error, setError] = useState<string | null>(null)

  // What the effective arming resolves to; a relay's state is a caption of its own.
  const value = applied?.armed ?? row.armed
  const source = applied?.source ?? row.armingSource
  const bypassed = applied?.bypassed ?? row.bypassed
  const bypassUntil = applied?.bypassUntil ?? row.bypassUntil
  const state = guardState({
    armed: value,
    source,
    bypassed,
    bypassUntil,
    surface: 'device',
  })

  // A different object must not inherit the previous one's answer or error.
  useEffect(() => {
    setApplied(null)
    setError(null)
  }, [row.objectId])

  const run = async (operation: GroupOperation, until?: string | null) => {
    setPending(true)
    setError(null)
    try {
      const answer = await operation.write(row, until)
      if (answer !== undefined) setApplied(answer)
      onChanged()
    } catch (e) {
      setError(errorText(e))
      setApplied(null)
      onChanged()
    } finally {
      setPending(false)
    }
  }

  const label = state.timed && bypassUntil
    ? t(state.labelKey, { time: formatUntil(bypassUntil, i18n.language) })
    : t(state.labelKey)

  // The capability says what the row can be asked to do; the availability says whether it may be
  // asked now. Nothing to write the mode to, or no right to write it: the actions are shown, not
  // usable, with the reason in the tooltip instead of a click that fails.
  const guardable = row.capabilities.armingModes.length > 0
  const blockedReason =
    guardable && !row.configured
      ? t('control.notConfigured')
      : !row.canControl
        ? t('onvifSettings.deviceIoNoControl')
        : null

  const actions = operationsFor(row)
  // The own mode is the decision set here; the effective state may be inherited from a parent.
  const ownMode = applied?.mode ?? row.armMode
  const activeGuardAction: GroupOperationId | null =
    ownMode === 'armed' ? 'arm'
      : ownMode === 'disarmed' ? 'disarm'
        : ownMode === 'inherit' ? 'inherit'
          : null
  const activeRelayAction: GroupOperationId | null =
    row.state === 'active' ? 'relayOn'
      : row.state === 'inactive' ? 'relayOff'
        : null

  // Only a contact has a state apart from its action: a relay's is the block's own caption.
  const stateLabel = row.kind === 'digital_input'
    ? row.state === 'open'
      ? t('control.stateOpen')
      : row.state === 'closed'
        ? t('control.stateClosed')
        : t('control.stateUnknown')
    : null

  const relayLabel = row.state === 'active'
    ? t('control.stateActive')
    : row.state === 'inactive'
      ? t('control.stateInactive')
      : t('control.stateUnknown')

  return (
    <Stack spacing={1.25}>
      {heading && (
        <Box>
          <Typography variant="subtitle1" fontWeight={600}>{row.name}</Typography>
          <Typography variant="caption" color="text.secondary">
            {i18n.exists(`control.kindLabel.${row.kind}`) ? t(`control.kindLabel.${row.kind}`) : row.kind}
            {row.deviceName && row.kind !== 'device' ? ` · ${row.deviceName}` : ''}
            {row.spaceName ? ` · ${row.spaceName}` : ''}
          </Typography>
        </Box>
      )}

      {stateLabel !== null && (
        <Stack direction="row" spacing={1} alignItems="center">
          <Typography variant="body2" color="text.secondary" sx={{ minWidth: 110 }}>
            {t('control.state')}
          </Typography>
          <Chip
            size="small"
            variant="outlined"
            color={row.state === 'active' || row.state === 'closed' ? 'warning' : 'default'}
            label={stateLabel}
          />
        </Stack>
      )}

      {guardable && (
        <Stack spacing={0.75}>
          <Stack direction="row" spacing={1} alignItems="center">
            <Typography variant="body2" color="text.secondary" sx={{ minWidth: 110 }}>
              {t('control.guard')}
            </Typography>
            <Typography
              variant="caption"
              // Grey when it is not on guard, amber when an armed zone excludes it, purple when a
              // zone settled the guard, green when it was set here.
              color={state.color}
              title={t('onvifSettings.deviceIoGuardHint')}
            >
              {label}
            </Typography>
          </Stack>
          <OperationButtons
            scope="object"
            operations={actions}
            busy={pending}
            disabled={blockedReason !== null}
            disabledHint={blockedReason ?? undefined}
            activeId={activeGuardAction}
            onRun={(operation, until) => void run(operation, until)}
          />
        </Stack>
      )}

      {row.capabilities.relayOutput && (
        <Stack spacing={0.75}>
          <Stack direction="row" spacing={1} alignItems="center">
            <Typography variant="body2" color="text.secondary" sx={{ minWidth: 110 }}>
              {t('control.relay')}
            </Typography>
            <Typography
              variant="caption"
              color={row.state === 'active' ? 'warning.main' : 'text.secondary'}
            >
              {relayLabel}
            </Typography>
          </Stack>
          <OperationButtons
            scope="object"
            operations={actions}
            busy={pending}
            disabled={blockedReason !== null}
            disabledHint={blockedReason ?? undefined}
            activeId={activeRelayAction}
            onRun={(operation, until) => void run(operation, until)}
          />
        </Stack>
      )}

      {row.kind === 'digital_input' && row.alarmEnabled && (
        <Typography variant="caption" color="text.secondary">{t('control.alarmEnabled')}</Typography>
      )}

      {error && <Alert severity="error" sx={{ fontSize: '0.8rem' }}>{error}</Alert>}
    </Stack>
  )
}
