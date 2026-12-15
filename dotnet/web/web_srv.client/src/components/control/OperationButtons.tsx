import { useState } from 'react'
import { Button, Stack, Tooltip } from '@mui/material'
import { useTranslation } from 'react-i18next'

import type { GroupOperation, GroupOperationId } from '../operator/groupControl'
import BypassUntilDialog from './BypassUntilDialog'

type Props = {
  operations: readonly GroupOperation[]
  /** Which word a button uses: one object's own or a card's over several. */
  scope: 'object' | 'group'
  busy?: boolean
  /** Nothing may be sent now; the reason is the tooltip. */
  disabled?: boolean
  disabledHint?: string
  /** The operation the object is in now; a card has no single state to mark. */
  activeId?: GroupOperationId | null
  onRun: (operation: GroupOperation, until?: string | null) => void
}

/**
 * The buttons of one surface — an object's own or a group card's. Both render the same operation
 * table the same way, and the deadline picker lives here, so neither surface carries a copy of it.
 */
export default function OperationButtons({
  operations, scope, busy = false, disabled = false, disabledHint, activeId = null, onRun,
}: Props) {
  const { t } = useTranslation()
  const [pending, setPending] = useState<GroupOperation | null>(null)

  if (operations.length === 0) return null

  return (
    <>
      <Stack direction="row" spacing={1} useFlexGap flexWrap="wrap">
        {operations.map((operation) => {
          const button = (
            <Button
              key={operation.id}
              size="small"
              variant={activeId === operation.id ? 'contained' : 'outlined'}
              disabled={busy || disabled}
              onClick={() => {
                if (operation.needsUntil) setPending(operation)
                else onRun(operation)
              }}
            >
              {t(scope === 'group'
                ? operation.groupLabelKey ?? operation.labelKey
                : operation.labelKey)}
            </Button>
          )
          return disabled && disabledHint ? (
            <Tooltip key={operation.id} title={disabledHint}><span>{button}</span></Tooltip>
          ) : button
        })}
      </Stack>

      <BypassUntilDialog
        open={pending !== null}
        busy={busy}
        onClose={() => setPending(null)}
        onApply={(until) => {
          const operation = pending
          setPending(null)
          if (operation) onRun(operation, until)
        }}
      />
    </>
  )
}
