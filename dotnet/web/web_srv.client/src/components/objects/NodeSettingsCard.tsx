import { Fragment, useEffect, useState } from 'react'
import { Divider } from '@mui/material'
import { getControlObject } from '../../api/controlApi'
import type { ApplyIfDirtyHandle } from '../settings/useDirtyGuard'
import ObjectSettingsCard from './ObjectSettingsCard'

/**
 * The settings card for a node an administrator selected — in the logical tree, on the map, or as
 * a picture. Only an object that takes part in arming answers: a camera and a digital input declare
 * arming modes, a relay and a space do not, and the card is not drawn for them rather than failing
 * on a click. The control object's `kind` names the wire shape (`device`), not the device kind, so
 * the capability is what decides.
 *
 * `divider` is for a panel that holds other forms: the separator belongs to the card, so it comes
 * and goes with it rather than standing over nothing.
 */
export default function NodeSettingsCard(
  { nodeId, divider, ref, onDirtyChange }: {
    nodeId: string
    divider?: boolean
    /** Forwarded to the card, which registers its save-on-leave contract. */
    ref?: React.Ref<ApplyIfDirtyHandle>
    onDirtyChange?: (dirty: boolean) => void
  }) {
  // The answer keeps the node it belongs to: the previous node's mode is not this one's, and the
  // card stays hidden until this node answers.
  const [answer, setAnswer] = useState<{ nodeId: string; armable: boolean } | null>(null)

  useEffect(() => {
    let live = true
    void getControlObject(nodeId)
      .then((row) => {
        if (live) {
          setAnswer({
            nodeId,
            armable: (row?.capabilities?.armingModes?.length ?? 0) > 0,
          })
        }
      })
      .catch(() => { if (live) setAnswer({ nodeId, armable: false }) })
    return () => { live = false }
  }, [nodeId])

  const armable = answer?.nodeId === nodeId ? answer.armable : undefined

  if (!armable)
    return null

  return (
    <Fragment>
      {divider ? <Divider /> : null}
      <ObjectSettingsCard nodeId={nodeId} ref={ref} onDirtyChange={onDirtyChange} />
    </Fragment>
  )
}
