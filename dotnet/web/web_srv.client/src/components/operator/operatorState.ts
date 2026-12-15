import { createContext, useContext } from 'react'
import type { MapMarker } from '../../dto/mapDtos'
import type { MapNodeCapabilities } from '../../dto/mapDtos'
import type { OperatorRoute, OperatorTab, ScopeMode } from './operatorRoute'

/**
 * Whether the selected node is known, still being read, or gone: a deep link may name an object
 * that was deleted or that the signed-in user cannot see, and the panel says so instead of
 * rendering an empty column.
 */
export type OperatorNodeStatus = 'loading' | 'ready' | 'missing'

/**
 * The operator's object context: which node is chosen, which tab is open, which scope the tab has
 * and what the tree/summary views need. It survives tab switches and never holds map state — the
 * space, the focus and the aim belong to `MapViewState`, so leaving the Map tab and coming back
 * does not tear the canvas down.
 */
export type OperatorContextState = {
  nodeId: string | null
  marker: MapMarker | undefined
  markers: Record<string, MapMarker>
  nodeStatus: OperatorNodeStatus
  /** `undefined` while the capability read is in flight; `null` when it failed. */
  capabilities: MapNodeCapabilities | null | undefined
  tab: OperatorTab
  scope: ScopeMode
  /** The object selected before the current one, or null when there is nothing to go back to. */
  previousNodeId: string | null
  checkedIds: Set<string>
  expanded: Set<string>
  treeCollapsed: boolean
  /** The whole left panel, navigation and tree alike; collapsed leaves only its rail. */
  navCollapsed: boolean
  /** The right details panel: collapsed leaves only its rail, never clears the selection. */
  detailsCollapsed: boolean
  /** Bumped when a node is asked to be shown in the tree: the row scrolls into view. */
  reveal: number

  /** Select a node; the active tab stays when the new node offers it. */
  selectNode: (id: string | null) => void
  selectMarker: (marker: MapMarker) => void
  /** Select a camera by id, resolving its node through the map when this store has not seen it. */
  selectCamera: (cameraId: string) => Promise<void>
  /** A camera node was clicked from the canvas or the journal. */
  selectAlarmNode: (nodeId: string) => void
  /** Go back to the object selected before the current one, clearing is a step too. */
  selectPrevious: () => void
  setTab: (tab: OperatorTab) => void
  setScope: (scope: ScopeMode) => void
  setChecked: (ids: Set<string>) => void
  setExpanded: (ids: Set<string>) => void
  setTreeCollapsed: (collapsed: boolean) => void
  setNavCollapsed: (collapsed: boolean) => void
  setDetailsCollapsed: (collapsed: boolean) => void
  /** Unfold the path down to a node and scroll the tree to it; it is not selected. */
  showInTree: (id: string) => Promise<void>
}

export type OperatorContextInitial = Pick<OperatorRoute, 'node' | 'tab' | 'scope'>

export const OperatorContext = createContext<OperatorContextState | null>(null)

export function useOperatorContext(): OperatorContextState {
  const state = useContext(OperatorContext)
  if (!state) throw new Error('useOperatorContext outside OperatorContextProvider')
  return state
}
