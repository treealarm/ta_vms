import { createContext, useContext } from 'react'
import type { GeoPointDto } from '../../dto/dtos'
import type { MapFocus } from '../../map/SpaceCanvas'

/** What the next click on the map does. `text` and `picture` are single-click tools of their own. */
export type Mode =
  | 'select' | 'landmark' | 'plan' | 'point' | 'line' | 'polygon' | 'footprint' | 'text' | 'picture'

/**
 * What is selected beside the map: a camera's placement, a landmark or a nested space's footprint
 * from the spatial half, or any map node — a drawn shape, a diagram — from the map's own tree.
 */
export type Selection =
  | { kind: 'camera' | 'landmark' | 'footprint' | 'node'; id: string }
  | null

/**
 * The modes that draw a shape click by click instead of acting on what is already there. A
 * footprint is drawn the same way, but what it draws is an outline of a space rather than a node.
 */
export const DRAW_MODES: Mode[] = ['point', 'line', 'polygon', 'footprint']

/**
 * A device or one of its parts picked from the palette: the next click on the map places it.
 * A whole device carries `deviceId` and gets a placement row; a part has none, and the click
 * makes an ordinary replica of its node.
 */
export type PendingNode = {
  /** The node the click places: a device's canonical node, or a part's. */
  nodeId: string
  name: string
  /** The registry kind of a device, or the part kind of a part. */
  kind: string
  /** The device the placement belongs to; absent for a part. */
  deviceId?: string
}

/**
 * Which property tab beside the map is open: the space's own, what the selection is in this canvas
 * (a camera's placement, a landmark, a footprint, a diagram element), the selected node itself —
 * its name, look and properties, the same form whichever panel selected it — and its rights.
 */
export type SideTab = 'space' | 'selection' | 'object' | 'rights'

export type EditorState = {
  mode: Mode
  setMode: (mode: Mode) => void
  selection: Selection
  /** Selecting something opens the Selection tab; clearing leaves the tabs where they are. */
  setSelection: (selection: Selection) => void
  /**
   * A device or a part picked from the list; the next click on the map places it. One at a time
   * with the diagram tools below.
   */
  pendingNode: PendingNode | null
  setPendingNode: (node: PendingNode | null) => void
  /**
   * A device whose diagram was asked for on the canvas: the next click puts the diagram there,
   * the way a click puts the device itself. One at a time with `pendingNode`.
   */
  pendingDiagramId: string | null
  setPendingDiagramId: (cameraId: string | null) => void
  /**
   * A new diagram asked for from the node list: the next click on the map puts it there, the way a
   * click places a device. One at a time with the placements above.
   */
  pendingNewDiagram: boolean
  setPendingNewDiagram: (pending: boolean) => void
  focus: MapFocus | null
  /** Pans the map to the point; the same point again pans again. */
  focusOn: (at: GeoPointDto) => void
  /** Picks an object from a list: selects it, drops any tool, and brings it into view. */
  select: (kind: NonNullable<Selection>['kind'], id: string, at: GeoPointDto) => void
  sideTab: SideTab
  setSideTab: (tab: SideTab) => void
  /**
   * A node picked beside the map, asked to be shown in the tree: the sidebar opens its Nodes tab,
   * unfolds the path down to it and scrolls there. `seq` repeats the ask for the same node.
   */
  revealed: { id: string; seq: number } | null
  showInTree: (id: string) => void
  /**
   * The mnemoscheme opened in place of the map, if one is. Kept apart from the selection: an
   * element inside it is selected while the diagram stays open, and only its breadcrumbs or a
   * space in the tree lead out.
   */
  openDiagramId: string | null
  openDiagram: (id: string | null) => void
}

export type Snapshot = {
  mode: Mode
  selection: Selection
  pendingNode: PendingNode | null
  pendingDiagramId: string | null
  pendingNewDiagram: boolean
  focus: MapFocus | null
  sideTab: SideTab
  openDiagramId: string | null
  revealed: { id: string; seq: number } | null
}

export const FRESH: Snapshot = {
  mode: 'select', selection: null, pendingNode: null, pendingDiagramId: null,
  pendingNewDiagram: false, focus: null,
  sideTab: 'space', openDiagramId: null, revealed: null,
}

export const EditorStateContext = createContext<EditorState | null>(null)

export function useEditorState(): EditorState {
  const state = useContext(EditorStateContext)
  if (!state) throw new Error('useEditorState outside EditorStateProvider')
  return state
}
