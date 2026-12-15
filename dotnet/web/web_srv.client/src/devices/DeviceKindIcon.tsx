import type { SvgIconComponent } from '@mui/icons-material'
import CameraAltIcon from '@mui/icons-material/CameraAlt'
import DeviceHubIcon from '@mui/icons-material/DeviceHub'
import LocalFireDepartmentIcon from '@mui/icons-material/LocalFireDepartment'
import SensorsIcon from '@mui/icons-material/Sensors'

/**
 * The manifest's icon name as an MUI icon. An unknown name gets the generic device icon rather
 * than an empty square: a new adapter's manifest must not make the list look broken.
 */
const ICONS: Record<string, SvgIconComponent> = {
  camera: CameraAltIcon,
  sensor: SensorsIcon,
  fire: LocalFireDepartmentIcon,
  panel: LocalFireDepartmentIcon,
}

export default function DeviceKindIcon({
  icon,
  fontSize = 'small',
}: {
  icon?: string | null
  fontSize?: 'small' | 'medium'
}) {
  const Icon = (icon ? ICONS[icon] : undefined) ?? DeviceHubIcon
  return <Icon fontSize={fontSize} />
}
