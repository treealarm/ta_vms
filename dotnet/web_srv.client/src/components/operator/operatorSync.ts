import {
  buildOperatorSearch,
  parseOperatorRoute,
  routeChanges,
  type OperatorRouteChanges,
  type OperatorTab,
  type ScopeMode,
} from './operatorRoute'

/** The context the URL must describe while the workplace is open. */
export type OperatorSyncState = { node: string | null; tab: OperatorTab; scope: ScopeMode }

/**
 * What one commit of the URL ↔ state sync asks the provider to do. The provider keeps `applied`
 * as the URL its state corresponds to: hydrate never lets a write happen in the same commit, and
 * a write records the URL it is about to apply first, so its own change is not read back as an
 * external one.
 */
export type OperatorSyncStep =
  | { kind: 'inactive' }
  | { kind: 'hydrate'; changes: OperatorRouteChanges; effective: boolean; applied: string }
  | { kind: 'write'; search: string; applied: string }
  | { kind: 'settled'; applied: string }

/**
 * The next step, from the URL the router has, the URL the state corresponds to and the state
 * itself. Entering the workplace (`applied === null`) always reads the URL first; an external
 * change of the URL does the same; only a state that drifted from its own URL is written back.
 * A write is canonical: the state is serialised with `buildOperatorSearch`, so a URL that spells
 * the same context differently is replaced by the canonical one.
 */
export function nextSyncStep(
  active: boolean,
  incoming: string,
  applied: string | null,
  state: OperatorSyncState,
): OperatorSyncStep {
  if (!active) return { kind: 'inactive' }

  if (applied === null || incoming !== applied) {
    const route = parseOperatorRoute(new URLSearchParams(incoming))
    const changes = routeChanges(route, { node: state.node, tab: state.tab })
    const effective =
      changes.node !== undefined
      || changes.tab !== undefined
      || (changes.scope !== undefined && changes.scope !== state.scope)
    return { kind: 'hydrate', changes, effective, applied: incoming }
  }

  const next = buildOperatorSearch({ node: state.node, tab: state.tab, scope: state.scope }).toString()
  if (next !== incoming) return { kind: 'write', search: next, applied: next }
  return { kind: 'settled', applied }
}
