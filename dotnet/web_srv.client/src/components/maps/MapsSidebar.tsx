import { useCallback, useEffect, useMemo, useRef, useState, type ReactNode } from 'react'
import {
  Alert, Box, Chip, IconButton, InputAdornment, List, ListItemButton, ListItemText, MenuItem, Stack,
  Tab, Tabs, TextField, Tooltip, Typography,
} from '@mui/material'
import AddIcon from '@mui/icons-material/Add'
import ChevronRightIcon from '@mui/icons-material/ChevronRight'
import ExpandMoreIcon from '@mui/icons-material/ExpandMore'
import PlaceIcon from '@mui/icons-material/Place'
import SearchIcon from '@mui/icons-material/Search'
import DashboardCustomizeIcon from '@mui/icons-material/DashboardCustomize'
import { useTranslation } from 'react-i18next'
import { listControlObjects } from '../../api/controlApi'
import { listDeviceKinds, listDevices, type DeviceListQuery } from '../../api/devicesApi'
import { errorText } from '../../api/requestJson'
import { mapApi } from '../../api/mapApi'
import type { ControlObjectDto, DeviceDto, IntegrationKindDto, SpaceDto } from '../../dto/dtos'
import type { MapMarker } from '../../dto/mapDtos'
import { useAppDispatch, useAppSelector } from '../../store'
import { childrenOf, loadChildren, revealNodePath } from '../../store/objectsSlice'
import { useMapChildren } from '../../hooks/useMapChildren'
import DeviceKindIcon from '../../devices/DeviceKindIcon'
import { DEVICE_STATUS_COLOR, deviceStatus } from '../../devices/deviceStatus'
import { useDeviceStates } from '../../devices/useDeviceStates'
import { translateKey } from '../../i18n/translateKey'
import KindIcon from '../../map/KindIcon'
import { treeRows } from '../../map/nodeTree'
import { isUnder } from '../../map/tree'
import { NODE_DRAG_TYPE } from '../../map/dragTypes'
import SettingsListItem from '../settings/SettingsListItem'
import MapObjectList, { type MapObjectSection } from './MapObjectList'
import { paletteSections } from './devicePalette'
import { useEditorState } from './editorState'

type SpaceTab = 'devices' | 'nodes' | 'landmarks'

/** One page of the registry; the palette loads the next as the last row comes into view. */
const PageSize = 50
/** A name is searched after typing stops, not on every key. */
const DebounceMs = 300
/** The server filter's "no container" choice; not a server id, which the field also carries. */
const Unassigned = '__none'

type Props = {
  tree: { space: SpaceDto; depth: number }[]
  /** Whether the spaces have been fetched at least once, so "nothing yet" is not shown while loading. */
  loaded: boolean
  /** The space open in the editor; null while none is, or one is being created. */
  space: SpaceDto | null
  onSelectSpace: (spaceId: string) => void
}

/**
 * The page's left column: what there is, always in view. Spaces as a tree on top, and under it what
 * belongs to the space picked there -- every camera of the system, by server, with where it stands
 * relative to that space, and the space's landmarks. The layout carries the dependency: the lower
 * half appears only once a space is picked, and the pick stays highlighted in the tree above it.
 * Picking from a list acts on the map -- it selects, or arms the next click to place -- and the
 * object's properties open in the column on the other side of the map, so a list never gives way
 * to a property panel.
 */
export default function MapsSidebar({ tree, loaded, space, onSelectSpace }: Props) {
  const { t } = useTranslation()
  const [tab, setTab] = useState<SpaceTab>('devices')
  const { revealed } = useEditorState()
  const cameraCount = useAppSelector((s) => Object.keys(s.live.cameraStatesById).length)
  const placedHere = useAppSelector((s) => new Set(
    s.spatial.placements.filter((p) => p.spaceId === space?.id).map((p) => p.deviceId)).size)
  const landmarkCount = useAppSelector((s) => s.spatial.landmarksBySpace[space?.id ?? '']?.length ?? 0)
  const { markers } = useMapChildren(space?.id ?? null)

  // A node was asked for from the panel beside the map: the tree is the tab that shows it. Set
  // while rendering, as the editor state resets on a new space, so the list below is right at once.
  const [showedSeq, setShowedSeq] = useState(0)
  const revealSeq = revealed?.seq ?? 0
  if (revealSeq !== showedSeq) {
    setShowedSeq(revealSeq)
    if (revealed) setTab('nodes')
  }

  return (
    <Box sx={{ display: 'flex', flexDirection: 'column', minHeight: 0, height: '100%' }}>
      <SectionTitle label={t('maps.tabSpaces')} count={String(tree.length)} />
      {/* As tall as the tree needs, up to a share of the column -- the space's own lists need the rest. */}
      <Box sx={{ flex: space ? '0 1 auto' : 1, maxHeight: space ? '40%' : undefined, minHeight: 0, overflowY: 'auto' }}>
        <SpacesTree tree={tree} loaded={loaded} selectedId={space?.id ?? undefined} onSelect={onSelectSpace} />
      </Box>
      {space ? (
        <>
          <Stack direction="row" alignItems="center" sx={{ flexShrink: 0, borderTop: 1, borderBottom: 1, borderColor: 'divider' }}>
            <Tabs
              value={tab}
              onChange={(_, v: SpaceTab) => setTab(v)}
              variant="fullWidth"
              sx={{ flex: 1, minHeight: 36, '& .MuiTab-root': { minHeight: 36, minWidth: 0, px: 1, textTransform: 'none' } }}
            >
              <Tab value="devices" label={<TabLabel label={t('maps.tabDevices')} count={`${placedHere}/${cameraCount}`} />} />
              <Tab value="nodes" label={<TabLabel label={t('maps.editor.tabNodes')} count={String(markers.length)} />} />
              <Tab value="landmarks" label={<TabLabel label={t('maps.tabLandmarks')} count={String(landmarkCount)} />} />
            </Tabs>
            {tab === 'landmarks' && <AddLandmarkButton />}
          </Stack>
          <Box sx={{ flex: 1, minHeight: 0, overflowY: 'auto' }}>
            {tab === 'devices' ? (
              <DevicesList space={space} />
            ) : tab === 'nodes' ? (
              <NodesTree
                markers={markers}
                space={space}
                onOpenSpace={onSelectSpace}
                revealed={revealed}
              />
            ) : (
              <LandmarksList space={space} />
            )}
          </Box>
        </>
      ) : (
        <Typography variant="caption" color="text.secondary" sx={{ p: 1.5, borderTop: 1, borderColor: 'divider' }}>
          {t('maps.pickSpace')}
        </Typography>
      )}
    </Box>
  )
}

function SectionTitle({ label, count }: { label: string; count?: string }) {
  return (
    <Stack
      direction="row"
      alignItems="center"
      sx={{ flexShrink: 0, px: 1.5, py: 0.75, borderTop: 1, borderBottom: 1, borderColor: 'divider', bgcolor: 'action.hover' }}
    >
      <Typography variant="subtitle2" noWrap sx={{ flex: 1 }}>{label}</Typography>
      {count !== undefined && <Typography variant="caption" color="text.secondary">{count}</Typography>}
    </Stack>
  )
}

function TabLabel({ label, count }: { label: string; count: string }): ReactNode {
  return (
    <Stack direction="row" spacing={0.75} alignItems="baseline">
      <span>{label}</span>
      <Typography component="span" variant="caption" color="text.secondary">{count}</Typography>
    </Stack>
  )
}

/** Adding to the list is done on the map, so this only arms the tool. */
function AddLandmarkButton() {
  const { t } = useTranslation()
  const { mode, setMode, setPendingNode } = useEditorState()
  return (
    <Tooltip title={t('maps.addLandmark')}>
      <IconButton
        size="small"
        sx={{ mx: 0.5 }}
        color={mode === 'landmark' ? 'primary' : 'default'}
        onClick={() => { setPendingNode(null); setMode(mode === 'landmark' ? 'select' : 'landmark') }}
      >
        <PlaceIcon fontSize="small" />
      </IconButton>
    </Tooltip>
  )
}

function SpacesTree({ tree, loaded, selectedId, onSelect }: {
  tree: Props['tree']; loaded: boolean; selectedId?: string; onSelect: (id: string) => void
}) {
  const { t } = useTranslation()
  // Picking a space means its map; a diagram opened over it steps aside. The editor state resets
  // only when another space is opened, so the same space picked again has to say it itself.
  const { openDiagram } = useEditorState()
  return (
    <List dense disablePadding>
      {tree.map(({ space, depth }) => (
        <SettingsListItem
          key={space.id}
          depth={depth}
          selected={selectedId === space.id}
          onClick={() => {
            if (!space.id) return
            openDiagram(null)
            onSelect(space.id)
          }}
          primary={space.name}
          secondary={space.kind === 'map'
            ? t('maps.kindMap')
            : space.realCoordinates ? t('maps.kindPlanReal') : t('maps.kindPlan')}
        />
      ))}
      {loaded && tree.length === 0 && (
        <Typography variant="body2" color="text.secondary" sx={{ p: 1.5 }}>{t('maps.noSpaces')}</Typography>
      )}
    </List>
  )
}

type DeviceParts = {
  loading: boolean
  loaded: boolean
  error?: string
  rows: ControlObjectDto[]
}

/**
 * The placement palette: the device registry, a page at a time, grouped by the server it is
 * deployed on, each device saying where it is with respect to this space and — once opened — the
 * parts it declares. The search, kind and server filters run on the server, so a deployment of a
 * hundred thousand devices is narrowed rather than scrolled.
 *
 * One placed here is selected; one placed elsewhere, or nowhere, is armed for the next click on
 * the map, which makes another picture (the service makes the first one the reference). A part is
 * placed the same way: the click makes an ordinary replica of the part's node.
 */
function DevicesList({ space }: { space: SpaceDto }) {
  const { t } = useTranslation()
  const servers = useAppSelector((s) => s.live.servers)
  const camerasById = useAppSelector((s) => s.live.cameraStatesById)
  const placements = useAppSelector((s) => s.spatial.placements)
  const spaces = useAppSelector((s) => s.spatial.spaces)
  // What is already drawn on this canvas, to say "placed here" about a part.
  const canvasIds = useAppSelector((s) => (space.id ? s.objects.canvases[space.id]?.ids : undefined))
  const figuresById = useAppSelector((s) => s.objects.figures)
  const {
    selection, pendingNode, setPendingNode, setMode, select,
  } = useEditorState()

  const [devices, setDevices] = useState<DeviceDto[]>([])
  const [kinds, setKinds] = useState<IntegrationKindDto[]>([])
  const [nextToken, setNextToken] = useState('')
  const [loading, setLoading] = useState(true)
  const [loadingMore, setLoadingMore] = useState(false)
  const [error, setError] = useState<string | null>(null)
  const [needle, setNeedle] = useState('')
  const [query, setQuery] = useState('')
  const [kindFilter, setKindFilter] = useState('')
  const [serverFilter, setServerFilter] = useState('')
  const [expanded, setExpanded] = useState<Set<string>>(new Set())
  const [parts, setParts] = useState<Record<string, DeviceParts>>({})
  const sentinelRef = useRef<HTMLDivElement | null>(null)

  useEffect(() => {
    const timer = setTimeout(() => setQuery(needle.trim()), DebounceMs)
    return () => clearTimeout(timer)
  }, [needle])

  useEffect(() => {
    void listDeviceKinds().then(setKinds).catch(() => setKinds([]))
  }, [])

  const descriptorOf = useCallback(
    (device: DeviceDto) => kinds.find(
      (kind) => kind.kind === device.kind && kind.integration === device.integration) ?? null,
    [kinds])

  const request = useCallback((): DeviceListQuery => ({
    name: query || undefined,
    kind: kindFilter || undefined,
    containerId: serverFilter && serverFilter !== Unassigned ? serverFilter : undefined,
    unassigned: serverFilter === Unassigned,
    pageSize: PageSize,
  }), [query, kindFilter, serverFilter])

  const load = useCallback(async () => {
    setLoading(true)
    setError(null)
    try {
      const page = await listDevices(request())
      setDevices(page.devices)
      setNextToken(page.nextPageToken ?? '')
    } catch (e) {
      setError(errorText(e))
    } finally {
      setLoading(false)
    }
  }, [request])

  useEffect(() => {
    void load()
  }, [load])

  const loadMore = useCallback(async () => {
    if (!nextToken || loadingMore) return
    setLoadingMore(true)
    try {
      const page = await listDevices({ ...request(), pageToken: nextToken })
      setDevices((previous) => [...previous, ...page.devices])
      setNextToken(page.nextPageToken ?? '')
    } catch (e) {
      setError(errorText(e))
    } finally {
      setLoadingMore(false)
    }
  }, [nextToken, loadingMore, request])

  // The last row coming into view is the request for the next page, as on Admin → Devices.
  useEffect(() => {
    const element = sentinelRef.current
    if (!element || !nextToken) return
    const observer = new IntersectionObserver((entries) => {
      if (entries.some((entry) => entry.isIntersecting)) void loadMore()
    }, { rootMargin: '120px' })
    observer.observe(element)
    return () => observer.disconnect()
  }, [nextToken, loadMore])

  const status = useDeviceStates(devices)

  const placedOwners = useMemo(() => {
    const owners = new Set<string>()
    for (const id of canvasIds ?? []) {
      const owner = figuresById[id]?.ownerId
      if (owner) owners.add(owner)
    }
    return owners
  }, [canvasIds, figuresById])

  // One request per device, and only when the reader opens it: at a hundred thousand cameras a
  // part list fetched for the whole palette would be a hundred thousand requests. The parts come
  // from the control list, which already knows their nodes — a replica needs the node to own.
  const loadParts = useCallback(async (deviceId: string) => {
    if (parts[deviceId]?.loading || parts[deviceId]?.loaded) return
    setParts((prev) => ({ ...prev, [deviceId]: { loading: true, loaded: false, rows: [] } }))
    try {
      const page = await listControlObjects({ deviceId, pageSize: 200 })
      const rows = (page.objects ?? []).filter((row) => row.kind !== 'device')
      setParts((prev) => ({ ...prev, [deviceId]: { loading: false, loaded: true, rows } }))
    } catch (e) {
      setParts((prev) => ({
        ...prev,
        [deviceId]: {
          loading: false, loaded: true, rows: [],
          error: e instanceof Error ? e.message : String(e),
        },
      }))
    }
  }, [parts])

  const toggle = useCallback((deviceId: string) => {
    const next = new Set(expanded)
    if (next.has(deviceId)) {
      next.delete(deviceId)
    } else {
      next.add(deviceId)
      void loadParts(deviceId)
    }
    setExpanded(next)
  }, [expanded, loadParts])

  const inactive = { disabled: true, onClick: () => undefined }

  const sections = useMemo<MapObjectSection[]>(() => {
    const placeable = devices.filter((device) => descriptorOf(device)?.placeable !== false)
    return paletteSections(
      placeable, placements, spaces, servers.map((server) => server.serverId), space.id ?? '',
    ).map((section) => ({
      title: section.title || t('maps.noServer'),
      items: section.items.flatMap((item) => {
        const device = item.device
        const descriptor = descriptorOf(device)
        const kindLabel = descriptor?.titleKey
          ? translateKey(t, descriptor.titleKey, device.kind)
          : device.kind
        const nodeId = status.nodeIdOf(device.kind, device.id)
        const state = nodeId ? status.states[nodeId] : undefined
        const alarm = nodeId ? status.alarms[nodeId] : undefined
        const statusKind = deviceStatus({
          enabled: device.enabled,
          nodeFound: !!nodeId,
          alarm: !!alarm?.alarm,
          connectionLossState: descriptor?.connectionLossState ?? '',
          states: state?.states ?? [],
          hasStateRow: !!state,
        })
        const open = expanded.has(device.id)
        const name = device.name || device.id

        const items: MapObjectSection['items'] = [{
          key: device.id,
          primary: name,
          icon: <DeviceKindIcon icon={descriptor?.icon} />,
          dot: DEVICE_STATUS_COLOR[statusKind],
          secondary: item.here
            ? `${kindLabel} · ${item.here.isReference ? t('maps.hereReference') : t('maps.herePicture')}`
            : (
              <Chip
                size="small"
                variant="outlined"
                label={item.elsewhere
                  ? t('maps.standsIn', { name: item.elsewhere.name })
                  : t('maps.notPlaced')}
                sx={{ mt: 0.25 }}
              />
            ),
          selected: item.here
            ? device.kind === 'camera'
              ? selection?.kind === 'camera' && selection.id === device.id
              : selection?.kind === 'node' && selection.id === item.here.nodeId
            : pendingNode?.deviceId === device.id,
          onClick: () => {
            if (item.here) {
              if (device.kind === 'camera') select('camera', device.id, item.here)
              else select('node', item.here.nodeId, item.here)
            } else {
              setMode('select')
              setPendingNode({
                nodeId: '', name, kind: device.kind, deviceId: device.id,
              })
            }
          },
          action: {
            title: open ? t('maps.devices.collapse') : t('maps.devices.expand'),
            icon: open ? <ExpandMoreIcon fontSize="small" /> : <ChevronRightIcon fontSize="small" />,
            onClick: () => toggle(device.id),
          },
        }]

        if (!open) return items

        // A camera's streams come with its live configuration; the parts of any kind come from
        // the control list, which is also what the operator's panel reads.
        const camera = camerasById[device.id]
        for (const stream of camera?.streams ?? []) {
          items.push({
            key: `stream:${device.id}:${stream.streamName}`,
            primary: stream.streamName,
            secondary: t('maps.devices.stream'),
            indent: true,
            ...inactive,
          })
        }

        const own = parts[device.id]
        if (!own || own.loading) {
          items.push({ key: `parts:${device.id}`, primary: t('maps.devices.loading'), indent: true, ...inactive })
        } else if (own.error) {
          items.push({ key: `parts:${device.id}`, primary: own.error, indent: true, ...inactive })
        } else {
          for (const part of own.rows) {
            const partKind = part.kind
            const partLabel = translateKey(t, `control.kindLabel.${partKind}`, partKind)
            items.push({
              key: `${partKind}:${part.objectId}`,
              primary: part.name || part.partToken,
              secondary: placedOwners.has(part.objectId)
                ? `${partLabel} · ${part.partToken} · ${t('maps.devices.here')}`
                : `${partLabel} · ${part.partToken}`,
              indent: true,
              selected: pendingNode?.nodeId === part.objectId,
              onClick: () => {
                setMode('select')
                setPendingNode({ nodeId: part.objectId, name: part.name || part.partToken, kind: partKind })
              },
            })
          }
          if (own.rows.length === 0 && (camera?.streams ?? []).length === 0)
            items.push({ key: `parts:${device.id}`, primary: t('maps.devices.noParts'), indent: true, ...inactive })
        }

        return items
      }),
    }))
  }, [devices, descriptorOf, placements, spaces, servers, space.id, t, status,
    expanded, camerasById, parts, placedOwners, selection, pendingNode, select, setMode,
    setPendingNode, toggle])

  const kindOptions = useMemo(
    () => [...new Set(kinds.filter((kind) => kind.placeable !== false).map((kind) => kind.kind))],
    [kinds])
  const kindLabel = (kind: string) => {
    const descriptor = kinds.find((candidate) => candidate.kind === kind)
    return descriptor ? translateKey(t, descriptor.titleKey, descriptor.kind) : kind
  }

  return (
    <>
      <Stack spacing={1} sx={{ px: 1.5, pt: 1.5 }}>
        <TextField
          size="small"
          fullWidth
          value={needle}
          onChange={(event) => setNeedle(event.target.value)}
          placeholder={t('maps.paletteSearch')}
          InputProps={{
            startAdornment: (
              <InputAdornment position="start">
                <SearchIcon fontSize="small" />
              </InputAdornment>
            ),
          }}
        />
        <Stack direction="row" spacing={1}>
          <TextField
            select
            size="small"
            fullWidth
            label={t('maps.paletteKind')}
            value={kindFilter}
            onChange={(event) => setKindFilter(event.target.value)}
          >
            <MenuItem value="">{t('maps.allKinds')}</MenuItem>
            {kindOptions.map((kind) => (
              <MenuItem key={kind} value={kind}>{kindLabel(kind)}</MenuItem>
            ))}
          </TextField>
          <TextField
            select
            size="small"
            fullWidth
            label={t('maps.paletteServer')}
            value={serverFilter}
            onChange={(event) => setServerFilter(event.target.value)}
          >
            <MenuItem value="">{t('maps.allServers')}</MenuItem>
            {servers.map((server) => (
              <MenuItem key={server.serverId} value={server.serverId}>{server.serverId}</MenuItem>
            ))}
            <MenuItem value={Unassigned}>{t('maps.noServer')}</MenuItem>
          </TextField>
        </Stack>
      </Stack>
      {error && <Alert severity="error" sx={{ mx: 1.5, mt: 1 }}>{error}</Alert>}
      {loading && devices.length === 0 ? (
        <Typography variant="body2" color="text.secondary" sx={{ px: 1.5, py: 1 }}>
          {t('maps.devices.loading')}
        </Typography>
      ) : (
        <MapObjectList sections={sections} searchable={false} />
      )}
      <Box ref={sentinelRef} sx={{ height: 1 }} />
      {loadingMore && (
        <Typography variant="caption" color="text.secondary" sx={{ display: 'block', px: 1.5, py: 1 }}>
          {t('maps.devices.loading')}
        </Typography>
      )}
      {!loading && !error && devices.length === 0 && (
        <Typography variant="body2" color="text.secondary" sx={{ px: 1.5, py: 1 }}>
          {t('maps.noDevices')}
        </Typography>
      )}
    </>
  )
}

/**
 * The space's tree, a level at a time: what is drawn on this canvas and, under a container or a
 * diagram, what the tree holds there even when it is drawn elsewhere. A node dragged from here
 * onto the map becomes a replica of itself where it is dropped — the way a camera's picture is
 * made on another plan.
 */
function NodesTree({ markers, space, onOpenSpace, revealed }: {
  markers: MapMarker[]
  space: SpaceDto
  onOpenSpace: (spaceId: string) => void
  /** The node the panel asked the tree to show, and a counter that repeats the ask. */
  revealed: { id: string; seq: number } | null
}) {
  const { t } = useTranslation()
  const dispatch = useAppDispatch()
  const {
    selection, setSelection, openDiagram, openDiagramId, setMode, setPendingDiagramId,
    pendingNewDiagram, setPendingNewDiagram,
  } = useEditorState()
  const known = useAppSelector((s) => s.objects.markers)
  const childrenByParent = useAppSelector((s) => s.objects.childrenByParent)
  const [expanded, setExpanded] = useState<Set<string>>(new Set())

  // A panel, like a camera, is a branch of its own and is not drawn in any space yet: the tab
  // lists only this space's children, so the node is found by searching the logical tree and
  // dragged onto the canvas from the result.
  const [query, setQuery] = useState('')
  const [found, setFound] = useState<MapMarker[] | null>(null)
  const [searching, setSearching] = useState(false)

  useEffect(() => {
    const text = query.trim()
    if (text.length < 2) {
      setFound(null)
      setSearching(false)
      return
    }

    setSearching(true)
    let cancelled = false
    const timer = setTimeout(() => {
      void (async () => {
        try {
          const answer = await mapApi.searchDeviceNodes(text)
          const here = new Set(markers.map((marker) => marker.id))
          if (!cancelled) {
            setFound((answer.markers ?? []).filter((marker) =>
              (marker.nodeKind === 'device' || marker.nodeKind === 'camera')
              && marker.id !== space.id
              && !here.has(marker.id)))
          }
        } catch {
          if (!cancelled) setFound([])
        } finally {
          if (!cancelled) setSearching(false)
        }
      })()
    }, 300)

    return () => { cancelled = true; clearTimeout(timer) }
  }, [query, markers, space.id])

  // The space's own page is what the tree grows from; a row's page is read when it is opened.
  useEffect(() => {
    if (space.id && !childrenByParent[space.id]?.loaded) {
      void dispatch(loadChildren({ parentId: space.id }))
    }
  }, [space.id, childrenByParent, dispatch])

  // The panel beside the map asked for this node to be shown: every page down to it is read and
  // its rows unfolded, so the row is there to scroll to. One read per ask, not per store change.
  useEffect(() => {
    if (!revealed) return
    void (async () => {
      const { ancestors } = await dispatch(revealNodePath(revealed.id)).unwrap()
      if (ancestors.length === 0) return
      setExpanded((previous) => {
        const next = new Set(previous)
        for (const ancestor of ancestors) next.add(ancestor.id)
        return next
      })
    })()
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [revealed?.seq])

  const roots = space.id ? childrenOf(known, childrenByParent, space.id) : []
  const rows = treeRows(roots, childrenByParent, known, expanded)
  const rootsLoaded = !space.id || !!childrenByParent[space.id]?.loaded

  // What the panel beside the map is about, as a node of this tree. A camera picked by its
  // placement names the camera; the row is the picture of it drawn here.
  const selectedNodeId = selection?.kind === 'node' || selection?.kind === 'landmark'
    ? selection.id
    : selection?.kind === 'camera'
      ? markers.find((marker) => marker.cameraId === selection.id)?.id
      : undefined

  // The row that ask is about, and whether its scroll is still owed: the rows arrive with the
  // pages read above, so the scroll waits for the render that has the row in it.
  const revealedRow = useRef<HTMLDivElement | null>(null)
  const scrollOwed = useRef(false)
  useEffect(() => {
    if (revealed) scrollOwed.current = true
  }, [revealed])
  useEffect(() => {
    if (!scrollOwed.current || !revealedRow.current) return
    revealedRow.current.scrollIntoView({ block: 'center' })
    scrollOwed.current = false
  }, [rows])

  const toggle = (id: string) => {
    const next = new Set(expanded)
    if (next.has(id)) {
      next.delete(id)
    } else {
      next.add(id)
      if (!childrenByParent[id]?.loaded) void dispatch(loadChildren({ parentId: id }))
    }
    setExpanded(next)
  }

  /**
   * A new diagram is asked for here and placed by the next click on the canvas: the button belongs
   * to the node list, and the administrator says where the diagram stands. Clicking it again, or
   * Escape, puts the tool away. A diagram nested in another is made from inside it, with that
   * diagram's own "New diagram".
   */
  const addDiagram = () => {
    if (!space.id) return
    if (pendingNewDiagram) {
      setPendingNewDiagram(false)
      return
    }
    setMode('select')
    // The point is on the canvas, not on whatever diagram was open over it.
    openDiagram(null)
    setPendingNewDiagram(true)
  }

  /**
   * Asks for the device's diagram to be put on this canvas: the next click on the map places it,
   * the way a click places the camera itself. A diagram is otherwise only kept with the camera —
   * the map offers a link into it when the camera is selected — so this is the administrator asking
   * for a permanent card, and they say where it stands.
   */
  const askDeviceDiagram = (marker: MapMarker) => {
    if (!marker.cameraId) return

    setMode('select')
    setPendingDiagramId(marker.cameraId)
  }

  return (
    <>
      <Stack direction="row" alignItems="center" sx={{ px: 1.5, pt: 1 }}>
        <Typography variant="caption" color="text.secondary" sx={{ flex: 1 }}>
          {t('maps.editor.nodesHint')}
        </Typography>
        <Tooltip title={pendingNewDiagram
          ? t('diagramEditor.placeNewDiagramHint')
          : t('diagramEditor.addDiagram')}>
          <span>
            <IconButton
              size="small"
              title={pendingNewDiagram
                ? t('diagramEditor.placeNewDiagramHint')
                : t('diagramEditor.addDiagram')}
              aria-label={t('diagramEditor.addDiagram')}
              aria-pressed={pendingNewDiagram}
              color={pendingNewDiagram ? 'primary' : 'default'}
              disabled={!space.id}
              onClick={addDiagram}
            >
              <AddIcon fontSize="small" />
            </IconButton>
          </span>
        </Tooltip>
      </Stack>
      <Box sx={{ px: 1.5, pb: 0.5 }}>
        <TextField
          size="small"
          fullWidth
          value={query}
          onChange={(event) => setQuery(event.target.value)}
          placeholder={t('maps.editor.searchNodes')}
          InputProps={{
            startAdornment: (
              <InputAdornment position="start">
                <SearchIcon fontSize="small" />
              </InputAdornment>
            ),
          }}
        />
      </Box>
      {found !== null ? (
        <List dense disablePadding>
          {found.map((marker) => (
            <ListItemButton
              key={marker.id}
              draggable
              onDragStart={(event) => {
                event.dataTransfer.setData(NODE_DRAG_TYPE, marker.id)
                event.dataTransfer.effectAllowed = 'copy'
              }}
              onClick={() => setSelection({ kind: 'node', id: marker.id })}
              sx={{ cursor: 'grab', pl: 0.5 }}
            >
              <Box sx={{ width: 24, flexShrink: 0 }} />
              <KindIcon kind={marker.nodeKind} />
              <ListItemText
                primary={marker.name || marker.id}
                primaryTypographyProps={{ noWrap: true, variant: 'body2', title: marker.name || marker.id }}
                secondary={t(`maps.node.kind.${marker.nodeKind ?? 'object'}`)}
                secondaryTypographyProps={{ variant: 'caption' }}
              />
            </ListItemButton>
          ))}
          {found.length === 0 && (
            <Typography variant="body2" color="text.secondary" sx={{ p: 1.5 }}>
              {searching ? t('maps.editor.searching') : t('maps.editor.searchNone')}
            </Typography>
          )}
        </List>
      ) : (
      <List dense disablePadding>
        {rows.map(({ marker, depth }) => {
          const open = expanded.has(marker.id)
          // A row whose page is already in the tree can be folded even when the read that put it
          // there did not say it has children.
          const hasChildren = marker.hasChildren || !!childrenByParent[marker.id]?.loaded

          return (
            <ListItemButton
              key={marker.id}
              ref={revealed && marker.id === revealed.id
                ? (element) => { revealedRow.current = element }
                : undefined}
              draggable
              onDragStart={(event) => {
                event.dataTransfer.setData(NODE_DRAG_TYPE, marker.id)
                event.dataTransfer.effectAllowed = 'copy'
              }}
              selected={selectedNodeId === marker.id}
              onClick={() => {
                // A space is a world of its own, not a shape on this canvas: open it.
                if (marker.nodeKind === 'space') {
                  onOpenSpace(marker.id)
                  return
                }
                // The row is one node: of two pictures of one camera — the one the placement
                // draws, and its readings — only the row picked is selected, and the canvas marks
                // that one. What the camera is, the panel beside shows from the node itself.
                setSelection({ kind: 'node', id: marker.id })
                // A diagram is its own canvas: picking it opens it in place of the map. A figure
                // inside the open diagram keeps it open — a plan in its place would hide it.
                if (marker.nodeKind === 'diagram') openDiagram(marker.id)
                else if (!openDiagramId || !isUnder(known, marker.id, openDiagramId)) openDiagram(null)
              }}
              sx={{ cursor: 'grab', pl: 0.5 + depth * 1.5 }}
            >
              <Box sx={{ width: 24, flexShrink: 0, display: 'flex', justifyContent: 'center' }}>
                {hasChildren ? (
                  <IconButton
                    size="small"
                    sx={{ p: 0.1 }}
                    onClick={(event) => { event.stopPropagation(); toggle(marker.id) }}
                  >
                    {open
                      ? <ExpandMoreIcon sx={{ fontSize: 16 }} />
                      : <ChevronRightIcon sx={{ fontSize: 16 }} />}
                  </IconButton>
                ) : null}
              </Box>
              <KindIcon kind={marker.nodeKind} />
              <ListItemText
                primary={marker.name || marker.id}
                // A narrow sidebar cuts long names; the tooltip is how two of them are told apart.
                primaryTypographyProps={{ noWrap: true, variant: 'body2', title: marker.name || marker.id }}
                secondary={t(`maps.node.kind.${marker.nodeKind ?? 'object'}`)}
                secondaryTypographyProps={{ variant: 'caption' }}
              />
              {/* A device's own action on its own row: put its diagram here, drawing it beside the
                  camera. A diagram otherwise shows as a link beside the selected camera only. */}
              {marker.nodeKind === 'camera' && marker.cameraId ? (
                <Tooltip title={t('diagramEditor.placeDeviceDiagram')}>
                  <IconButton
                    size="small"
                    aria-label={t('diagramEditor.placeDeviceDiagram')}
                    onClick={(event) => { event.stopPropagation(); askDeviceDiagram(marker) }}
                  >
                    <DashboardCustomizeIcon fontSize="small" />
                  </IconButton>
                </Tooltip>
              ) : null}
            </ListItemButton>
          )
        })}
        {rootsLoaded && roots.length === 0 && (
          <Typography variant="body2" color="text.secondary" sx={{ p: 1.5 }}>{t('maps.editor.noNodes')}</Typography>
        )}
      </List>
      )}
    </>
  )
}

function LandmarksList({ space }: { space: SpaceDto }) {
  const { t } = useTranslation()
  const loaded = useAppSelector((s) => s.spatial.landmarksBySpace[space.id ?? ''])
  const landmarks = useMemo(() => loaded ?? [], [loaded])
  const { selection, select } = useEditorState()

  const sections: MapObjectSection[] = [{
    title: t('maps.landmarks'),
    hint: t('maps.landmarksPurpose'),
    empty: t('maps.noLandmarks'),
    items: landmarks.map((m) => ({
      key: m.id ?? m.name,
      primary: m.name,
      secondary: t('maps.landmarkHeightShort', { height: m.heightM }),
      selected: selection?.kind === 'landmark' && selection.id === m.id,
      onClick: () => m.id && select('landmark', m.id, m),
    })),
  }]

  return <MapObjectList sections={sections} />
}
