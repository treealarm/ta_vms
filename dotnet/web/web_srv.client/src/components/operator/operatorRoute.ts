/**
 * The operator workplace's URL, kept as pure functions so the restore rules are checkable without
 * a DOM: `?node=<id>&tab=<tab>[&scope=all]`. The slug stays `/operator/map` — deep links already
 * point there — and `/operator/control` is a redirect into the same place.
 */

export const OPERATOR_TABS = ['overview', 'map', 'states', 'alarms', 'control'] as const

export type OperatorTab = (typeof OPERATOR_TABS)[number]

/** `context` is the selected object; `all` is the whole visible queue or control surface. */
export type ScopeMode = 'context' | 'all'

export type OperatorRoute = {
  node: string | null
  tab: OperatorTab | null
  /** Meaningful only beside the tabs that have two modes; null everywhere else. */
  scope: ScopeMode | null
}

export const DEFAULT_TAB: OperatorTab = 'overview'
export const LAST_NODE_KEY = 'maps.operator.node'

export function isOperatorTab(value: string | null): value is OperatorTab {
  return !!value && (OPERATOR_TABS as readonly string[]).includes(value)
}

/** The tabs whose `scope` parameter means something; every other tab carries none. */
export function scopeApplies(tab: OperatorTab): boolean {
  // The control tab acts on the selected object alone: there is no area to widen.
  return tab === 'alarms'
}

export function parseOperatorRoute(params: URLSearchParams): OperatorRoute {
  const node = params.get('node') || null
  const requestedTab = params.get('tab')
  const tab = isOperatorTab(requestedTab) ? requestedTab : null
  const scope = tab && scopeApplies(tab) && params.get('scope') === 'all' ? 'all' : null
  return { node, tab, scope }
}

/** The state an externally changed URL asks the workplace to take. */
export type OperatorRouteChanges = {
  node?: string
  tab?: OperatorTab
  scope?: ScopeMode
}

/**
 * What a URL changed from outside the workplace asks of the current state. `node` and `tab` are
 * deep-link targets: an absent one leaves the operator's current choice alone. `scope` is a mode,
 * not a target — an absent `scope` beside a tab that has two modes means the context mode — so a
 * deep link can leave "All" as well as enter it.
 */
export function routeChanges(
  route: OperatorRoute,
  current: { node: string | null; tab: OperatorTab },
): OperatorRouteChanges {
  const changes: OperatorRouteChanges = {}
  if (route.node && route.node !== current.node) changes.node = route.node
  if (route.tab && route.tab !== current.tab) changes.tab = route.tab

  const tab = route.tab ?? current.tab
  if (scopeApplies(tab)) changes.scope = route.scope === 'all' ? 'all' : 'context'
  return changes
}

export function buildOperatorSearch(route: OperatorRoute): URLSearchParams {
  const params = new URLSearchParams()
  if (route.node) params.set('node', route.node)
  if (route.tab) params.set('tab', route.tab)
  // A scope on a tab that has no two modes is dropped, not carried: it would claim a meaning the
  // tab does not have.
  if (route.tab && scopeApplies(route.tab) && route.scope === 'all') params.set('scope', 'all')
  return params
}

export function readLastNode(): string | null {
  try {
    return localStorage.getItem(LAST_NODE_KEY)
  } catch {
    return null
  }
}

export function writeLastNode(id: string | null): void {
  try {
    if (id) localStorage.setItem(LAST_NODE_KEY, id)
    else localStorage.removeItem(LAST_NODE_KEY)
  } catch {
    /* private mode */
  }
}
