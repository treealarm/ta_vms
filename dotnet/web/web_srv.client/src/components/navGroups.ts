import {
  buildOperatorSearch,
  type OperatorTab,
  type ScopeMode,
} from './operator/operatorRoute'

/**
 * Navigation descriptors, kept apart from the views so the tree can be checked without a DOM.
 *
 * A group is a collapsible branch; its items are leaves (a route), nested branches (a page that
 * also has children) or placeholders (an empty list explained in place). Slugs are route segments
 * and therefore deep links — grouping, labels and children change, these do not.
 */

export type NavIconKey =
  | 'devices' | 'device-list' | 'trash' | 'onvif-settings' | 'mediamtx'
  | 'space' | 'maps' | 'nodes'
  | 'monitors'
  | 'recording-storage' | 'storages' | 'recording' | 'schedules' | 'edge-archive'
  | 'events-analytics' | 'onvif' | 'event-routing' | 'analytics'
  | 'system' | 'deployment' | 'users' | 'integrations'
  | 'situation' | 'overview' | 'map' | 'states' | 'alarms' | 'control'
  | 'video' | 'investigations'
  | 'events-archive' | 'events' | 'object-findings' | 'gaps'

export type NavLeaf = {
  type: 'leaf'
  /** Selection identity: `slug:<slug>` for static pages, `monitor:<id>` for walls and boards. */
  key: string
  /** Route segment of a static page; dynamic leaves navigate by `target` alone. */
  slug?: string
  labelKey?: string
  /** Literal name of a wall or a board; dynamic labels do not go through i18n. */
  label?: string
  /** Full router target, query included. */
  target: string
  icon?: NavIconKey
}

export type NavBranch = {
  type: 'branch'
  key: string
  labelKey?: string
  label?: string
  children: NavNode[]
  /** A branch that is also a page: clicking the row opens it, the chevron only toggles. */
  target?: string
  icon?: NavIconKey
}

export type NavPlaceholder = { type: 'placeholder'; key: string; labelKey: string }

export type NavNode = NavLeaf | NavBranch | NavPlaceholder

export type NavGroup = {
  key: string
  titleKey: string
  items: NavNode[]
  /** A group whose only child is a page: its header is that page, with no chevron and no children. */
  slug?: string
  target?: string
  icon?: NavIconKey
}

export const slugKey = (slug: string) => `slug:${slug}`
export const monitorKey = (id: string) => `monitor:${id}`

const leaf = (
  slug: string, labelKey: string, base: string, icon?: NavIconKey,
): NavLeaf => ({
  type: 'leaf',
  key: slugKey(slug),
  slug,
  labelKey,
  target: `${base}/${slug}`,
  ...(icon ? { icon } : {}),
})

/** A group that holds a single page: keeping a lone child under a header would only add a level. */
const pageGroup = (
  key: string, slug: string, labelKey: string, base: string, icon?: NavIconKey,
): NavGroup => ({
  key,
  titleKey: labelKey,
  slug,
  target: `${base}/${slug}`,
  ...(icon ? { icon } : {}),
  items: [],
})

export const ADMIN_NAV_GROUPS: NavGroup[] = [
  {
    key: 'devices',
    titleKey: 'nav.groups.devices',
    icon: 'devices',
    items: [
      leaf('devices', 'nav.devices', '/admin', 'device-list'),
      leaf('trash', 'nav.trash', '/admin', 'trash'),
      leaf('onvif-settings', 'nav.onvifConfiguration', '/admin', 'onvif-settings'),
      leaf('mediamtx', 'nav.mediaMtx', '/admin', 'mediamtx'),
    ],
  },
  {
    key: 'space',
    titleKey: 'nav.groups.space',
    icon: 'space',
    items: [
      leaf('maps', 'nav.maps', '/admin', 'maps'),
      leaf('nodes', 'nav.nodes', '/admin', 'nodes'),
    ],
  },
  pageGroup('video', 'monitors', 'nav.monitors', '/admin', 'monitors'),
  {
    key: 'recording-storage',
    titleKey: 'nav.groups.recordingStorage',
    icon: 'recording-storage',
    items: [
      leaf('storages', 'nav.storages', '/admin', 'storages'),
      leaf('recording', 'nav.recordingProfiles', '/admin', 'recording'),
      leaf('schedules', 'nav.recordingSchedules', '/admin', 'schedules'),
      leaf('edge-archive', 'nav.edgeArchive', '/admin', 'edge-archive'),
    ],
  },
  {
    key: 'events-analytics',
    titleKey: 'nav.groups.eventsAnalytics',
    icon: 'events-analytics',
    items: [
      leaf('onvif', 'nav.onvif', '/admin', 'onvif'),
      leaf('event-routing', 'nav.eventRouting', '/admin', 'event-routing'),
      leaf('analytics', 'nav.analytics', '/admin', 'analytics'),
    ],
  },
  {
    key: 'system',
    titleKey: 'nav.groups.system',
    icon: 'system',
    items: [
      leaf('deployment', 'nav.deployment', '/admin', 'deployment'),
      leaf('users', 'nav.users', '/admin', 'users'),
      leaf('integrations', 'nav.integrations', '/admin', 'integrations'),
    ],
  },
]

/**
 * The operator's situation group: the ways of working with the selected object, as navigation
 * leaves. The list comes from `operatorTabs` in the view and is the same for every object, so the
 * outline does not change shape with the selection; a target carries the same canonical search the
 * provider writes, so following one is not followed by a rewriting round trip. The map slug stays
 * `map`: deep links already point there, and the tab is a search parameter.
 */
export type OperatorSituationOptions = {
  nodeId: string | null
  scope: ScopeMode
  tabs: readonly { key: OperatorTab; labelKey: string }[]
}

export const operatorTabKey = (tab: OperatorTab) => `operator-tab:${tab}`

const situationGroup = (options: OperatorSituationOptions): NavGroup => ({
  key: 'situation',
  titleKey: 'nav.groups.situation',
  icon: 'situation',
  items: options.tabs.map((tab) => ({
    type: 'leaf' as const,
    key: operatorTabKey(tab.key),
    labelKey: tab.labelKey,
    target: `/operator/map?${buildOperatorSearch({
      node: options.nodeId,
      tab: tab.key,
      scope: options.scope,
    }).toString()}`,
    icon: tab.key,
  })),
})

const archiveGroup: NavGroup = {
  key: 'events-archive',
  titleKey: 'nav.groups.eventsArchive',
  icon: 'events-archive',
  items: [
    leaf('events', 'nav.events', '/operator', 'events'),
    leaf('object-findings', 'nav.objectFindings', '/operator', 'object-findings'),
    leaf('gaps', 'nav.gaps', '/operator', 'gaps'),
  ],
}

const monitorTarget = (page: string, monitorId: string) =>
  `${page}?monitorId=${encodeURIComponent(monitorId)}`

/**
 * The operator tree: the selected object's tabs, then the walls as leaves of Video with the
 * investigation boards under their branch, then the archive. An empty monitor list becomes a
 * placeholder instead of hiding the group — a collapsed group with nothing inside would explain
 * less than a row that says there is nothing yet.
 */
export function operatorNavGroups(
  walls: readonly { monitorId: string; name: string }[],
  boards: readonly { monitorId: string; name: string }[],
  options: OperatorSituationOptions,
): NavGroup[] {
  const liveItems: NavNode[] = walls.length
    ? walls.map((wall) => ({
        type: 'leaf' as const,
        key: monitorKey(wall.monitorId),
        label: wall.name,
        target: monitorTarget('/operator/monitors', wall.monitorId),
      }))
    : [{ type: 'placeholder', key: 'placeholder:walls', labelKey: 'monitors.noMonitors' }]

  const boardItems: NavNode[] = boards.length
    ? boards.map((board) => ({
        type: 'leaf' as const,
        key: monitorKey(board.monitorId),
        label: board.name,
        target: monitorTarget('/operator/investigations', board.monitorId),
      }))
    : [{ type: 'placeholder', key: 'placeholder:boards', labelKey: 'monitors.noBoards' }]

  liveItems.push({
    type: 'branch',
    key: 'investigations',
    labelKey: 'nav.investigations',
    target: '/operator/investigations',
    icon: 'investigations',
    children: boardItems,
  })

  return [
    situationGroup(options),
    { key: 'video', titleKey: 'nav.groups.video', icon: 'video', items: liveItems },
    archiveGroup,
  ]
}

/** The requested monitor when it is still there, otherwise the first one, otherwise none. */
export function resolveMonitorId(
  monitors: readonly { monitorId: string }[],
  requestedId: string | null,
): string | null {
  if (requestedId && monitors.some((monitor) => monitor.monitorId === requestedId)) return requestedId
  return monitors[0]?.monitorId ?? null
}

export function operatorSelectedKey(
  route: string,
  monitors: readonly { monitorId: string; kind: 'wall' | 'investigation' }[],
  requestedMonitorId: string | null,
  tab: OperatorTab,
): string {
  // The workplace's tabs are leaves of its own; `/operator/control` redirects into one of them.
  if (route === 'control') return operatorTabKey('control')
  if (route === 'map') return operatorTabKey(tab)
  if (route === 'monitors') {
    const wallId = resolveMonitorId(
      monitors.filter((monitor) => monitor.kind === 'wall'),
      requestedMonitorId,
    )
    return wallId ? monitorKey(wallId) : slugKey('monitors')
  }
  if (route === 'investigations') {
    const boards = monitors.filter((monitor) => monitor.kind === 'investigation')
    // With no boards the branch itself is the page that is open, so it carries the selection.
    if (boards.length === 0) return 'investigations'
    const boardId = resolveMonitorId(boards, requestedMonitorId)
    return boardId ? monitorKey(boardId) : 'investigations'
  }
  return slugKey(route)
}

/**
 * Keys of the groups and branches on the path to the selected node, the node itself included when
 * it is a branch. A leaf contributes no key of its own: only branches open.
 */
export function ancestorsOf(
  groups: readonly NavGroup[],
  selectedKey: string | null,
): Set<string> {
  const opening = new Set<string>()
  if (!selectedKey) return opening

  const walk = (nodes: readonly NavNode[], trail: readonly string[]): boolean => {
    for (const node of nodes) {
      const path = [...trail, node.key]
      if (node.key === selectedKey) {
        for (const key of trail) opening.add(key)
        if (node.type === 'branch') opening.add(node.key)
        return true
      }
      if (node.type === 'branch' && walk(node.children, path)) return true
    }
    return false
  }

  for (const group of groups) {
    if (walk(group.items, [group.key])) break
  }
  return opening
}
