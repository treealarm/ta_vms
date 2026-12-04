import { useEffect, useMemo, useRef, useState } from 'react'
import { useSearchParams } from 'react-router-dom'
import type { MapMarker } from '../../dto/mapDtos'
import { useAppDispatch, useAppSelector } from '../../store'
import { loadNodes, resolveCameraNode, revealNodePath } from '../../store/objectsSlice'
import { useNodeCapabilities } from '../../hooks/useNodeCapabilities'
import {
  DEFAULT_TAB,
  buildOperatorSearch,
  parseOperatorRoute,
  readLastNode,
  routeChanges,
  scopeApplies,
  writeLastNode,
  type OperatorTab,
  type ScopeMode,
} from './operatorRoute'
import {
  OperatorContext,
  type OperatorContextInitial,
  type OperatorContextState,
} from './operatorState'
import { defaultTabFor, tabsForNode } from './tabRegistry'

type Initial = Pick<OperatorContextInitial, 'node' | 'tab' | 'scope'>

/**
 * Owns the operator's object context and keeps the URL in step with it. The URL is the deep link
 * an alarm event or Admin → Nodes writes, so it is both read at mount and followed when it changes
 * from outside; a state change rewrites it with `replace`, so Back does not walk through every
 * tab the operator tried.
 */
export function OperatorStateProvider({
  initial, children,
}: { initial: Initial; children: React.ReactNode }) {
  const dispatch = useAppDispatch()
  const markers = useAppSelector((s) => s.objects.markers)
  const roots = useAppSelector((s) => s.objects.roots)
  const placements = useAppSelector((s) => s.spatial.placements)

  const [nodeId, setNodeId] = useState<string | null>(initial.node ?? readLastNode())
  const [tab, setTabState] = useState<OperatorTab>(initial.tab ?? DEFAULT_TAB)
  const [scope, setScope] = useState<ScopeMode>(initial.scope ?? 'context')
  const [checkedIds, setChecked] = useState<Set<string>>(new Set())
  const [expanded, setExpanded] = useState<Set<string>>(new Set())
  const [treeCollapsed, setTreeCollapsed] = useState(false)
  const [reveal, setReveal] = useState(0)

  const capabilities = useNodeCapabilities(nodeId)
  const marker = nodeId ? markers[nodeId] : undefined

  useEffect(() => { writeLastNode(nodeId) }, [nodeId])

  // A deep link names a node the tree may not have read: its kind decides the tabs, so read it.
  useEffect(() => {
    if (nodeId && !markers[nodeId]) void dispatch(loadNodes([nodeId]))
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

  // The tab stays across a node switch when the new node offers it; otherwise the first tab of
  // the new node opens. A tab that depends on a capability waits for the read rather than
  // resetting a deep link that is about to prove valid.
  useEffect(() => {
    // Wait for the node and, where the tab depends on a capability, for its answer: a deep link
    // to a camera's map must not be reset before the placement is known.
    if (!nodeId || !marker) return
    // `/operator/control` asks for the whole surface, which is not a property of the node.
    if (tab === 'control' && scope === 'all') return

    const needsCapabilities = marker.nodeKind === 'camera' || marker.nodeKind === 'part'
    if (needsCapabilities && capabilities === undefined) return

    const tabs = tabsForNode(marker.nodeKind, capabilities)
    if (!tabs.some((candidate) => candidate.key === tab)) setTabState(defaultTabFor(tabs))
  }, [nodeId, marker, capabilities, tab, scope])

  // `scope` is a mode of the two tabs that have two modes; elsewhere it is dropped.
  useEffect(() => {
    if (!scopeApplies(tab)) setScope('context')
  }, [tab])

  // Nothing asked for: the first root space, else the first root. The roots may arrive after the
  // first render, so this waits for them rather than opening an empty page.
  useEffect(() => {
    if (nodeId || roots === null || roots.length === 0) return
    const space = roots.find((id) => markers[id]?.nodeKind === 'space')
    setNodeId(space ?? roots[0])
  }, [nodeId, roots, markers])

  // The URL follows the state; an external change of the URL is followed the other way.
  const [searchParams, setSearchParams] = useSearchParams()
  const incoming = searchParams.toString()
  const written = useRef<string | null>(null)

  useEffect(() => {
    if (written.current === incoming) return

    const changes = routeChanges(
      parseOperatorRoute(new URLSearchParams(incoming)),
      { node: nodeId, tab },
    )
    if (changes.node) setNodeId(changes.node)
    if (changes.tab) setTabState(changes.tab)
    if (changes.scope) setScope(changes.scope)
    // The node and tab the effect reads are deliberately not dependencies: only an outside change
    // of the URL should re-apply it.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [incoming])

  useEffect(() => {
    const next = buildOperatorSearch({ node: nodeId, tab, scope }).toString()
    if (next === incoming) return

    written.current = next
    setSearchParams(next, { replace: true })
  }, [nodeId, tab, scope, incoming, setSearchParams])

  const value = useMemo<OperatorContextState>(() => {
    const applyNode = (id: string | null) => {
      setNodeId(id)
      // A node picked in the tree is a way through the deployment, not a tab switch: the tab the
      // operator works in stays when the new node has it.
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
      setTreeCollapsed(false)
      setReveal((count) => count + 1)
    }

    return {
      nodeId,
      marker,
      markers,
      capabilities,
      tab,
      scope,
      checkedIds,
      expanded,
      treeCollapsed,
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
      setTab: setTabState,
      setScope,
      setChecked,
      setExpanded,
      setTreeCollapsed,
      showInTree: revealPath,
    }
  }, [nodeId, marker, capabilities, tab, scope, checkedIds, expanded, treeCollapsed, reveal,
    markers, placements, dispatch])

  return <OperatorContext.Provider value={value}>{children}</OperatorContext.Provider>
}
