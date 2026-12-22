import { useMemo, useState } from 'react'
import { Box, Collapse, IconButton, List, ListItemButton, Typography } from '@mui/material'
import type { SvgIconComponent } from '@mui/icons-material'
import AccountTreeIcon from '@mui/icons-material/AccountTree'
import AltRouteIcon from '@mui/icons-material/AltRoute'
import AnalyticsIcon from '@mui/icons-material/Analytics'
import ArchiveIcon from '@mui/icons-material/Archive'
import ChevronRightIcon from '@mui/icons-material/ChevronRight'
import CenterFocusStrongIcon from '@mui/icons-material/CenterFocusStrong'
import CloudUploadIcon from '@mui/icons-material/CloudUpload'
import DashboardIcon from '@mui/icons-material/Dashboard'
import DeleteOutlineIcon from '@mui/icons-material/DeleteOutline'
import DevicesOtherIcon from '@mui/icons-material/DevicesOther'
import ExpandMoreIcon from '@mui/icons-material/ExpandMore'
import ExploreIcon from '@mui/icons-material/Explore'
import ExtensionIcon from '@mui/icons-material/Extension'
import HistoryIcon from '@mui/icons-material/History'
import ListAltIcon from '@mui/icons-material/ListAlt'
import MapIcon from '@mui/icons-material/Map'
import MonitorIcon from '@mui/icons-material/Monitor'
import NotificationsActiveIcon from '@mui/icons-material/NotificationsActive'
import PeopleIcon from '@mui/icons-material/People'
import ReportProblemIcon from '@mui/icons-material/ReportProblem'
import RocketLaunchIcon from '@mui/icons-material/RocketLaunch'
import RouterIcon from '@mui/icons-material/Router'
import ScheduleIcon from '@mui/icons-material/Schedule'
import SearchIcon from '@mui/icons-material/Search'
import SensorsIcon from '@mui/icons-material/Sensors'
import SettingsIcon from '@mui/icons-material/Settings'
import SettingsInputAntennaIcon from '@mui/icons-material/SettingsInputAntenna'
import SettingsRemoteIcon from '@mui/icons-material/SettingsRemote'
import StorageIcon from '@mui/icons-material/Storage'
import TravelExploreIcon from '@mui/icons-material/TravelExplore'
import TuneIcon from '@mui/icons-material/Tune'
import VideocamIcon from '@mui/icons-material/Videocam'
import VideoLibraryIcon from '@mui/icons-material/VideoLibrary'
import { useTranslation } from 'react-i18next'

import { ancestorsOf, slugKey } from './navGroups'
import type { NavBranch, NavGroup, NavIconKey, NavLeaf, NavNode } from './navGroups'

type Props = {
  groups: readonly NavGroup[]
  /** `slug:<slug>` or `monitor:<id>`; null when the route names nothing in the tree. */
  selectedKey: string | null
  onSelect: (item: NavLeaf) => void
  /** A branch that is also a page — its row navigates, its chevron toggles. */
  onBranchTarget?: (branch: NavBranch) => void
}

const INDENT = 1.5
const ICON_COLUMN = 3
const EMPTY_OVERRIDES: ReadonlyMap<string, boolean> = new Map()

const NAV_ICONS: Record<NavIconKey, SvgIconComponent> = {
  devices: DevicesOtherIcon,
  'device-list': VideocamIcon,
  trash: DeleteOutlineIcon,
  'onvif-settings': SettingsInputAntennaIcon,
  mediamtx: RouterIcon,
  space: ExploreIcon,
  maps: MapIcon,
  nodes: AccountTreeIcon,
  monitors: MonitorIcon,
  'recording-storage': VideoLibraryIcon,
  storages: StorageIcon,
  recording: TuneIcon,
  schedules: ScheduleIcon,
  'edge-archive': CloudUploadIcon,
  'events-analytics': NotificationsActiveIcon,
  onvif: SensorsIcon,
  'event-routing': AltRouteIcon,
  analytics: AnalyticsIcon,
  system: SettingsIcon,
  deployment: RocketLaunchIcon,
  users: PeopleIcon,
  integrations: ExtensionIcon,
  situation: CenterFocusStrongIcon,
  overview: DashboardIcon,
  map: MapIcon,
  states: ListAltIcon,
  alarms: NotificationsActiveIcon,
  control: SettingsRemoteIcon,
  video: VideocamIcon,
  investigations: TravelExploreIcon,
  'events-archive': ArchiveIcon,
  events: HistoryIcon,
  'object-findings': SearchIcon,
  gaps: ReportProblemIcon,
}

function NavIcon({ name }: { name: NavIconKey }) {
  const Icon = NAV_ICONS[name]
  return <Icon sx={{ fontSize: 18 }} />
}

/**
 * The vertical navigation tree shared by both views. A group header is a branch that only
 * expands and collapses; its items are indented behind a guide line. Only the group of the open
 * route starts expanded, so the panel reads as a short outline instead of a flat list.
 */
export default function GroupedNav({ groups, selectedKey, onSelect, onBranchTarget }: Props) {
  const { t } = useTranslation()
  // Which branches open is derived, not stored: the branches on the way to the selection open by
  // themselves, and a click only records an override for the route it was made on. Selecting
  // something else drops the overrides, so the panel always reads as the current route's outline.
  const forcedOpen = useMemo(() => ancestorsOf(groups, selectedKey), [groups, selectedKey])
  const [overrideState, setOverrideState] = useState<{
    selectedKey: string | null
    overrides: Map<string, boolean>
  }>(() => ({ selectedKey, overrides: new Map() }))
  const overrides = overrideState.selectedKey === selectedKey ? overrideState.overrides : EMPTY_OVERRIDES

  const isOpen = (key: string) => overrides.get(key) ?? forcedOpen.has(key)

  const setOpen = (key: string, open: boolean) => {
    setOverrideState((previous) => {
      const base = previous.selectedKey === selectedKey ? previous.overrides : EMPTY_OVERRIDES
      const next = new Map(base)
      next.set(key, open)
      return { selectedKey, overrides: next }
    })
  }

  const toggle = (key: string) => setOpen(key, !isOpen(key))

  const labelOf = (node: NavLeaf | NavBranch) =>
    node.label ?? (node.labelKey ? t(node.labelKey) : '')

  const renderNodes = (nodes: readonly NavNode[], depth: number) =>
    nodes.map((node) => {
      if (node.type === 'placeholder') {
        return (
          <Typography
            key={node.key}
            variant="caption"
            color="text.disabled"
            noWrap
            sx={{ display: 'block', pl: 0.5 + depth * INDENT + ICON_COLUMN, pr: 1, py: 0.5 }}
          >
            {t(node.labelKey)}
          </Typography>
        )
      }

      if (node.type === 'leaf') {
        const selected = selectedKey === node.key
        return (
          <ListItemButton
            key={node.key}
            selected={selected}
            aria-current={selected ? 'page' : undefined}
            onClick={() => onSelect(node)}
            sx={{ pl: 0.5 + depth * INDENT, pr: 0.5, py: 0.1, minHeight: 30, borderRadius: 1 }}
          >
            <Box
              sx={{
                width: ICON_COLUMN * 8,
                flexShrink: 0,
                display: 'flex',
                alignItems: 'center',
                justifyContent: 'center',
                color: selected ? 'text.primary' : 'text.secondary',
              }}
            >
              {node.icon && <NavIcon name={node.icon} />}
            </Box>
            <Typography
              variant="body2"
              noWrap
              title={labelOf(node)}
              sx={{ flex: 1, minWidth: 0, ml: 0.75, fontWeight: selected ? 600 : 400 }}
            >
              {labelOf(node)}
            </Typography>
          </ListItemButton>
        )
      }

      const open = isOpen(node.key)
      const selected = selectedKey === node.key
      return (
        <Box key={node.key}>
          <ListItemButton
            selected={selected}
            aria-expanded={open}
            onClick={() => {
              if (node.target && onBranchTarget) {
                setOpen(node.key, true)
                onBranchTarget(node)
              } else {
                toggle(node.key)
              }
            }}
            sx={{ pl: 0.5 + depth * INDENT, pr: 0.5, py: 0.1, minHeight: 30, borderRadius: 1 }}
          >
            <Box sx={{ width: ICON_COLUMN * 8, flexShrink: 0, display: 'flex', alignItems: 'center' }}>
              <IconButton
                size="small"
                sx={{ p: 0 }}
                onClick={(event) => {
                  event.stopPropagation()
                  toggle(node.key)
                }}
              >
                {open ? <ExpandMoreIcon sx={{ fontSize: 16 }} /> : <ChevronRightIcon sx={{ fontSize: 16 }} />}
              </IconButton>
            </Box>
            {node.icon && (
              <Box sx={{ display: 'flex', flexShrink: 0, mr: 0.5, color: 'text.secondary' }}>
                <NavIcon name={node.icon} />
              </Box>
            )}
            <Typography
              variant="body2"
              noWrap
              title={labelOf(node)}
              sx={{ flex: 1, minWidth: 0, ml: node.icon ? 0 : 0.75, fontWeight: selected ? 600 : 400 }}
            >
              {labelOf(node)}
            </Typography>
          </ListItemButton>
          <Collapse in={open} unmountOnExit>
            <Box sx={{ ml: 1.5, borderLeft: 1, borderColor: 'divider', pl: 0.25 }}>
              {renderNodes(node.children, depth + 1)}
            </Box>
          </Collapse>
        </Box>
      )
    })

  return (
    <Box sx={{ flex: 1, minHeight: 0, overflowY: 'auto', px: 0.5, pt: 1 }}>
      <List dense disablePadding>
        {groups.map((group) => {
          // A group that holds one page is that page: no chevron, no children, the header opens it.
          if (group.target && group.slug) {
            const target = group.target
            const slug = group.slug
            const selected = selectedKey === slugKey(slug)
            return (
              <ListItemButton
                key={group.key}
                selected={selected}
                aria-current={selected ? 'page' : undefined}
                onClick={() => onSelect({ type: 'leaf', key: slugKey(slug), slug, target })}
                sx={{ minHeight: 32, px: 1, py: 0.25, borderRadius: 1, mb: 0.5 }}
              >
                <Box
                  sx={{
                    width: ICON_COLUMN * 8,
                    flexShrink: 0,
                    display: 'flex',
                    alignItems: 'center',
                    justifyContent: 'center',
                    color: selected ? 'text.primary' : 'text.secondary',
                  }}
                >
                  {group.icon && <NavIcon name={group.icon} />}
                </Box>
                <Typography
                  variant="caption"
                  noWrap
                  title={t(group.titleKey)}
                  sx={{
                    flex: 1,
                    minWidth: 0,
                    ml: 0.75,
                    fontWeight: 700,
                    fontSize: '0.65rem',
                    letterSpacing: 0.6,
                    textTransform: 'uppercase',
                    color: selected ? 'text.primary' : 'text.secondary',
                  }}
                >
                  {t(group.titleKey)}
                </Typography>
              </ListItemButton>
            )
          }

          const open = isOpen(group.key)
          return (
            <Box key={group.key} sx={{ mb: 0.5 }}>
              <ListItemButton
                aria-expanded={open}
                onClick={() => toggle(group.key)}
                sx={{
                  minHeight: 32,
                  px: 1,
                  py: 0.25,
                  borderRadius: 1,
                  bgcolor: open ? 'action.hover' : 'transparent',
                }}
              >
                <Box sx={{ width: ICON_COLUMN * 8, flexShrink: 0, display: 'flex', alignItems: 'center' }}>
                  {open
                    ? <ExpandMoreIcon sx={{ fontSize: 16, color: 'text.secondary' }} />
                    : <ChevronRightIcon sx={{ fontSize: 16, color: 'text.secondary' }} />}
                </Box>
                {group.icon && (
                  <Box sx={{ display: 'flex', flexShrink: 0, mr: 0.5, color: 'text.secondary' }}>
                    <NavIcon name={group.icon} />
                  </Box>
                )}
                <Typography
                  variant="caption"
                  noWrap
                  sx={{
                    flex: 1,
                    minWidth: 0,
                    ml: group.icon ? 0 : 0.5,
                    fontWeight: 700,
                    fontSize: '0.65rem',
                    letterSpacing: 0.6,
                    textTransform: 'uppercase',
                    color: 'text.secondary',
                  }}
                >
                  {t(group.titleKey)}
                </Typography>
              </ListItemButton>
              <Collapse in={open} unmountOnExit>
                <Box sx={{ ml: 1.5, borderLeft: 1, borderColor: 'divider', pl: 0.25 }}>
                  {renderNodes(group.items, 1)}
                </Box>
              </Collapse>
            </Box>
          )
        })}
      </List>
    </Box>
  )
}
