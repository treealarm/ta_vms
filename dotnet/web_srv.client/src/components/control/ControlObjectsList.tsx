import {
  Chip, List, ListItemButton, ListItemIcon, ListItemText, ListSubheader,
} from '@mui/material'
import PowerOutlinedIcon from '@mui/icons-material/PowerOutlined'
import SensorsOutlinedIcon from '@mui/icons-material/SensorsOutlined'
import VideocamOutlinedIcon from '@mui/icons-material/VideocamOutlined'
import ShieldIcon from '@mui/icons-material/Shield'
import ShieldOutlinedIcon from '@mui/icons-material/ShieldOutlined'
import { useTranslation } from 'react-i18next'
import type { ControlObjectDto, ControlObjectKind } from '../../dto/dtos'
import { guardInheritedColor } from '../../theme/ntTheme'

/**
 * The control surface as one grouped list: cameras, sensors and relays are one set of objects but
 * a reader scans one kind at a time. A row states what its object says; the switch lives in the
 * pane beside it, so scanning a space cannot switch a relay by accident.
 */
export default function ControlObjectsList({
  rows, selectedId, onSelect,
}: {
  rows: ControlObjectDto[]
  selectedId: string | null
  onSelect: (row: ControlObjectDto) => void
}) {
  const { t } = useTranslation()
  const order: ControlObjectKind[] = ['camera', 'digital_input', 'relay']
  const groups = order
    .map((kind) => ({ kind, rows: rows.filter((row) => row.kind === kind) }))
    .filter((group) => group.rows.length > 0)

  return (
    <>
      {groups.map((group) => (
        <List
          key={group.kind}
          dense
          disablePadding
          subheader={(
            <ListSubheader disableSticky sx={{ lineHeight: 2, bgcolor: 'transparent' }}>
              {`${t(groupTitle(group.kind))} (${group.rows.length})`}
            </ListSubheader>
          )}
        >
          {group.rows.map((row) => (
            <ListItemButton
              key={row.objectId}
              selected={row.objectId === selectedId}
              onClick={() => onSelect(row)}
            >
              <ListItemIcon sx={{ minWidth: 32 }}>{kindIcon(row)}</ListItemIcon>
              <ListItemText
                primary={row.name}
                secondary={row.kind === 'camera' ? row.spaceName : row.cameraName}
                primaryTypographyProps={{ noWrap: true }}
                secondaryTypographyProps={{ noWrap: true }}
              />
              {row.kind === 'relay' ? (
                <Chip
                  size="small"
                  variant="outlined"
                  color={row.state === 'active' ? 'warning' : 'default'}
                  label={row.state === 'active' ? t('control.stateActive') : t('control.stateInactive')}
                />
              ) : row.hasArming ? (
                row.bypassed
                  // Amber: the zone is armed but this object is excluded from it.
                  ? <ShieldOutlinedIcon
                      fontSize="small"
                      sx={{ color: 'warning.main' }}
                      titleAccess={t('control.guardBypassed')}
                    />
                  : row.armed
                    // Purple when a zone settled it, green when it was set here.
                    ? <ShieldIcon
                        fontSize="small"
                        color="success"
                        sx={row.armingSource === 'space' ? { color: guardInheritedColor } : undefined}
                        titleAccess={t('control.guard')}
                      />
                    : <ShieldOutlinedIcon fontSize="small" color="disabled" titleAccess={t('control.guard')} />
              ) : null}
            </ListItemButton>
          ))}
        </List>
      ))}
    </>
  )
}

function groupTitle(kind: ControlObjectKind) {
  if (kind === 'camera') return 'control.kindCamera'
  if (kind === 'relay') return 'control.kindRelay'
  return 'control.kindSensor'
}

function kindIcon(row: ControlObjectDto) {
  if (row.kind === 'camera') return <VideocamOutlinedIcon fontSize="small" />
  if (row.kind === 'relay') return <PowerOutlinedIcon fontSize="small" />
  return <SensorsOutlinedIcon fontSize="small" />
}
