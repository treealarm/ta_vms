import { useEffect, useMemo, useRef, useState } from 'react'
import { useSearchParams } from 'react-router-dom'
import type { MapMarker } from '../../dto/mapDtos'
import { useAppDispatch, useAppSelector } from '../../store'
import { loadNodes, resolveCameraNode, revealNodePath } from '../../store/objectsSlice'
import { useNodeCapabilities } from '../../hooks/useNodeCapabilities'
import {
  DEFAULT_TAB,
  readLastNode,
  writeLastNode,
  scopeApplies,
  type OperatorTab,
  type ScopeMode,
} from './operatorRoute'
import { nextSyncStep } from './operatorSync'
import {
  OperatorContext,
  type OperatorContextInitial,
  type OperatorContextState,
  type OperatorNodeStatus,
} from './operatorState'

type Initial = Pick<OperatorContextInitial, 'node' | 'tab' | 'scope'>

/**
 * The window widths that choose the initial collapsed state of each panel. The navigation opens
 * at 900 px because below it the centre would be left with under ~500: the panel is 300 px, the
 * details rail 36 and the page padding 64, and the map is what the width is for. The object tree
 * lives inside the navigation, so it has no width of its own to lose: it starts open whenever the
 * navigation does.
 */
const NAV_OPEN_MIN_PX = 900
const DETAILS_OPEN_MIN_PX = 1280

/** How far the selection's own back button reaches; older steps are dropped, not stored forever. */
const SELECTION_HISTORY_LIMIT = 20

const mediaMatches = (query: string): boolean => {
  try {
    return window.matchMedia(query).matches
  } catch {
    return false
  }
}

/**
 * Owns the operator's object context and keeps the URL in step with it. The URL is the deep link
 * an alarm event or Admin → Nodes writes, so it is both read at mount and followed when it changes
 * from outside; a state change rewrites it with `replace`, so Back does not walk through every
 * tab the operator tried.
 *
 * `active` is true only while the workplace route is open. Elsewhere the provider still holds the
 * selection — the navigation tree and the next visit use it — but it never writes the URL: on the
 * monitors page it would overwrite `?monitorId=` with an object context.
 */
export function OperatorStateProvider({
  initial, active, children,
}: { initial: Initial; active: boolean; children: React.ReactNode }) {
  const dispatch = useAppDispatch()
  const markers = useAppSelector((s) => s.objects.markers)
  const roots = useAppSelector((s) => s.objects.roots)
  const placements = useAppSelector((s) => s.spatial.placements)

  const [nodeId, setNodeId] = useState<string | null>(initial.node ?? readLastNode())
  const [tab, setTabState] = useState<OperatorTab>(initial.tab ?? DEFAULT_TAB)
  const [scope, setScope] = useState<ScopeMode>(initial.scope ?? 'context')
  const [checkedIds, setChecked] = useState<Set<string>>(new Set())
  const [expanded, setExpanded] = useState<Set<string>>(new Set())
  const [navCollapsed, setNavCollapsed] = useState(
    () => mediaMatches(`(max-width: ${NAV_OPEN_MIN_PX - 1}px)`),
  )
  const [treeCollapsed, setTreeCollapsed] = useState(false)
  const [detailsCollapsed, setDetailsCollapsed] = useState(
    () => mediaMatches(`(max-width: ${DETAILS_OPEN_MIN_PX - 1}px)`),
  )
  const [reveal, setReveal] = useState(0)
  /** Objects the operator was looking at before the current one, oldest first. */
  const [history, setHistory] = useState<string[]>([])
  /** The node a read finished without finding; compared to `nodeId` so a new pick starts afresh. */
  const [missingNodeId, setMissingNodeId] = useState<string | null>(null)

  const capabilities = useNodeCapabilities(nodeId)
  const marker = nodeId ? markers[nodeId] : undefined
  const nodeStatus: OperatorNodeStatus = !nodeId
    ? 'loading'
    : marker ? 'ready' : missingNodeId === nodeId ? 'missing' : 'loading'

  useEffect(() => { writeLastNode(nodeId) }, [nodeId])

  // A deep link names a node the tree may not have read: its kind decides the tabs, so read it.
  // A read that finishes without the node means it was deleted or is not permitted — the panel
  // says so instead of showing an empty column.
  useEffect(() => {
    if (!nodeId || markers[nodeId]) return

    let cancelled = false
    void dispatch(loadNodes([nodeId]))
      .unwrap()
      .catch(() => undefined)
      .then(() => { if (!cancelled) setMissingNodeId(nodeId) })
    return () => { cancelled = true }
  }, [nodeId, markers, dispatch])

  // The first node of a deep link is unfolded in the tree, the way a search result is: the tree is
  // how the operator sees where the object stands. A node picked in the tree needs no reveal.
  const revealedInitial = useRef(false)
  useEffect(() => {
    if (revealedInitial.current || !nodeId) return
    revealedInitial.current = true
    void (async () => {
      const { ancestors } = await dispatch(revealNodePath(nodeId)).unwrap()
      if (ancestors.length === 0) return
      setExpanded((previous) => {
        const next = new Set(previous)
        for (const ancestor of ancestors) next.add(ancestor.id)
        return next
      })
    })()
  }, [nodeId, dispatch])

  // `scope` is a mode of the two tabs that have two modes; elsewhere it is dropped.
  useEffect(() => {
    if (!scopeApplies(tab)) setScope('context')
  }, [tab])

  // Nothing asked for on arrival: the first root space, else the first root. The roots may arrive
  // after the first render, so this waits for them rather than opening an empty page. Once an
  // object has been picked — from the URL, the tree or by this fallback — the operator's choice
  // rules: clearing the selection must not be answered by picking another object, which would
  // also remount the tab and rebuild the canvas under the click.
  const pickedInitially = useRef(false)
  useEffect(() => {
    if (nodeId) {
      pickedInitially.current = true
      return
    }
    if (pickedInitially.current || roots === null || roots.length === 0) return
    pickedInitially.current = true
    const space = roots.find((id) => markers[id]?.nodeKind === 'space')
    setNodeId(space ?? roots[0])
  }, [nodeId, roots, markers])

  // The URL follows the state; an external change of the URL is followed the other way. Two
  // effects, not one: `hydrate` reads the URL into the state and records it as applied; `write`
  // serialises the state, but only once the commit that hydrated is past — in that commit the
  // values it reads are still the old ones and would overwrite the URL just accepted.
  const [searchParams, setSearchParams] = useSearchParams()
  const incoming = searchParams.toString()
  const appliedRef = useRef<string | null>(active ? incoming : null)
  const skipWriteRef = useRef(false)
  const wasActiveRef = useRef(active)

  useEffect(() => {
    if (wasActiveRef.current === active) return
    wasActiveRef.current = active
    // Entering the workplace always starts by reading the URL: the state may belong to the route
    // we left, and it must not be written over the one we arrived with.
    if (active) appliedRef.current = null
  }, [active])

  useEffect(() => {
    const step = nextSyncStep(active, incoming, appliedRef.current, { node: nodeId, tab, scope })
    if (step.kind !== 'hydrate') return

    appliedRef.current = step.applied
    if (!step.effective) return

    skipWriteRef.current = true
    const { changes } = step
    if (changes.node) setNodeId(changes.node)
    if (changes.tab) setTabState(changes.tab)
    if (changes.scope) setScope(changes.scope)
    // The state this effect reads is deliberately not a dependency: only an outside change of the
    // URL should re-apply it.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [active, incoming])

  useEffect(() => {
    if (!active) return
    if (skipWriteRef.current) {
      skipWriteRef.current = false
      return
    }

    const step = nextSyncStep(active, incoming, appliedRef.current, { node: nodeId, tab, scope })
    if (step.kind === 'write') {
      // Record the URL before writing it: the router's answer must read as our own, not as an
      // external change that would hydrate the state back.
      appliedRef.current = step.applied
      setSearchParams(step.search, { replace: true })
      return
    }
    if (step.kind === 'settled') appliedRef.current = step.applied
  }, [active, incoming, nodeId, tab, scope, setSearchParams])

  const value = useMemo<OperatorContextState>(() => {
    /** A selection the operator may come back to: the one before this step, cleared included. */
    const remember = (from: string | null, to: string | null) => {
      if (!from || from === to) return
      setHistory((previous) => [...previous, from].slice(-SELECTION_HISTORY_LIMIT))
    }

    const applyNode = (id: string | null) => {
      remember(nodeId, id)
      setNodeId(id)
      // Selecting an object is a request to see it: the panel opens even when it is already
      // open for the same node. Cleared selection hides the panel by having no node to show.
      if (!id) return
      setDetailsCollapsed(false)
      // A chosen object is the area the operator works in; "the whole system" was an override
      // of the previous area, not a mode that follows the selection around.
      if (scope === 'all') setScope('context')
    }

    const selectPrevious = () => {
      const previous = history[history.length - 1]
      if (!previous) return
      setHistory((rest) => rest.slice(0, -1))
      setNodeId(previous)
      setDetailsCollapsed(false)
      if (scope === 'all') setScope('context')
    }

    const expandAncestors = (ancestors: MapMarker[]) => {
      if (ancestors.length === 0) return
      setExpanded((previous) => {
        const next = new Set(previous)
        for (const ancestor of ancestors) next.add(ancestor.id)
        return next
      })
    }

    const revealPath = async (id: string) => {
      const { ancestors } = await dispatch(revealNodePath(id)).unwrap()
      expandAncestors(ancestors)
      // Showing a node in the tree is a request to see the tree: both panels that hide it unfold.
      setNavCollapsed(false)
      setTreeCollapsed(false)
      setReveal((count) => count + 1)
    }

    return {
      nodeId,
      marker,
      markers,
      nodeStatus,
      capabilities,
      tab,
      scope,
      previousNodeId: history[history.length - 1] ?? null,
      checkedIds,
      expanded,
      treeCollapsed,
      navCollapsed,
      detailsCollapsed,
      reveal,

      selectNode: applyNode,
      selectMarker: (picked) => applyNode(picked.id),
      selectCamera: async (cameraId) => {
        const known = Object.values(markers).find((m) => m.cameraId === cameraId && !!m.ownerId)
          ?? Object.values(markers).find((m) => m.cameraId === cameraId)
        if (known) {
          applyNode(known.id)
          return
        }

        const placement = placements.find((p) => p.cameraId === cameraId && p.isReference)
        const resolved = await dispatch(
          resolveCameraNode({ cameraId, spaceId: placement?.spaceId })).unwrap()
        if (resolved) applyNode(resolved.id)
      },
      selectAlarmNode: (id) => {
        applyNode(id)
        void revealPath(id)
      },
      selectPrevious,
      setTab: setTabState,
      setScope,
      setChecked,
      setExpanded,
      setTreeCollapsed,
      setNavCollapsed,
      setDetailsCollapsed,
      showInTree: revealPath,
    }
  }, [nodeId, marker, capabilities, tab, scope, history, checkedIds, expanded, treeCollapsed,
    navCollapsed, detailsCollapsed, reveal, markers, placements, nodeStatus, dispatch])

  return <OperatorContext.Provider value={value}>{children}</OperatorContext.Provider>
}
