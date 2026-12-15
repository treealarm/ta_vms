import { useCallback, useEffect, useRef, useState } from 'react'
import { Alert, Stack, Typography } from '@mui/material'
import { useTranslation } from 'react-i18next'

import { getNodeArming } from '../../api/controlApi'
import { errorText } from '../../api/requestJson'
import type { ArmMode, NodeArmingDto } from '../../dto/dtos'
import { createRequestGate, type RequestGate } from '../../utils/requestGate'
import {
  guardOperationsFor,
  type GroupOperation,
  type GroupOperationId,
} from '../operator/groupControl'
import { formatUntil } from './bypassTime'
import { guardState } from './guardState'
import OperationButtons from './OperationButtons'

type Props = {
  /** The node to guard: a space, a zone, a camera or one of its parts. */
  objectId: string
  /** Re-read the surroundings after a write — a zone's arming changes every sensor under it. */
  onChanged?: () => void
  /** How often to re-read while mounted. `Watch` does not stream properties, so this is the
   * only way another operator's change reaches this screen. */
  refreshMs?: number
}

/** The node's own mode is the button it marks; the effective state is the caption beside it. */
const ACTION_FOR_MODE: Record<ArmMode, GroupOperationId> = {
  inherit: 'inherit',
  armed: 'arm',
  disarmed: 'disarm',
}

/**
 * The guard actions of one node, whatever kind it is — a space or zone, a camera, a sensor. The
 * same operation table a device row and a group card render, so a node's own surface has one
 * vocabulary and one order of buttons. An explicit on or off is the operator's own decision and
 * outranks the container it stands in; `inherit` takes the override back.
 *
 * There is no optimistic toggle on purpose: the effective arming is a property of the whole
 * ancestor chain, so only the server's answer says what really happened. The answer paints the
 * caption; the parent re-reads its own rows because a zone's arming changes every device beneath
 * it that still inherits.
 */
export default function NodeGuard({ objectId, onChanged, refreshMs = 5000 }: Props) {
  const { t, i18n } = useTranslation()
  const [arming, setArming] = useState<NodeArmingDto | null>(null)
  const [loaded, setLoaded] = useState(false)
  const [pending, setPending] = useState(false)
  const [error, setError] = useState<string | null>(null)
  // One gate per selected object: leaving the object closes its gate, so an answer for the old
  // object can never paint the new one, whichever of the two answers arrives first. Every request
  // checks its token against the gate it began on, not against whatever gate the ref holds now.
  const gate = useRef<RequestGate>(createRequestGate())

  const load = useCallback(async () => {
    const run = gate.current
    const token = run.begin()
    try {
      const next = await getNodeArming(objectId)
      if (!run.isCurrent(token)) return
      setArming(next)
      setLoaded(true)
    } catch (e) {
      if (run.isCurrent(token)) setError(errorText(e))
    }
  }, [objectId])

  useEffect(() => {
    const run = createRequestGate()
    gate.current = run
    setArming(null)
    setLoaded(false)
    setError(null)
    // A write still in flight belongs to the object that was left: it keeps running, but its
    // result is dropped by the gate, and the new object starts with no write of its own.
    setPending(false)
    void load()
    return () => run.close()
  }, [load])

  useEffect(() => {
    if (refreshMs <= 0) return
    const timer = setInterval(() => void load(), refreshMs)
    return () => clearInterval(timer)
  }, [load, refreshMs])

  const apply = async (operation: GroupOperation, until?: string | null) => {
    if (pending || arming === null) return
    const run = gate.current
    // The write's own answer is fresher than any read still in flight; only it may land.
    const token = run.begin()
    setPending(true)
    setError(null)
    let reread = false
    try {
      const updated = await operation.write({ objectId }, until)
      if (!run.isCurrent(token)) return
      if (updated) setArming(updated)
      onChanged?.()
    } catch (e) {
      if (!run.isCurrent(token)) return
      setError(errorText(e))
      // The server refused: show what is really there rather than the click. The read starts
      // after the write's token is retired, so it is the one whose answer lands.
      reread = true
    } finally {
      if (run.isCurrent(token)) setPending(false)
    }
    if (reread) void load()
  }

  if (!loaded && arming === null)
    return <Typography variant="caption" color="text.secondary">{t('control.guardLoading')}</Typography>

  if (arming === null || !arming.armable)
    return (
      <Typography variant="caption" color="text.secondary">
        {arming === null ? t('control.guardNotANode') : t('control.guardNotArmable')}
      </Typography>
    )

  const state = guardState({
    armed: arming.armed,
    source: arming.source,
    bypassed: arming.bypassed,
    bypassUntil: arming.bypassUntil,
    surface: 'container',
  })
  const label = state.timed && arming.bypassUntil
    ? t(state.labelKey, { time: formatUntil(arming.bypassUntil, i18n.language) })
    : t(state.labelKey)
  const activeId = arming.mode === '' ? null : ACTION_FOR_MODE[arming.mode]

  return (
    <Stack spacing={0.75}>
      <Stack direction="row" spacing={1} alignItems="center">
        <Typography variant="body2" color="text.secondary" sx={{ minWidth: 110 }}>
          {t('control.guard')}
        </Typography>
        <Typography
          variant="caption"
          // Green when set here, purple when an ancestor settled it, amber when an armed ancestor
          // excludes this node, grey when nothing is armed.
          color={state.color}
        >
          {label}
        </Typography>
      </Stack>
      <OperationButtons
        scope="object"
        operations={guardOperationsFor(arming.modes)}
        busy={pending}
        disabled={!arming.configured}
        disabledHint={!arming.configured ? t('control.notConfigured') : undefined}
        activeId={activeId}
        onRun={(operation, until) => void apply(operation, until)}
      />
      {error && <Alert severity="error" sx={{ fontSize: '0.8rem' }}>{error}</Alert>}
    </Stack>
  )
}
