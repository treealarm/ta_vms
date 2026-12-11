import CameraSetupPanel from '../CameraSetupPanel'
import type { ApplyIfDirtyHandle } from '../settings/useDirtyGuard'

type Props = {
  ref?: React.Ref<ApplyIfDirtyHandle>
  cameraId: string
  /** The camera's server, from the registry summary's container id. */
  serverId: string
  onSaved: () => Promise<void>
  onRemoved: () => Promise<void>
}

/**
 * The camera's specialized editor, reached from the universal Devices list. It is the same panel
 * the Cameras tab shows — a camera has one editor, not two that drift apart.
 */
export default function CameraDeviceDetail({
  ref, cameraId, serverId, onSaved, onRemoved,
}: Props) {
  return (
    <CameraSetupPanel
      ref={ref}
      cameraId={cameraId}
      serverId={serverId}
      onSaved={onSaved}
      onRemoved={onRemoved}
    />
  )
}
